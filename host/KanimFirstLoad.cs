using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using OniFramework.Studio;
using UnityEngine;

namespace OniLiveDev
{
    internal static class KanimFirstLoad
    {
        private static int unityThread;

        // The conductor calls Install on the Unity thread, before boot registration.
        internal static void Install()
        {
            unityThread = Thread.CurrentThread.ManagedThreadId;
            KanimClones.PublishArt = c => Load(c.Kanim, null);
        }

        // Null means published (or already registered). No Unity work is allowed off-thread.
        internal static string Load(string kanimName, string dir)
        {
            if (unityThread == 0 || Thread.CurrentThread.ManagedThreadId != unityThread)
                return "First kanim load must run on the Unity thread after Install";
            if (string.IsNullOrEmpty(kanimName) || kanimName != Path.GetFileName(kanimName))
                return "Invalid studio kanim name";
            string key = kanimName + "_kanim";
            if (Assets.GetAnim(key) != null) return null;

            KAnimFile file = null;
            KAnimGroupFile.Group group = null;
            List<KAnimGroupFile.Group> groups = null;
            Dictionary<HashedString, KBatchGroupData> batches = null;
            Dictionary<int, KAnimFileData> files = null;
            Dictionary<HashedString, KAnimFile> table = null;
            bool published = false;
            try
            {
                dir = dir ?? KanimStudio.Locate(kanimName);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    throw new DirectoryNotFoundException("No studio kanim folder for " + kanimName);
                // Preflight all private cache access before allocating or publishing.
                table = Cache<Dictionary<HashedString, KAnimFile>>(typeof(Assets), null, "AnimTable");
                batches = Cache<Dictionary<HashedString, KBatchGroupData>>(typeof(KAnimBatchManager), KAnimBatchManager.Instance(), "batchGroupData");
                files = Cache<Dictionary<int, KAnimFileData>>(typeof(KGlobalAnimParser), KGlobalAnimParser.Get(), "files");
                if (Assets.Anims == null || Assets.ModLoadedKAnims == null || KAnimGroupFile.GetGroupFile() == null)
                    throw new InvalidOperationException("Animation managers are not ready");
                groups = KAnimGroupFile.GetGroupFile().GetData();
                byte[] anim = null, build = null;
                var pngs = new List<byte[]>();
                foreach (string path in Directory.GetFiles(dir).OrderBy(p => p, StringComparer.Ordinal))
                {
                    string name = Path.GetFileName(path);
                    if (name.StartsWith("._", StringComparison.Ordinal)) continue;
                    if (name.EndsWith("_anim.bytes", StringComparison.Ordinal)) anim = File.ReadAllBytes(path);
                    else if (name.EndsWith("_build.bytes", StringComparison.Ordinal)) build = File.ReadAllBytes(path);
                    else if (name.EndsWith(".png", StringComparison.Ordinal)) pngs.Add(File.ReadAllBytes(path));
                }
                if (anim == null || build == null || pngs.Count == 0)
                    throw new InvalidDataException("Kanim folder needs *_anim.bytes, *_build.bytes and PNG textures");
                // Reject unsupported headers before ONI's parser can call Debug.LogError.
                Header(anim, "ANIM", 5, 5);
                Header(build, "BILD", 9, 10);
                string generation = key + "_ldfirst_" + Guid.NewGuid().ToString("N");
                var id = new HashedString(generation);
                if (groups.Any(g => g.id == id) || batches.ContainsKey(id))
                    throw new InvalidOperationException("Animation generation ID collision");
                file = ScriptableObject.CreateInstance<KAnimFile>();
                file.name = generation;
                file.mod = new KAnimFile.Mod { anim = anim, build = build };
                foreach (byte[] png in pngs)
                {
                    var texture = new Texture2D(2, 2);
                    file.mod.textures.Add(texture);
                    if (!KanimReloader.LoadImage(texture, png)) throw new InvalidDataException("PNG does not decode");
                }
                var data = new KBatchGroupData(id);
                var parsed = new KAnimFileData(generation) { batchTag = id };
                // KAnimGroupFile.groupfile/groups (Assembly-CSharp-firstpass/KAnimGroupFile).
                // ParseBuildData requires a descriptor lookup. It contains NO file membership until
                // finalization; on failure the descriptor is removed. Never LoadAll/MapNamesToAnimFiles.
                group = new KAnimGroupFile.Group(id) {
                    commandDirectory = "assets/" + generation,
                    renderType = KAnimBatchGroup.RendererType.Default,
                    maxGroupSize = 30
                };
                groups.Add(group);
                // HashCache.instance/hashes (Assembly-CSharp-firstpass/HashCache), also
                // populated by ParseAnimData/ParseBuildData: append-only diagnostic names, no art.
                HashCache.Get().Add(id.HashValue, generation);
                parsed.buildIndex = KGlobalAnimParser.ParseBuildData(data, new KAnimHashedString(generation), new FastReader(build), file.textureList);
                if (parsed.buildIndex < 0) throw new InvalidDataException("Build parser rejected kanim");
                KGlobalAnimParser.ParseAnimData(data, id, new FastReader(anim), parsed);
                KGlobalAnimParser.PostParse(data);
                file.FinalizeLoading();
                if (data.GetBuild(parsed.buildIndex) == null || parsed.animCount == 0)
                    throw new InvalidDataException("Parsed kanim has no build or animation banks");

                // Publication: no callbacks/yields; all consumers see only finalized group data.
                // KAnimBatchManager singleton.batchGroupData (Assembly-CSharp-firstpass/KAnimBatchManager).
                batches.Add(id, data);
                // KGlobalAnimParser singleton.files (Assembly-CSharp-firstpass/KGlobalAnimParser).
                files.Add(file.GetInstanceID(), parsed);
                group.animFiles.Add(file);
                group.animNames.Add(new HashedString(generation));
                // Assets.Anims/AnimTable/ModLoadedKAnims (Assembly-CSharp/Assets).
                Assets.Anims.Add(file);
                Assets.ModLoadedKAnims.Add(file);
                table.Add(new HashedString(key), file);
                KanimReloader.TrackFirstLoad(kanimName, file);
                published = true;
                return null;
            }
            catch (Exception ex)
            {
                return "Cannot load " + key + ": " + ex.Message;
            }
            finally
            {
                if (!published)
                {
                    if (group != null)
                    {
                        groups?.Remove(group);
                        batches?.Remove(group.id);
                    }
                    if (file != null)
                    {
                        files?.Remove(file.GetInstanceID());
                        var hash = new HashedString(key);
                        if (table != null && table.TryGetValue(hash, out KAnimFile value) && value == file) table.Remove(hash);
                        Assets.Anims?.Remove(file);
                        Assets.ModLoadedKAnims?.Remove(file);
                        foreach (Texture2D texture in file.mod.textures) UnityEngine.Object.Destroy(texture);
                        UnityEngine.Object.Destroy(file);
                    }
                }
            }
        }

        private static T Cache<T>(Type type, object instance, string name) where T : class
        {
            var field = type.GetField(name, BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic);
            return field?.GetValue(instance) as T ?? throw new InvalidOperationException(type.Name + "." + name + " unavailable");
        }

        private static void Header(byte[] bytes, string magic, int min, int max)
        {
            if (bytes.Length < 8 || System.Text.Encoding.ASCII.GetString(bytes, 0, 4) != magic)
                throw new InvalidDataException("Invalid " + magic + " header");
            int version = BitConverter.ToInt32(bytes, 4);
            if (version < min || version > max) throw new InvalidDataException("Unsupported " + magic + " version " + version);
        }
    }
}
