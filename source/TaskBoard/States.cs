using System.Collections.Generic;
using System.Linq;

namespace TaskBoard
{
    public class Sec
    {
        public string Key;
        public string Color;   // 点の色
        public string[] St;
    }

    /// <summary>盤面の列（セクション）と状態名。列の名前・順序・色は旧版（ディスパッチャ版）どおり。
    /// 簡素版の新状態「作業中」「待機（競合）」は状態名だけでは列が決まらないため、
    /// SecOfTask で工程（phase・履歴）を見て振り分ける。</summary>
    public static class States
    {
        public static readonly Sec[] Secs =
        {
            new Sec { Key = "未着手",   Color = "#73726C", St = new[] { "差し戻し（調査）", "差し戻し（実装）", "未着手", "実装待ち" } },
            new Sec { Key = "回答待ち", Color = "#B0583A", St = new[] { "調査済（回答待ち）", "ブロック中", "失敗" } },
            new Sec { Key = "計画の承認", Color = "#4F7A3A", St = new[] { "調査済（承認待ち）", "調査中" } },
            new Sec { Key = "実装の承認", Color = "#2F6B4F", St = new[] { "検証済（承認待ち）", "実装中", "検証中" } },
            new Sec { Key = "デバッグ", Color = "#7A5C99", St = new[] { "デバッグ待ち", "デバッグ中" } },
            new Sec { Key = "チェックインの承認", Color = "#1F5C45", St = new[] { "デバッグ済（承認待ち）", "チェックイン中" } },
            new Sec { Key = "完了",     Color = "#A6A39B", St = new[] { "完了", "取り下げ" } },
        };

        /// <summary>セッションが作業中の状態（旧工程名を含む）。</summary>
        public static readonly string[] Running = { "作業中", "調査中", "実装中", "検証中", "デバッグ中", "チェックイン中" };
        public static bool IsRunning(string state) { return Running.Contains(state); }

        /// <summary>アプリ／Claude の番（人の対応は要らない）。待機（競合）は予約が空けば自動で再開する。
        /// チェックイン中は二重チェックイン防止のため自動再開せず、人の確認が要る。</summary>
        public static bool ClaudeTurn(string state)
        {
            return (IsRunning(state) && state != "チェックイン中") ||
                   state == "デバッグ待ち" || state == "待機（競合）";
        }

        public static Sec SecOf(string state)
        {
            return Secs.FirstOrDefault(s => s.St.Contains(state));
        }

        static Sec SecByKey(string key)
        {
            return Secs.FirstOrDefault(s => s.Key == key);
        }

        /// <summary>タスク単位で列を決める。旧状態名は Secs のとおり。
        /// 新状態「作業中」「待機（競合）」は、直近の工程遷移（履歴）で振り分ける。
        /// phase は承認待ちになった時点の工程で、作業中は1つ前の工程を指すことがあるため
        /// （例: 計画承認後の実装中も phase=調査）、履歴を優先し、phase は履歴が無いときの補助にする。</summary>
        public static Sec SecOfTask(TaskItem t)
        {
            if (t == null) return null;
            Sec sec = SecOf(t.State);
            if (sec != null) return sec;
            if (t.State != "作業中" && t.State != "待機（競合）") return null;
            string key = WorkSecKey(t);
            return key == null ? null : SecByKey(key);
        }

        /// <summary>「作業中」「待機（競合）」がどの列の作業か（列の Key）。決まらなければ null。</summary>
        static string WorkSecKey(TaskItem t)
        {
            // phase=チェックイン はデバッグ承認の開始時に付く印で、作業中でも正確。
            if (t.S("phase") == "チェックイン") return "チェックインの承認";
            // 履歴を新しい順に見て、直近の工程遷移で決める。
            // ブロック・回答・予約待ち・再開を挟んでも、その前の工程遷移まで遡る。
            var hist = t.A("history");
            for (int i = hist.Count - 1; i >= 0; i--)
            {
                string from = Json.S(hist[i], "from");
                string to = Json.S(hist[i], "to");
                string comment = Json.S(hist[i], "comment");
                if (to != "作業中" && to != "待機（競合）") continue;
                bool rejected = comment.StartsWith("差し戻し");
                if (from == "調査済（承認待ち）") return rejected ? "計画の承認" : "実装の承認";
                if (from == "検証済（承認待ち）") return rejected ? "実装の承認" : "デバッグ";
                if (from == "デバッグ済（承認待ち）") return rejected ? "デバッグ" : "チェックインの承認";
                if (from == "未着手" || from == "差し戻し（調査）") return "計画の承認";
                if (from == "差し戻し（実装）" || from == "実装待ち") return "実装の承認";
                if (from == "デバッグ待ち" || from == "デバッグ中") return "デバッグ";
                if (from == "調査中") return "計画の承認";
                if (from == "実装中" || from == "検証中") return "実装の承認";
                if (from == "チェックイン中") return "チェックインの承認";
                // 回答待ち・ブロック中・失敗・作業中・待機（競合）からの再開は工程を変えないので遡る
            }
            // 履歴で決まらない場合（旧タスク等）は phase で振り分ける。
            string phase = t.S("phase");
            if (phase == "デバッグ") return "デバッグ";
            if (phase == "実装") return "実装の承認";
            if (phase == "調査") return t.State == "待機（競合）" ? "実装の承認" : "計画の承認";
            // phase 不明: 予約待ちは実装に入る所なので実装の承認、作業中は予約があれば実装、無ければ調査（計画の承認）
            if (t.State == "待機（競合）" || t.HasLease) return "実装の承認";
            return "計画の承認";
        }

        /// <summary>予約（リース）を保持している可能性のある状態。実際の判定は lease_files の有無で行う。
        /// ブロック中は途中変更を保持するため予約を解放しない。</summary>
        public static readonly string[] Reserve = { "作業中", "実装中", "検証中", "検証済（承認待ち）", "デバッグ待ち", "デバッグ中", "デバッグ済（承認待ち）", "チェックイン中", "差し戻し（実装）", "ブロック中" };

        public static readonly Dictionary<string, string> Short = new Dictionary<string, string>
        {
            { "未着手", "未着手" }, { "実装待ち", "実装待ち" },
            { "差し戻し（調査）", "差し戻し" }, { "差し戻し（実装）", "差し戻し" },
            { "作業中", "作業中" }, { "調査中", "調査中" }, { "実装中", "実装中" }, { "検証中", "検証中" },
            { "デバッグ待ち", "デバッグ待ち" }, { "デバッグ中", "デバッグ中" }, { "チェックイン中", "チェックイン中" },
            { "調査済（承認待ち）", "計画" }, { "検証済（承認待ち）", "実装" }, { "デバッグ済（承認待ち）", "デバッグ結果" },
            { "調査済（回答待ち）", "質問" }, { "待機（競合）", "競合待ち" },
            { "ブロック中", "ブロック" }, { "失敗", "失敗" },
            { "完了", "完了" }, { "取り下げ", "取り下げ" }
        };

        public static string NormF(string f)
        {
            f = (f ?? "").Trim().Replace('\\', '/');
            if (f.StartsWith("./")) f = f.Substring(2);
            return f.ToLowerInvariant();
        }
    }
}
