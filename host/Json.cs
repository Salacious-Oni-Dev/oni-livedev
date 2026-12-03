using System.Collections;
using System.Globalization;
using System.Text;

namespace OniLiveDev
{
    /// <summary>
    /// The smallest JSON writer the routes need: objects as (key, value) pairs, where a value is
    /// null, bool, a number, a string, an IEnumerable (array) or a nested <see cref="Raw"/>. ONI
    /// ships Newtonsoft, but referencing it ties the host to one more game assembly for no gain.
    /// </summary>
    internal static class Json
    {
        /// <summary>Already-serialized JSON, embedded verbatim.</summary>
        public sealed class Raw
        {
            public readonly string Text;
            public Raw(string text) { Text = text; }
        }

        public static Raw Obj(params (string key, object value)[] fields)
        {
            var sb = new StringBuilder("{");
            for (int i = 0; i < fields.Length; i++)
            {
                if (i > 0) sb.Append(',');
                Str(sb, fields[i].key);
                sb.Append(':');
                Value(sb, fields[i].value);
            }
            return new Raw(sb.Append('}').ToString());
        }

        public static string Text(Raw raw) => raw.Text;

        private static void Value(StringBuilder sb, object v)
        {
            switch (v)
            {
                case null: sb.Append("null"); break;
                case Raw r: sb.Append(r.Text); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case string s: Str(sb, s); break;
                case int or long or short or byte or uint or ulong:
                    sb.Append(System.Convert.ToString(v, CultureInfo.InvariantCulture)); break;
                case float f: sb.Append(f.ToString("R", CultureInfo.InvariantCulture)); break;
                case double d: sb.Append(d.ToString("R", CultureInfo.InvariantCulture)); break;
                case IEnumerable e:
                    sb.Append('[');
                    bool first = true;
                    foreach (object item in e)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        Value(sb, item);
                    }
                    sb.Append(']');
                    break;
                default: Str(sb, v.ToString()); break;
            }
        }

        private static void Str(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
