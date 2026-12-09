using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace UsageWidget
{
    /// <summary>
    /// Minimal JSON reader. Objects become Dictionary&lt;string, object&gt;, arrays List&lt;object&gt;,
    /// numbers double. Avoids loading System.Web.Extensions just to read a few small payloads.
    /// </summary>
    static class Json
    {
        static readonly List<object> EmptyList = new List<object>();

        public static object Parse(string text)
        {
            int i = 0;
            object value = ReadValue(text, ref i);
            SkipWs(text, ref i);
            if (i != text.Length) throw new FormatException("Trailing characters in JSON");
            return value;
        }

        // ---- navigation helpers -------------------------------------------------

        public static object Get(object node, params string[] path)
        {
            foreach (string key in path)
            {
                if (node is Dictionary<string, object> obj && obj.TryGetValue(key, out object next)) node = next;
                else return null;
            }
            return node;
        }

        public static string Str(object node) => node as string;

        public static double? Num(object node)
        {
            if (node is double d) return d;
            if (node is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)) return parsed;
            return null;
        }

        public static bool? Bool(object node) => node is bool b ? b : (bool?)null;

        public static List<object> Arr(object node) => node as List<object> ?? EmptyList;

        public static Dictionary<string, object> Obj(object node) => node as Dictionary<string, object>;

        public static DateTime? Time(object node)
        {
            string s = node as string;
            if (string.IsNullOrEmpty(s)) return null;
            return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto)
                ? dto.UtcDateTime
                : (DateTime?)null;
        }

        public static string Quote(string s)
        {
            var sb = new StringBuilder(s.Length + 2).Append('"');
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
            return sb.Append('"').ToString();
        }

        // ---- parser -------------------------------------------------------------

        static object ReadValue(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) throw new FormatException("Unexpected end of JSON");
            switch (s[i])
            {
                case '{':
                {
                    i++;
                    var obj = new Dictionary<string, object>(StringComparer.Ordinal);
                    SkipWs(s, ref i);
                    if (Peek(s, i) == '}') { i++; return obj; }
                    while (true)
                    {
                        SkipWs(s, ref i);
                        string key = ReadString(s, ref i);
                        SkipWs(s, ref i);
                        Expect(s, ref i, ':');
                        obj[key] = ReadValue(s, ref i);
                        SkipWs(s, ref i);
                        if (Peek(s, i) == ',') { i++; continue; }
                        Expect(s, ref i, '}');
                        return obj;
                    }
                }
                case '[':
                {
                    i++;
                    var list = new List<object>();
                    SkipWs(s, ref i);
                    if (Peek(s, i) == ']') { i++; return list; }
                    while (true)
                    {
                        list.Add(ReadValue(s, ref i));
                        SkipWs(s, ref i);
                        if (Peek(s, i) == ',') { i++; continue; }
                        Expect(s, ref i, ']');
                        return list;
                    }
                }
                case '"': return ReadString(s, ref i);
                case 't': ReadLiteral(s, ref i, "true"); return true;
                case 'f': ReadLiteral(s, ref i, "false"); return false;
                case 'n': ReadLiteral(s, ref i, "null"); return null;
                default:
                {
                    int start = i;
                    while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
                    if (start == i) throw new FormatException("Unexpected character in JSON at " + i);
                    return double.Parse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
                }
            }
        }

        static string ReadString(string s, ref int i)
        {
            Expect(s, ref i, '"');
            var sb = new StringBuilder();
            while (true)
            {
                if (i >= s.Length) throw new FormatException("Unterminated JSON string");
                int run = i;
                while (i < s.Length && s[i] != '"' && s[i] != '\\') i++;
                sb.Append(s, run, i - run);
                if (i >= s.Length) continue;
                char c = s[i++];
                if (c == '"') return sb.ToString();
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u': sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16)); i += 4; break;
                    default: sb.Append(e); break;
                }
            }
        }

        static void ReadLiteral(string s, ref int i, string literal)
        {
            if (string.CompareOrdinal(s, i, literal, 0, literal.Length) != 0) throw new FormatException("Bad JSON literal");
            i += literal.Length;
        }

        static char Peek(string s, int i) => i < s.Length ? s[i] : '\0';

        static void Expect(string s, ref int i, char c)
        {
            if (Peek(s, i) != c) throw new FormatException("Expected '" + c + "' in JSON at " + i);
            i++;
        }

        static void SkipWs(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }
    }
}
