using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Threading;

namespace TaskBoard
{
    public class SplitItem
    {
        public string Title = "", Request = "", Kind = "改修", Note = "";
        public bool External;
        public bool Include = true;
    }

    /// <summary>まとめて貼られた依頼を、claude -p（ツールなし）で1件ずつに分ける。</summary>
    public static class Intake
    {
        static string Prompt(string raw)
        {
            var now = DateTime.Now;
            string wd = "日月火水木金土".Substring((int)now.DayOfWeek, 1);
            var sb = new StringBuilder();
            sb.AppendLine("次の依頼文を、開発タスク1件ずつに分けてください。ツールは使わず、JSON だけを返してください。");
            sb.AppendLine("今日は " + now.ToString("yyyy-MM-dd") + "（" + wd + "）です。");
            sb.AppendLine();
            sb.AppendLine("きまり:");
            sb.AppendLine("- 1つの依頼（見出しとその下の説明のまとまり）を1タスクにする。「修正依頼」のような全体の見出しや挨拶はタスクにしない。");
            sb.AppendLine("- title は「画面名や機能名：やること」の形で40字くらいまで。");
            sb.AppendLine("- request は、その件の依頼を1〜3文に整えたもの。元の言葉や数字は変えない。");
            sb.AppendLine("- 「今日」「昨日」「今日の10回目」などの相対的な日付は、今日の日付を使って具体的な日付に直す（例: 2026-12-16 の10回目）。");
            sb.AppendLine("- 「すみません」「指示漏れです」のような謝罪や補足は request から外してよい。");
            sb.AppendLine("- kind: コードを直す件は「改修」。データやログの原因を調べてほしい件は「データ調査」。");
            sb.AppendLine("  依頼の中身が別の場所にある件（「チャットワーク確認してください」「メールを見て」など）は「外部参照」にし、external を true、note にどこを見ればよいかを1行で。");
            sb.AppendLine("- 分け方に迷ったら、分けすぎない。");
            sb.AppendLine();
            sb.AppendLine("返す形（これ以外は書かない）:");
            sb.AppendLine("{\"tasks\":[{\"title\":\"…\",\"request\":\"…\",\"kind\":\"改修|データ調査|外部参照\",\"external\":false,\"note\":\"\"}]}");
            sb.AppendLine();
            sb.AppendLine("依頼文:");
            sb.AppendLine("<<<");
            sb.AppendLine(raw);
            sb.AppendLine(">>>");
            return sb.ToString();
        }

        /// <summary>裏で分ける。終わったら UI スレッドで done(結果, エラー) を呼ぶ。</summary>
        public static void SplitAsync(string claudeExe, string workDir, string raw, Action<List<SplitItem>, string> done)
        {
            var disp = Dispatcher.CurrentDispatcher;
            string prompt = Prompt(raw);
            var th = new Thread(() =>
            {
                List<SplitItem> items = null;
                string err = null;
                try
                {
                    var psi = new ProcessStartInfo(claudeExe)
                    {
                        // 分割だけは軽いモデルでよい（高橋さんの了承 2026-12-16）
                        Arguments = "-p --model haiku --tools \"\" --strict-mcp-config --no-session-persistence",
                        UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                        WorkingDirectory = Directory.Exists(workDir) ? workDir : Environment.CurrentDirectory
                    };
                    using (var p = Process.Start(psi))
                    {
                        var bytes = new UTF8Encoding(false).GetBytes(prompt);
                        p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                        p.StandardInput.Close();
                        var errTask = new StringBuilder();
                        p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (errTask) errTask.AppendLine(e.Data); };
                        p.BeginErrorReadLine();
                        string outText = p.StandardOutput.ReadToEnd();
                        if (!p.WaitForExit(180000)) { try { p.Kill(); } catch { } throw new Exception("3分たっても終わりませんでした"); }
                        int a = outText.IndexOf('{'), b = outText.LastIndexOf('}');
                        if (a < 0 || b <= a) throw new Exception((outText + " " + errTask).Trim());
                        var root = Json.Parse(outText.Substring(a, b - a + 1));
                        items = new List<SplitItem>();
                        foreach (var t in Json.A(root, "tasks"))
                        {
                            var it = new SplitItem
                            {
                                Title = Json.S(t, "title"), Request = Json.S(t, "request"),
                                Kind = Json.S(t, "kind"), Note = Json.S(t, "note"),
                                External = Json.Get(t, "external") is bool && (bool)Json.Get(t, "external")
                            };
                            if (it.Kind == "外部参照") it.External = true;
                            if (it.External) it.Kind = "外部参照";
                            if (it.Kind != "改修" && it.Kind != "データ調査" && it.Kind != "外部参照") it.Kind = "改修";
                            if (it.Title != "") items.Add(it);
                        }
                        if (items.Count == 0) throw new Exception("タスクに分けられませんでした");
                    }
                }
                catch (Exception ex) { err = ex.Message; }
                disp.BeginInvoke(new Action(() => done(items, err)));
            });
            th.IsBackground = true;
            th.Start();
        }
    }
}
