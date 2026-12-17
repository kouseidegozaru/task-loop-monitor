using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Web.Script.Serialization;

namespace TaskBoard
{
    /// <summary>JSON の読み書き。読むのは JavaScriptSerializer、書くのは字下げつきの自前実装。</summary>
    public static class Json
    {
        public static object Parse(string text)
        {
            var js = new JavaScriptSerializer();
            js.MaxJsonLength = int.MaxValue;
            js.RecursionLimit = 500;
            return js.DeserializeObject(text);
        }

        public static string Write(object o)
        {
            var sb = new StringBuilder();
            W(sb, o, 0);
            sb.Append("\n");
            return sb.ToString();
        }

        static void W(StringBuilder sb, object o, int ind)
        {
            if (o == null) { sb.Append("null"); return; }
            if (o is string) { Str(sb, (string)o); return; }
            if (o is bool) { sb.Append((bool)o ? "true" : "false"); return; }
            if (o is DateTime) { Str(sb, ((DateTime)o).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")); return; }
            if (o is double || o is float)
            {
                sb.Append(Convert.ToDouble(o).ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            if (o is int || o is long || o is decimal || o is short || o is byte)
            {
                sb.Append(Convert.ToString(o, CultureInfo.InvariantCulture));
                return;
            }
            var d = o as IDictionary<string, object>;
            if (d != null)
            {
                if (d.Count == 0) { sb.Append("{}"); return; }
                sb.Append("{\n");
                int i = 0;
                foreach (var kv in d)
                {
                    Ind(sb, ind + 1);
                    Str(sb, kv.Key);
                    sb.Append(": ");
                    W(sb, kv.Value, ind + 1);
                    if (++i < d.Count) sb.Append(",");
                    sb.Append("\n");
                }
                Ind(sb, ind);
                sb.Append("}");
                return;
            }
            var e = o as IEnumerable;
            if (e != null)
            {
                var l = new List<object>();
                foreach (var x in e) l.Add(x);
                if (l.Count == 0) { sb.Append("[]"); return; }
                bool simple = l.TrueForAll(x => !(x is IDictionary<string, object>) && (x is string || !(x is IEnumerable)));
                if (simple && l.Count <= 8)
                {
                    sb.Append("[");
                    for (int j = 0; j < l.Count; j++) { if (j > 0) sb.Append(", "); W(sb, l[j], ind + 1); }
                    sb.Append("]");
                    return;
                }
                sb.Append("[\n");
                for (int j = 0; j < l.Count; j++)
                {
                    Ind(sb, ind + 1);
                    W(sb, l[j], ind + 1);
                    if (j + 1 < l.Count) sb.Append(",");
                    sb.Append("\n");
                }
                Ind(sb, ind);
                sb.Append("]");
                return;
            }
            Str(sb, Convert.ToString(o, CultureInfo.InvariantCulture));
        }

        static void Ind(StringBuilder sb, int n) { sb.Append(' ', n * 2); }

        static void Str(StringBuilder sb, string s)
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

        // ---- 値の取り出し ----

        public static string S(object dict, string key)
        {
            var d = dict as IDictionary<string, object>;
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return "";
            if (v is string) return (string)v;
            if (v is bool) return (bool)v ? "true" : "false";
            var arr = v as IEnumerable;
            if (arr != null && !(v is IDictionary<string, object>))
            {
                var parts = new List<string>();
                foreach (var x in arr) parts.Add(Convert.ToString(x, CultureInfo.InvariantCulture));
                return string.Join("\n", parts.ToArray());
            }
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static object Get(object dict, string key)
        {
            var d = dict as IDictionary<string, object>;
            object v;
            if (d == null || !d.TryGetValue(key, out v)) return null;
            return v;
        }

        public static List<object> A(object dict, string key)
        {
            var l = new List<object>();
            object v = Get(dict, key);
            if (v == null) return l;
            if (v is string) { if ((string)v != "") l.Add(v); return l; }
            if (v is IDictionary<string, object>) { l.Add(v); return l; }
            var e = v as IEnumerable;
            if (e != null) { foreach (var x in e) l.Add(x); return l; }
            l.Add(v);
            return l;
        }

        public static Dictionary<string, object> Copy(object dict)
        {
            var r = new Dictionary<string, object>();
            var d = dict as IDictionary<string, object>;
            if (d != null) foreach (var kv in d) r[kv.Key] = kv.Value;
            return r;
        }
    }
}
