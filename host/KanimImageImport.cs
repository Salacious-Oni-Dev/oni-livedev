using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace OniLiveDev
{
    /// <summary>PNG placement metadata, independent of Unity for the offline placement gate.</summary>
    public static class KanimImageImport
    {
        [DataContract]
        public sealed class Offset
        {
            [DataMember(Name = "x")] public float? X;
            [DataMember(Name = "y")] public float? Y;
            [DataMember(Name = "bloom")] public bool Bloom;
            [DataMember(Name = "file")] public string File;
            [DataMember(Name = "name")] public string Name;
        }

        private static T Load<T>(string path)
        {
            using (var stream = System.IO.File.OpenRead(path))
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream);
        }

        /// <summary>A per-image sidecar takes precedence over a matching parts.json entry. Unknown fields are ignored.</summary>
        public static Offset Read(string png)
        {
            string sidecar = Path.ChangeExtension(png, ".json");
            Offset result = null;
            if (System.IO.File.Exists(sidecar)) result = Load<Offset>(sidecar);
            else
            {
                string parts = Path.Combine(Path.GetDirectoryName(png) ?? "", "parts.json");
                if (System.IO.File.Exists(parts))
                    result = Load<Offset[]>(parts)?.FirstOrDefault(p => p != null &&
                        (p.File != null ? string.Equals(p.File.Replace('\\', '/'), Path.GetFileName(png), StringComparison.OrdinalIgnoreCase)
                         : string.Equals(p.Name, Path.GetFileNameWithoutExtension(png), StringComparison.Ordinal)));
            }
            result = result ?? new Offset();
            if (result.X.HasValue != result.Y.HasValue) throw new FormatException("image offset needs both x and y");
            if (result.X.HasValue && (float.IsNaN(result.X.Value) || float.IsInfinity(result.X.Value)
                || float.IsNaN(result.Y.Value) || float.IsInfinity(result.Y.Value))) throw new FormatException("image offset must be finite");
            return result;
        }

        /// <summary>Building coordinates are x right, y up, origin bottom centre. Kanim bounds use y down and
        /// 200 units per cell: an imported building pixel spans 200/101 units. Without offsets, centre in the building canvas.</summary>
        public static void Centre(Offset offset, int width, int height, out float x, out float y, float canvasHeightPixels = 0)
        {
            const float units = 200f / 101f;
            // Actual image texels keep the atlas scale of two kanim units per texel.
            x = offset.X.HasValue ? offset.X.Value * units + width * KanimAtlas.UnitsPerPixel / 2f : 0;
            y = offset.Y.HasValue ? -offset.Y.Value * units + height * KanimAtlas.UnitsPerPixel / 2f : -canvasHeightPixels * units / 2f;
        }
    }
}
