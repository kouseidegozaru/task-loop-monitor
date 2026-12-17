using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace TaskBoard
{
    /// <summary>claude -p --output-format json の結果からトークン数を取り出す。
    /// 再開（--resume）時の報告値はセッション累計として扱い、前回報告値との差分だけを
    /// タスクの usage_cumulative に足す（二重計上防止）。session_id が変われば基準をリセットする。</summary>
    public class Usage
    {
        public long Input, Output, CacheRead, CacheWrite;
        public double Cost;
        public int Turns;
        public string SessionId = "";
        public string ResultText = "";
        public long Total { get { return Input + Output + CacheRead + CacheWrite; } }

        static long L(Dictionary<string, object> d, string k)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return 0;
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        static double Db(Dictionary<string, object> d, string k)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return 0;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        public static string Short(long n)
        {
            if (n >= 10000) return (n / 10000.0).ToString("0.#") + "万";
            return n.ToString("#,0");
        }

        /// <summary>表示用1行。ゼロなら空文字。</summary>
        public string Summary()
        {
            if (Total == 0 && Turns == 0) return "";
            return "合計 " + Short(Total) + "トークン（入力 " + Short(Input) + " / 出力 " + Short(Output) +
                   " / キャッシュ読み " + Short(CacheRead) + " / キャッシュ書き " + Short(CacheWrite) + "）" +
                   (Turns > 0 ? "・" + Turns + "ターン" : "") +
                   (Cost > 0 ? "・参考 $" + Cost.ToString("0.00", CultureInfo.InvariantCulture) : "");
        }

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object>
            {
                { "input", Input }, { "output", Output },
                { "cache_read", CacheRead }, { "cache_write", CacheWrite },
                { "cost_usd", Cost }, { "turns", Turns }
            };
        }

        public static Usage FromDict(object o)
        {
            var d = o as Dictionary<string, object>;
            var u = new Usage();
            if (d == null) return u;
            u.Input = L(d, "input"); u.Output = L(d, "output");
            u.CacheRead = L(d, "cache_read"); u.CacheWrite = L(d, "cache_write");
            u.Cost = Db(d, "cost_usd"); u.Turns = (int)L(d, "turns");
            u.SessionId = Json.S(d, "session_id");
            return u;
        }

        public Usage Plus(Usage o)
        {
            if (o == null) return this;
            return new Usage
            {
                Input = Input + o.Input, Output = Output + o.Output,
                CacheRead = CacheRead + o.CacheRead, CacheWrite = CacheWrite + o.CacheWrite,
                Cost = Cost + o.Cost, Turns = Turns + o.Turns, SessionId = SessionId
            };
        }

        /// <summary>累計報告値 this から前回報告値 prev を引いた今回分。
        /// 項目ごとに、減っていれば基準がリセットされたとみなし報告値そのものを今回分にする。</summary>
        public Usage DeltaFrom(Usage prev)
        {
            if (prev == null) return this;
            var u = new Usage { SessionId = SessionId, ResultText = ResultText };
            u.Input = Input >= prev.Input ? Input - prev.Input : Input;
            u.Output = Output >= prev.Output ? Output - prev.Output : Output;
            u.CacheRead = CacheRead >= prev.CacheRead ? CacheRead - prev.CacheRead : CacheRead;
            u.CacheWrite = CacheWrite >= prev.CacheWrite ? CacheWrite - prev.CacheWrite : CacheWrite;
            u.Cost = Cost >= prev.Cost ? Cost - prev.Cost : Cost;
            u.Turns = Turns >= prev.Turns ? Turns - prev.Turns : Turns;
            return u;
        }

        /// <summary>推定文脈量（今回分の入力＋キャッシュ読みをターン数で割った平均）。要約引き継ぎ判定用。</summary>
        public long ContextEstimate()
        {
            long per = Input + CacheRead;
            if (Turns > 1) per = per / Turns;
            return per;
        }

        /// <summary>標準出力テキスト（またはログ本文）から最後の result JSON を読む。無ければ null。</summary>
        public static Usage ParseText(string text)
        {
            try
            {
                if (string.IsNullOrEmpty(text)) return null;
                var lines = text.Split('\n');
                string line = null;
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    string s = lines[i].Trim();
                    if (s.StartsWith("{") && s.Contains("\"type\":\"result\"")) { line = s; break; }
                    if (s.StartsWith("{") && s.Contains("\"type\": \"result\"")) { line = s; break; }
                }
                if (line == null) return null;
                var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var d = ser.Deserialize<Dictionary<string, object>>(line);
                if (d == null) return null;
                var u = new Usage();
                object mu;
                // modelUsage はサブエージェントの分も含む。無ければ usage（本体だけ）
                if (d.TryGetValue("modelUsage", out mu) && mu is Dictionary<string, object> && ((Dictionary<string, object>)mu).Count > 0)
                {
                    foreach (var kv in (Dictionary<string, object>)mu)
                    {
                        var m = kv.Value as Dictionary<string, object>;
                        u.Input += L(m, "inputTokens"); u.Output += L(m, "outputTokens");
                        u.CacheRead += L(m, "cacheReadInputTokens"); u.CacheWrite += L(m, "cacheCreationInputTokens");
                    }
                }
                else
                {
                    object us; d.TryGetValue("usage", out us);
                    var m = us as Dictionary<string, object>;
                    u.Input = L(m, "input_tokens"); u.Output = L(m, "output_tokens");
                    u.CacheRead = L(m, "cache_read_input_tokens"); u.CacheWrite = L(m, "cache_creation_input_tokens");
                }
                u.Cost = Db(d, "total_cost_usd");
                u.Turns = (int)L(d, "num_turns");
                u.SessionId = Json.S(d, "session_id");
                object r; d.TryGetValue("result", out r);
                u.ResultText = r == null ? "" : r.ToString();
                return u;
            }
            catch { return null; }
        }

        public static Usage ParseLog(string logPath)
        {
            try
            {
                if (logPath == null || !File.Exists(logPath)) return null;
                return ParseText(File.ReadAllText(logPath, Encoding.UTF8));
            }
            catch { return null; }
        }

        /// <summary>ログを読みやすく書き直す（JSON 1行 → 報告文＋トークン数）。delta は今回分。</summary>
        public static void RewriteLog(string logPath, Usage reported, Usage delta)
        {
            try
            {
                if (logPath == null || !File.Exists(logPath) || reported == null) return;
                var lines = File.ReadAllLines(logPath, Encoding.UTF8);
                int idx = -1;
                for (int i = lines.Length - 1; i >= 0; i--)
                    if (lines[i].TrimStart().StartsWith("{") && lines[i].Contains("\"type\":\"result\"")) { idx = i; break; }
                if (idx < 0) return;
                Usage show = delta ?? reported;
                var sb = new StringBuilder();
                for (int i = 0; i < idx; i++) sb.AppendLine(lines[i]);
                sb.AppendLine(reported.ResultText);
                sb.AppendLine();
                sb.AppendLine("# トークン（今回分）: 合計 " + show.Total.ToString("#,0") + "（入力 " + show.Input.ToString("#,0") +
                              " / 出力 " + show.Output.ToString("#,0") + " / キャッシュ読み " + show.CacheRead.ToString("#,0") +
                              " / キャッシュ書き " + show.CacheWrite.ToString("#,0") + "）ターン " + show.Turns +
                              (show.Cost > 0 ? "  参考 $" + show.Cost.ToString("0.00", CultureInfo.InvariantCulture) : ""));
                for (int i = idx + 1; i < lines.Length; i++) sb.AppendLine(lines[i]);
                File.WriteAllText(logPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        static string Csv(string s) { return (s ?? "").Replace(",", " ").Replace("\r", " ").Replace("\n", " "); }

        /// <summary>usage.csv にタスク単位で1行足す（今回分 delta とタスク累計 cumulative）。
        /// 旧形式のヘッダーがあるファイルには旧列順で足す（ログ名にタスクIDが入る）。</summary>
        public static void AppendCsv(string logDir, string taskId, string logPath, Usage delta, Usage cumulative)
        {
            try
            {
                if (delta == null) return;
                Directory.CreateDirectory(logDir);
                string csv = Path.Combine(logDir, "usage.csv");
                bool exists = File.Exists(csv);
                bool oldHeader = false;
                if (exists)
                {
                    using (var rd = new StreamReader(csv, Encoding.UTF8))
                    {
                        string head = rd.ReadLine() ?? "";
                        oldHeader = head.StartsWith("終了,ログ,");
                    }
                }
                using (var w = new StreamWriter(csv, true, new UTF8Encoding(true)))
                {
                    string now = DateTime.Now.ToString("yyyy/MM/dd HH:mm");
                    string log = logPath == null ? "" : Path.GetFileName(logPath);
                    if (!exists)
                        w.WriteLine("終了,タスク,ログ,合計,入力,出力,キャッシュ読み,キャッシュ書き,ターン,参考ドル,タスク累計合計,タスク累計参考ドル");
                    if (oldHeader)
                    {
                        w.WriteLine(string.Join(",", new[] { now, Csv(log), delta.Total.ToString(), delta.Input.ToString(),
                            delta.Output.ToString(), delta.CacheRead.ToString(), delta.CacheWrite.ToString(),
                            delta.Turns.ToString(), delta.Cost.ToString("0.0000", CultureInfo.InvariantCulture) }));
                    }
                    else
                    {
                        Usage cum = cumulative ?? delta;
                        w.WriteLine(string.Join(",", new[] { now, Csv(taskId), Csv(log), delta.Total.ToString(), delta.Input.ToString(),
                            delta.Output.ToString(), delta.CacheRead.ToString(), delta.CacheWrite.ToString(),
                            delta.Turns.ToString(), delta.Cost.ToString("0.0000", CultureInfo.InvariantCulture),
                            cum.Total.ToString(), cum.Cost.ToString("0.0000", CultureInfo.InvariantCulture) }));
                    }
                }
            }
            catch { }
        }

        /// <summary>旧互換: ログから読み取り、書き直して usage.csv に1行足す。</summary>
        public static Usage Record(string logPath, string logDir)
        {
            var u = ParseLog(logPath);
            if (u == null) return null;
            RewriteLog(logPath, u, u);
            AppendCsv(logDir, "", logPath, u, u);
            return u;
        }
    }
}
