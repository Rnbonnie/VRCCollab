using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace VRCCollab.Editor.Protocol
{
    /// <summary>
    /// Compact, zero-dependency JSON parser and pretty serializer for dynamic JSON maps
    /// (VPM index.json, vpm-manifest.json, VCC/ALCOM settings.json) that UnityEngine.JsonUtility cannot parse.
    /// </summary>
    public static class MiniJson
    {
        public static object Deserialize(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            int idx = 0;
            if (json.Length > 0 && json[0] == '\uFEFF') idx = 1; // Strip UTF-8 BOM
            return ParseValue(json, ref idx);
        }

        public static Dictionary<string, object> DeserializeObject(string json)
        {
            return Deserialize(json) as Dictionary<string, object>;
        }

        public static string Serialize(object obj, bool pretty = true)
        {
            var sb = new StringBuilder(1024);
            WriteValue(sb, obj, pretty, 0);
            if (pretty) sb.Append('\n');
            return sb.ToString();
        }

        private static void SkipWhitespace(string s, ref int idx)
        {
            while (idx < s.Length)
            {
                char c = s[idx];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') idx++;
                else break;
            }
        }

        private static object ParseValue(string s, ref int idx)
        {
            SkipWhitespace(s, ref idx);
            if (idx >= s.Length) return null;

            char c = s[idx];
            if (c == '{') return ParseObject(s, ref idx);
            if (c == '[') return ParseArray(s, ref idx);
            if (c == '"') return ParseString(s, ref idx);
            if (c == 't' && MatchLiteral(s, ref idx, "true")) return true;
            if (c == 'f' && MatchLiteral(s, ref idx, "false")) return false;
            if (c == 'n' && MatchLiteral(s, ref idx, "null")) return null;
            if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber(s, ref idx);

            return null;
        }

        private static bool MatchLiteral(string s, ref int idx, string lit)
        {
            if (idx + lit.Length > s.Length) return false;
            for (int i = 0; i < lit.Length; i++)
            {
                if (s[idx + i] != lit[i]) return false;
            }
            idx += lit.Length;
            return true;
        }

        private static Dictionary<string, object> ParseObject(string s, ref int idx)
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            idx++; // '{'
            while (idx < s.Length)
            {
                SkipWhitespace(s, ref idx);
                if (idx >= s.Length) break;
                if (s[idx] == '}')
                {
                    idx++;
                    return dict;
                }

                string key = ParseString(s, ref idx);
                if (key == null) break;

                SkipWhitespace(s, ref idx);
                if (idx >= s.Length || s[idx] != ':') break;
                idx++; // ':'

                object val = ParseValue(s, ref idx);
                dict[key] = val;

                SkipWhitespace(s, ref idx);
                if (idx < s.Length && s[idx] == ',')
                {
                    idx++;
                    continue;
                }
                if (idx < s.Length && s[idx] == '}')
                {
                    idx++;
                    return dict;
                }
                break;
            }
            return dict;
        }

        private static List<object> ParseArray(string s, ref int idx)
        {
            var list = new List<object>();
            idx++; // '['
            while (idx < s.Length)
            {
                SkipWhitespace(s, ref idx);
                if (idx >= s.Length) break;
                if (s[idx] == ']')
                {
                    idx++;
                    return list;
                }

                object val = ParseValue(s, ref idx);
                list.Add(val);

                SkipWhitespace(s, ref idx);
                if (idx < s.Length && s[idx] == ',')
                {
                    idx++;
                    continue;
                }
                if (idx < s.Length && s[idx] == ']')
                {
                    idx++;
                    return list;
                }
                break;
            }
            return list;
        }

        private static string ParseString(string s, ref int idx)
        {
            if (idx >= s.Length || s[idx] != '"') return null;
            idx++; // '"'
            var sb = new StringBuilder();
            while (idx < s.Length)
            {
                char c = s[idx++];
                if (c == '"') return sb.ToString();
                if (c == '\\')
                {
                    if (idx >= s.Length) break;
                    char esc = s[idx++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (idx + 4 <= s.Length)
                            {
                                string hex = s.Substring(idx, 4);
                                if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                                    sb.Append((char)code);
                                idx += 4;
                            }
                            break;
                        default:
                            sb.Append(esc);
                            break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        private static object ParseNumber(string s, ref int idx)
        {
            int start = idx;
            bool isFloat = false;
            if (s[idx] == '-') idx++;
            while (idx < s.Length)
            {
                char c = s[idx];
                if (c >= '0' && c <= '9') { idx++; continue; }
                if (c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-')
                {
                    isFloat = true;
                    idx++;
                    continue;
                }
                break;
            }
            string numStr = s.Substring(start, idx - start);
            if (!isFloat && long.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                return l;
            if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                return d;
            return 0L;
        }

        private static void WriteIndent(StringBuilder sb, int depth)
        {
            for (int i = 0; i < depth; i++) sb.Append("  ");
        }

        private static void WriteValue(StringBuilder sb, object val, bool pretty, int depth)
        {
            if (val == null)
            {
                sb.Append("null");
                return;
            }

            if (val is string str)
            {
                WriteString(sb, str);
                return;
            }

            if (val is bool b)
            {
                sb.Append(b ? "true" : "false");
                return;
            }

            if (val is IDictionary dict)
            {
                sb.Append('{');
                bool first = true;
                foreach (DictionaryEntry entry in dict)
                {
                    if (!first) sb.Append(',');
                    if (pretty)
                    {
                        sb.Append('\n');
                        WriteIndent(sb, depth + 1);
                    }
                    WriteString(sb, entry.Key?.ToString() ?? "");
                    sb.Append(pretty ? ": " : ":");
                    WriteValue(sb, entry.Value, pretty, depth + 1);
                    first = false;
                }
                if (!first && pretty)
                {
                    sb.Append('\n');
                    WriteIndent(sb, depth);
                }
                sb.Append('}');
                return;
            }

            if (val is IList list)
            {
                sb.Append('[');
                bool first = true;
                for (int i = 0; i < list.Count; i++)
                {
                    if (!first) sb.Append(',');
                    if (pretty)
                    {
                        sb.Append('\n');
                        WriteIndent(sb, depth + 1);
                    }
                    WriteValue(sb, list[i], pretty, depth + 1);
                    first = false;
                }
                if (!first && pretty)
                {
                    sb.Append('\n');
                    WriteIndent(sb, depth);
                }
                sb.Append(']');
                return;
            }

            if (val is IFormattable fmt)
            {
                sb.Append(fmt.ToString(null, CultureInfo.InvariantCulture));
                return;
            }

            WriteString(sb, val.ToString());
        }

        private static void WriteString(StringBuilder sb, string str)
        {
            sb.Append('"');
            for (int i = 0; i < str.Length; i++)
            {
                char c = str[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
