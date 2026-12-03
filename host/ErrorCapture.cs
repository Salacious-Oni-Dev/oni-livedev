using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace OniLiveDev
{
    /// <summary>
    /// /livedev/errors: exceptions and errors whose message or stack mentions a namespace of a
    /// reloaded mod. The agent can then see "the new postfix threw a NullReferenceException" without
    /// anyone relaying the Player.log. Hooked on logMessageReceivedThreaded, because Sim callbacks
    /// and loaders log off the main thread. Entries are deduplicated by (type, message, first stack
    /// line) with a count, capped at <see cref="Cap"/>, and carry a monotonically rising sequence
    /// number, so the CLI can ask for "everything since the last reload".
    /// </summary>
    internal static class ErrorCapture
    {
        private const int Cap = 200;

        private sealed class Entry
        {
            public long Seq;
            public string Key;
            public string Kind;
            public string Message;
            public string Stack;
            public int Count;
            public string First;
            public string Last;
        }

        private static readonly object gate = new object();
        private static readonly List<Entry> entries = new List<Entry>();
        private static readonly HashSet<string> namespaces = new HashSet<string>(StringComparer.Ordinal);
        private static long seq;
        private static bool installed;

        public static void Install()
        {
            if (installed)
                return;
            Application.logMessageReceivedThreaded += OnLog;
            installed = true;
        }

        /// <summary>Starts matching the namespaces a mod's boot assembly declares.</summary>
        public static void Track(Assembly boot)
        {
            Type[] types;
            try { types = boot.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
            lock (gate)
            {
                foreach (Type t in types)
                    if (!string.IsNullOrEmpty(t.Namespace))
                        namespaces.Add(t.Namespace + ".");
            }
        }

        private static void OnLog(string condition, string stackTrace, LogType type)
        {
            if (type != LogType.Exception && type != LogType.Error && type != LogType.Assert)
                return;
            lock (gate)
            {
                if (namespaces.Count == 0)
                    return;
                string text = (condition ?? "") + "\n" + (stackTrace ?? "");
                if (!namespaces.Any(ns => text.Contains(ns)))
                    return;
                string firstFrame = (stackTrace ?? "").Split('\n').FirstOrDefault()?.Trim() ?? "";
                string key = type + "|" + condition + "|" + firstFrame;
                string now = System.DateTime.Now.ToString("HH:mm:ss.fff");
                Entry e = entries.Find(x => x.Key == key);
                if (e != null)
                {
                    e.Count++;
                    e.Last = now;
                    e.Seq = ++seq;
                    return;
                }
                entries.Add(new Entry
                {
                    Seq = ++seq, Key = key, Kind = type.ToString(), Message = condition, Stack = stackTrace,
                    Count = 1, First = now, Last = now,
                });
                if (entries.Count > Cap)
                    entries.RemoveAt(0);
            }
        }

        public static Json.Raw Since(long since)
        {
            lock (gate)
            {
                var rows = entries.Where(e => e.Seq > since).OrderBy(e => e.Seq).Select(e => Json.Obj(
                    ("seq", e.Seq), ("kind", e.Kind), ("count", e.Count), ("first", e.First), ("last", e.Last),
                    ("message", e.Message), ("stack", e.Stack))).ToList();
                return Json.Obj(("ok", true), ("seq", seq), ("errors", rows));
            }
        }
    }
}
