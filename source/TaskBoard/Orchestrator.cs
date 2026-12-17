using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Threading;

namespace TaskBoard
{
    /// <summary>簡素版の核（SessionRunner）。アプリは盤面＋門番で、振り分けLLMは無い。
    /// 1タスク=1作業セッション。session_id をタスクJSONに保存し claude -p --resume で再開する。
    /// セッションは最後にJSON1個だけを返し、状態遷移・予約（リース）・差分作成・使用量集計はアプリが決める。
    /// クラス名は MainWindow 互換のため Orchestrator のまま。</summary>
    public class Orchestrator
    {
        public string WorkDir, LogDir;
        public string ClaudeExe, Model = "", PermissionMode = "auto";
        /// <summary>タスクの読み書き先。MainWindow が自分の TaskStore を入れる（未設定なら自前で読み込む）。</summary>
        public TaskStore Store;
        /// <summary>推定文脈がこれを超えたら、次回は要約引き継ぎで新規セッションにする。</summary>
        public long ContextLimit = 150000;
        /// <summary>同時に走るセッション総数の上限（taskboard.json の max_parallel、既定5、1〜20）。
        /// 調査・実装・承認後の再開など、すべての起動に適用する。</summary>
        public int MaxParallel = 5;

        public string LastError;
        public DateTime? LimitResetAt;
        public DateTime? StartedAt, EndedAt;
        public int? LastExit;
        public string LastLog;
        public Usage LastUsage;
        /// <summary>旧互換（未使用）。</summary>
        public string SignatureAtEnd = null;
        public event EventHandler StatusChanged;
        public event EventHandler OnEnded;

        /// <summary>アプリを使う人の呼び名（taskboard.json の user_name）。履歴と画面の文言に使う。</summary>
        public static string UserName = "あなた";

        class RunInfo
        {
            public string Id;
            public Process Proc;
            public string LogPath;
            public bool IsNewSession;
            public bool HadLease;
            public bool Stopped;
        }

        readonly object gate = new object();
        readonly object scanGate = new object();
        readonly Dictionary<string, RunInfo> running = new Dictionary<string, RunInfo>();
        readonly HashSet<string> starting = new HashSet<string>(); // 起動処理中（並列数の枠を確保済み）
        readonly HashSet<string> applying = new HashSet<string>(); // 終了処理中（差分取得・状態反映）
        readonly List<Process> stopping = new List<Process>(); // 起動した直接の子プロセス（終了確認用、gate の中で読み書き）
        int backgroundOps; // 終了処理スレッドの実行数（applying を先に外す経路も含め、gate の中で読み書き）
        bool shuttingDown; // 終了確定済み。以後は Scan / StartRun で新規起動しない（gate の中で読み書き）
        readonly Dictionary<string, int> autoResumes = new Dictionary<string, int>();
        readonly Dispatcher disp;
        readonly DispatcherTimer limitTimer = new DispatcherTimer();

        public Orchestrator(): this(null) {}

        public Orchestrator(TaskStore store)
        {
            Store = store;
            disp = Dispatcher.CurrentDispatcher;
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            WorkDir = Path.Combine(home, @"Documents\task-orchestrator");
            LogDir = Path.Combine(WorkDir, "logs");
            ClaudeExe = Path.Combine(home, @".local\bin\claude.exe");
            LoadConfig();
            limitTimer.Tick += (s, e) =>
            {
                limitTimer.Stop();
                LimitResetAt = null;
                Raise();
                Scan();
            };
        }

        void LoadConfig()
        {
            // 任意: Documents\task-orchestrator\taskboard.json
            try
            {
                string p = Path.Combine(WorkDir, "taskboard.json");
                if (!File.Exists(p)) return;
                var o = Json.Parse(File.ReadAllText(p, Encoding.UTF8));
                if (Json.S(o, "claude")!= "") ClaudeExe = Json.S(o, "claude");
                if (Json.S(o, "model")!= "") Model = Json.S(o, "model");
                if (Json.S(o, "permission_mode")!= "") PermissionMode = Json.S(o, "permission_mode");
                if (Json.S(o, "user_name")!= "") UserName = Json.S(o, "user_name");
                object cl = Json.Get(o, "context_limit");
                if (cl!= null) try { ContextLimit = Convert.ToInt64(cl, CultureInfo.InvariantCulture);} catch {}
                int mp;
                if (TryParseMaxParallel(Json.Get(o, "max_parallel"), out mp)) MaxParallel = mp;
            }
            catch {}
        }

        static bool TryParseMaxParallel(object v, out int n)
        {
            n = 5;
            if (v == null || v is bool) return false;
            try
            {
                if (v is string)
                {
                    if (!int.TryParse(((string)v).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return false;
                }
                else
                {
                    double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                    if (d != Math.Floor(d)) return false;
                    n = Convert.ToInt32(d, CultureInfo.InvariantCulture);
                }
            }
            catch { return false; }
            return n >= 1 && n <= 20;
        }

        /// <summary>並列数を変更し、taskboard.json の max_parallel に保存する（他の設定項目は残す）。
        /// 上限を下げても実行中セッションは止めない。上げたら待っていたタスクを Scan で起動する。</summary>
        public void SetMaxParallel(int n)
        {
            if (n < 1) n = 1;
            if (n > 20) n = 20;
            SaveMaxParallel(n);
            MaxParallel = n;
            Raise();
            Scan(); // 例外は Scan 側で捕捉して LastError に残す
        }

        void SaveMaxParallel(int n)
        {
            Directory.CreateDirectory(WorkDir);
            string path = Path.Combine(WorkDir, "taskboard.json");
            var o = new Dictionary<string, object>();
            if (File.Exists(path))
            {
                object parsed;
                try { parsed = Json.Parse(File.ReadAllText(path, Encoding.UTF8)); }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("taskboard.json を読めないため並列数を保存できません: " + ex.Message);
                }
                var d = parsed as Dictionary<string, object>;
                if (d == null) throw new InvalidOperationException("taskboard.json の形式が正しくないため並列数を保存できません。");
                o = d;
            }
            o["max_parallel"] = n;
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, Json.Write(o), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        TaskStore EnsureStore()
        {
            if (Store == null) { Store = new TaskStore(); Store.Load();}
            return Store;
        }

        /// <summary>終了確認の対象があるか。実行中だけでなく起動処理中・終了処理中も含める
        /// （終了処理中の直後に Scan が次を起動したり、起動処理中の分が停止対象から漏れたりしないため）。</summary>
        public bool Running { get { lock (gate) return running.Count > 0 || starting.Count > 0 || applying.Count > 0 || backgroundOps > 0;}}

        /// <summary>何も動いていないときだけ終了を確定する（更新再起動用）。
        /// 判定と確定を同じロックで行うので、確認後に始まった分と重ならない。動いていれば false。</summary>
        public bool TryBeginShutdownIfIdle()
        {
            lock (gate)
            {
                if (running.Count > 0 || starting.Count > 0 || applying.Count > 0 || backgroundOps > 0) return false;
                shuttingDown = true;
                return true;
            }
        }

        /// <summary>終了を取り消す（閉じるのをやめた・更新再起動に失敗したとき）。門を開け直す。</summary>
        public void CancelShutdown()
        {
            lock (gate) shuttingDown = false;
        }

        bool IsShuttingDown { get { lock (gate) return shuttingDown;}}

        /// <summary>実際に走っているセッション数（終了処理中・起動処理中は含めない）。</summary>
        public int RunningCount { get { lock (gate) return running.Count;}}

        int SlotCount { get { lock (gate) return running.Count + starting.Count;}}
        bool HasFreeSlot { get { return SlotCount < MaxParallel;}}

        /// <summary>人の確認待ち（チェックイン・予約）で止まっているか。この間は自動開始しない。</summary>
        static bool IsLegacyConfirm(TaskItem t)
        {
            return t.State == "ブロック中" &&
            (t.S("block_reason").StartsWith("チェックイン確認待ち") ||
            t.S("block_reason").StartsWith("予約確認待ち"));
        }

        /// <summary>承認・回答などの差分を保存して開始待ちになっているか。</summary>
        public bool IsQueued(TaskItem t)
        {
            return t!= null && t.S("pending_delta")!= "" &&!IsRunningTask(t.Id) &&
            t.State!= "完了" && t.State!= "取り下げ" &&!IsLegacyConfirm(t);
        }

        /// <summary>並列数上限で待っているか（画面の待機表示用）。</summary>
        public bool IsWaitingForParallel(TaskItem t)
        {
            if (t == null || IsRunningTask(t.Id)) return false;
            if (t.State == "完了" || t.State == "取り下げ") return false;
            if (SlotCount < MaxParallel) return false;
            if (IsLegacyConfirm(t)) return false;
            if (t.S("pending_delta")!= "") return true;
            if (t.State == "待機（競合）" || t.State == "実装待ち")
            return Store!= null && Store.LeaseHolder(t.Repo, t.Id) == null;
            return IsResumable(t);
        }

        string ParallelWaitReason()
        {
            return "並列数上限（実行中 " + RunningCount + " / 上限 " + MaxParallel + "）のため待機中です。枠が空けば自動で再開します。";
        }

        /// <summary>予約待ちのタスクがあるか（旧 Waiting 互換）。</summary>
        public bool Waiting
        {
            get { return Store!= null && Store.Tasks.Any(t => t.State == "待機（競合）");}
        }

        public bool IsRunningTask(string id)
        {
            if (id == null) return false;
            lock (gate) return running.ContainsKey(id) || applying.Contains(id) || starting.Contains(id);
        }

        /// <summary>旧互換: 外部ロックは使わない（アプリ1つが門番）。</summary>
        public bool ExternalLockFresh() { return false;}

        void Raise()
        {
            // 通知先（画面描画）の例外や終了中の Dispatcher への投入失敗で、
            // バックグラウンド経路ごとアプリを落とさない。描画は定期確認でもやり直される。
            try
            {
                var h = StatusChanged;
                if (h == null) return;
                if (disp!= null &&!disp.CheckAccess())
                disp.BeginInvoke(new Action(() => { try { h(this, EventArgs.Empty);} catch {} }));
                else
                h(this, EventArgs.Empty);
            }
            catch {}
        }

        // ================= 起動 =================

        /// <summary>タスクのセッションを起動／再開する。deltaPrompt は差分だけ（承認・回答・差し戻し理由など）。
        /// 新規セッションのときはスキル task-loop を読む指示＋タスク情報を付ける。</summary>
        public void RunTask(TaskItem t, string deltaPrompt)
        {
            if (t == null) return;
            lock (gate) autoResumes.Remove(t.Id);
            string delta = deltaPrompt?? "";
            var store = EnsureStore();
            store.Reload();
            var fresh = store.Find(t.Id)?? t;
            if (fresh.State == "完了" || fresh.State == "取り下げ")
            {
                if (fresh.S("pending_delta")!= "")
                Patch(fresh, new Dictionary<string, object> { { "pending_delta", ""}, { "pending_at", ""}},
                "開始待ちを取り消し", null);
                return;
            }
            // 実行中への二重指示は受け付けない（画面側でも止めている）
            if (IsRunningTask(fresh.Id)) return;
            if (delta!= "")
            {
                // 並列数上限や利用上限で今すぐ始められなくても、承認・回答などの差分を失わない。
                // アプリ再起動を挟んでも残るようタスクJSONへ保存し、開始時に消す。
                Patch(fresh, new Dictionary<string, object>
                {
                    { "pending_delta", delta},
                    { "pending_at", TaskStore.Now()}
                }, "開始待ち", null);
            }
            // 直接起動せず Scan に任せ、既存の優先順位（予約保持再開→待機/実装待ち→調査）で枠を配る
            // Scan が失敗しても保存済みの差分は残り、定期確認で再試行される（例外は Scan 側で捕捉）
            Scan();
        }

        /// <summary>旧互換: 手動実行＝Scan。manual のときは利用上限の待ちを解除する。</summary>
        public void Request() { Request(false);}
        public void Request(bool manual)
        {
            if (manual && LimitResetAt.HasValue) { limitTimer.Stop(); LimitResetAt = null; Raise();}
            Scan();
        }

        public void StopTask(string id)
        {
            RunInfo info;
            lock (gate) running.TryGetValue(id?? "", out info);
            if (info == null) return;
            info.Stopped = true;
            try { if (info.Proc!= null &&!info.Proc.HasExited) info.Proc.Kill();} catch {}
            Raise();
        }

        /// <summary>実行中の全セッションを止める（アプリ終了時など）。各タスクは手動停止としてブロック中になる。
        /// 先に終了を確定して新規起動の門を閉める。起動処理中の分は、登録時点で門が閉じているのを見て
        /// 起動を取りやめる（開始待ち差分は保存し直す）か、起動直後に止められる。</summary>
        public void StopAllTasks()
        {
            List<string> ids;
            lock (gate) { shuttingDown = true; ids = new List<string>(running.Keys);}
            foreach (var id in ids) StopTask(id);
        }

        /// <summary>終了を確定して全セッションへ停止を指示し、起動処理中・終了処理中の
        /// 背景スレッドと、停止指示した直接の子プロセスが終わるまで上限付きで待つ。
        /// 開始待ち差分の保存し直しや終了結果の反映が途中で切れたままアプリが終わらないため。
        /// 上限内に終われば true。終わらなければ false と、残っているものの説明を返す
        /// （呼び出し側は閉じずに門を開け直し、少し待ってから再試行できるようにする）。
        /// UIスレッドから呼ぶと画面が固まるので、背景スレッドから呼ぶこと。</summary>
        public bool StopAllAndWait(int timeoutMs, out string detail)
        {
            detail = "";
            DateTime deadline = DateTime.Now.AddMilliseconds(timeoutMs);
            StopAllTasks(); // 先に門を閉めてから止める（確認後に始まった分も対象）
            while (true)
            {
                // 起動処理中に実行中へ移った分など、最初の停止指示から漏れた分も止める
                List<RunInfo> infos;
                lock (gate) infos = new List<RunInfo>(running.Values);
                foreach (var info in infos)
                {
                    info.Stopped = true;
                    try { if (info.Proc!= null &&!info.Proc.HasExited) info.Proc.Kill();} catch {}
                }
                int run, start, apply, ops, alive;
                lock (gate)
                {
                    run = running.Count; start = starting.Count; apply = applying.Count; ops = backgroundOps;
                    // 終わった子プロセスは確認済みとして外す。起動失敗で残った分もここで見る
                    stopping.RemoveAll(pr => { try { return pr.HasExited;} catch { return true;} });
                    alive = stopping.Count;
                }
                if (run == 0 && start == 0 && apply == 0 && ops == 0 && alive == 0)
                {
                    // 背景の Scan が差分保存などの途中なら、その完了も待つ。
                    // 終了確定後は Scan が新規起動しないので、ここを通れば後始末は終わっている。
                    int remain = (int)(deadline - DateTime.Now).TotalMilliseconds;
                    if (remain < 0) remain = 0;
                    bool entered = false;
                    try
                    {
                        entered = Monitor.TryEnter(scanGate, remain);
                        if (entered)
                        {
                            lock (gate)
                            {
                                if (running.Count == 0 && starting.Count == 0 && applying.Count == 0 &&
                                backgroundOps == 0 && stopping.Count == 0)
                                return true;
                            }
                        }
                    }
                    finally { if (entered) Monitor.Exit(scanGate);}
                    if (DateTime.Now >= deadline)
                    {
                        detail = "タスク確認の処理が終わっていません";
                        return false;
                    }
                    continue;
                }
                if (DateTime.Now >= deadline)
                {
                    var parts = new List<string>();
                    if (run > 0) parts.Add("実行中 " + run + " 件");
                    if (start > 0) parts.Add("起動処理中 " + start + " 件");
                    if (apply > 0 || ops > 0) parts.Add("終了処理中 " + Math.Max(apply, ops) + " 件");
                    if (alive > 0) parts.Add("止まり切っていない claude.exe " + alive + " 件");
                    detail = string.Join("、", parts.ToArray());
                    return false;
                }
                Thread.Sleep(50);
            }
        }

        /// <summary>起動できるタスクを確認して起動する安全な入口。終了処理後・利用上限タイマー・
        /// 定期確認など、どの経路から呼ばれても例外でアプリを落とさない。
        /// 失敗したら LastError に残して false を返し、開始待ち差分は消さずに定期確認で再試行する。</summary>
        public bool Scan()
        {
            try { ScanCore(); return true;}
            catch (Exception ex)
            {
                LastError = "タスク確認に失敗しました: " + ex.Message;
                Raise();
                return false;
            }
        }

        /// <summary>起動できるタスクを、並列数上限（MaxParallel）の範囲で起動する。優先順位:
        /// 1) 予約保持中の実装再開 2) 待機（競合）・実装待ちで予約が空いたもの 3) 未着手などの調査。
        /// 上限到達後は新規起動しない（実行中は止めない）。終了確定後も新規起動しない。
        /// 利用上限の待ち中は何もしない（リセット時刻に自動で Scan し直す）。</summary>
        void ScanCore()
        {
            if (IsShuttingDown) return;
            if (LimitResetAt.HasValue && LimitResetAt.Value > DateTime.Now) return;
            lock (scanGate)
            {
                if (IsShuttingDown) return;
                var store = EnsureStore();
                store.Reload();
                var tasks = store.Tasks
                .Where(t =>!t.Id.StartsWith("sample-") &&!IsRunningTask(t.Id))
                .OrderByDescending(t => t.N("priority"))
                .ThenBy(t => t.S("created_at"), StringComparer.Ordinal)
                .ToList();

                // 0) 自動再開してはいけない途中状態は、人の確認待ち（ブロック中）にする
                var held = new HashSet<string>();
                foreach (var t in tasks)
                {
                    if (IsShuttingDown) break;
                    if (TryBlockLegacy(t)) held.Add(t.Id);
                }
                // 1) 予約保持中の再開（実装・デバッグの続き、利用上限からの復帰、途中状態の復旧）
                //    待機（競合）・実装待ちは追加予約の判定が要るので 2) で扱う
                foreach (var t in tasks)
                {
                    if (IsShuttingDown) break;
                    if (held.Contains(t.Id) || IsRunningTask(t.Id)) continue;
                    if (!t.HasLease) continue;
                    if (t.State == "待機（競合）" || t.State == "実装待ち") continue;
                    if (!IsResumable(t)) continue;
                    if (!HasFreeSlot) break;
                    var outcome = StartRun(t, DeltaForScan(t));
                    if (outcome == StartOutcome.Full || outcome == StartOutcome.Shutdown) break;
                }
                // 2) 待機（競合）・実装待ち: 予約（追加分を含む）が取れれば即再開。
                //    自タスクの既存予約は競合扱いせず、取れなくても既存予約は失わない。
                foreach (var t in tasks)
                {
                    if (IsShuttingDown) break;
                    if (!HasFreeSlot) break;
                    if (held.Contains(t.Id) || IsRunningTask(t.Id)) continue;
                    if (t.State!= "待機（競合）" && t.State!= "実装待ち") continue;
                    var files = CleanFiles(t.StrList("waiting_files"));
                    if (files.Count == 0) files = CleanFiles(t.Files());
                    string reason;
                    store.Reload();
                    var fresh = store.Find(t.Id)?? t;
                    if (fresh.State!= "待機（競合）" && fresh.State!= "実装待ち") continue;
                    if (store.TryAcquireLease(fresh, files, out reason))
                    {
                        string delta = LeaseDelta(fresh);
                        var outcome = StartRun(fresh, delta);
                        if (outcome == StartOutcome.Full || outcome == StartOutcome.Shutdown)
                        {
                            // 予約は取れたが枠が無い／終了確定済み。差分を保存して待たせ、
                            // 枠が空いたら（終了時は次回起動時に）Scan が再開する
                            Patch(fresh, new Dictionary<string, object>
                            {
                                { "pending_delta", delta},
                                { "pending_at", TaskStore.Now()},
                                { "wait_reason", outcome == StartOutcome.Full? ParallelWaitReason()
                                    : "アプリ終了のため開始待ちです。次回起動時に自動で再開します。"}
                            }, outcome == StartOutcome.Full? "並列待ち": "終了待ち", null);
                            break;
                        }
                    }
                    else if (files.Count == 0 &&!fresh.HasLease)
                    {
                        // 空予約では再開しない（待っても空かないので人の確認待ちにする）
                        Patch(fresh, new Dictionary<string, object>
                        {
                            { "state", "ブロック中"}, { "block_reason", reason},
                            { "waiting_files", new List<object>()}, { "wait_reason", ""}
                        }, "予約対象なし", null);
                    }
                    else if (fresh.State == "実装待ち" || fresh.S("wait_reason")!= reason ||
                    !SameFiles(fresh.StrList("waiting_files"), files))
                    Patch(fresh, new Dictionary<string, object>
                    {
                        { "state", "待機（競合）"}, { "waiting_files", files.Cast<object>().ToList()},
                        { "wait_reason", reason}
                    }, "予約待ち", null);
                }
                // 3) 調査（予約なし）: 並列数上限の範囲で起動する
                foreach (var t in tasks)
                {
                    if (IsShuttingDown) break;
                    if (held.Contains(t.Id) || IsRunningTask(t.Id) || t.HasLease) continue;
                    if (!IsResumable(t)) continue;
                    if (t.State == "待機（競合）" || t.State == "実装待ち") continue;
                    if (!HasFreeSlot) break;
                    var outcome = StartRun(t, DeltaForScan(t));
                    if (outcome == StartOutcome.Full || outcome == StartOutcome.Shutdown) break;
                }
            }
            Raise();
        }

        static List<string> CleanFiles(List<string> raw)
        {
            var l = new List<string>();
            foreach (var f in raw?? new List<string>())
            {
                string s = (f?? "").Trim().Replace('\\', '/');
                if (s!= "" &&!l.Contains(s)) l.Add(s);
            }
            return l;
        }

        static bool SameFiles(List<string> a, List<string> b)
        {
            var x = CleanFiles(a);
            if (x.Count!= b.Count) return false;
            foreach (var f in b) if (!x.Contains(f)) return false;
            return true;
        }

        /// <summary>自動再開すると二重チェックイン・無予約実装・計画承認のやり直しになり得る途中状態を、
        /// 人の確認待ち（ブロック中）にする。対象なら true（既存のブロック再開UIで再開できる）。</summary>
        bool TryBlockLegacy(TaskItem t)
        {
            // pending_delta は、人の操作（承認・回答・「対応したので再開」など）か
            // 予約取得済み再開のときだけ保存され、起動時に消える。途中で止まったセッションには
            // 残らないので、pending_delta がある「作業中＋phase=チェックイン」は
            // 人の確認済み・予約取得済みの開始待ちとして通す（起動時に二重チェックイン確認指示を付ける）。
            // pending_delta が無ければ従来どおり確認待ちにする。旧「チェックイン中」は
            // pending_delta があってもまず確認待ちにし、人の再開操作（作業中＋pending_delta）で通す。
            // ブロック再開UIを通った直後（確認待ちの理由が残っている作業中）も通すが、
            // pending_delta が無ければ IsResumable が開始対象にしない（画面の再開操作で開始待ちになる）。
            bool pending = t.S("pending_delta")!= "";
            bool checkin = t.State == "チェックイン中" ||
            ((t.State == "作業中" ||
            (t.State == "ブロック中" && t.S("block_reason").StartsWith("利用上限"))) &&
            t.S("phase") == "チェックイン" &&
            !t.S("block_reason").StartsWith("チェックイン確認待ち") &&
            !pending);
            bool noLeaseImpl = (t.State == "実装中" || t.State == "検証中") &&!t.HasLease;
            if (!checkin &&!noLeaseImpl) return false;
            string reason = checkin
            ? "チェックイン確認待ち: チェックイン工程の途中で止まっています。二重チェックインを避けるため自動再開しません。" +
            "VCSで変更ファイルがチェックイン済みか確認してください。確認できたら「対応したので再開」を押してください。" +
            "再開したセッションには、まずチェックイン済みか確認し、済んでいれば done、未了なら残りだけ行うよう伝えます。"
            : "予約確認待ち: 旧タスクが「" + t.State + "」ですがファイル予約（lease_files）がありません。" +
            "無予約で実装を続けたり計画承認をやり直したりしないよう自動再開しません。" +
            "変更予定・変更済みファイルを確認して「対応したので再開」を押してください。" +
            "再開したセッションには、計画は承認済みとして扱い、編集前に waiting_lease で予約を取り直すよう伝えます。";
            string oldSummary = t.S("summary");
            Patch(t, new Dictionary<string, object>
            {
                { "state", "ブロック中"},
                { "phase", checkin? "チェックイン": "実装"},
                { "block_reason", reason},
                { "summary", oldSummary == "" || oldSummary.StartsWith(reason)? reason: reason + "\n" + oldSummary}
            }, checkin? "チェックイン確認待ち": "予約確認待ち", null);
            return true;
        }

        static bool IsResumable(TaskItem t)
        {
            string s = t.State;
            if (s == "完了" || s == "取り下げ") return false;
            // 人の確認待ち（チェックイン・予約）は、古い pending_delta が残っていても自動再開しない。
            // 人が「対応したので再開」を押すと作業中＋新しい pending_delta になって開始対象になる。
            if (IsLegacyConfirm(t)) return false;
            // 承認・回答などの差分を保存して開始待ちのものは、状態によらず開始対象にする
            // （チェックイン中・予約なし旧実装中は下の判定で自動再開しない）
            bool pending = t.S("pending_delta")!= "";
            // チェックイン中と、予約の無い旧「実装中／検証中」は自動再開しない（TryBlockLegacy で確認待ちにする）
            if (s == "チェックイン中") return false;
            // 作業中＋phase=チェックインは、人の確認済み・予約取得済みである pending_delta がある場合だけ再開する
            // （追加予約後に並列上限で待った分も、枠が空けばこれで始まる）。pending_delta 無しは自動再開しない。
            if (s == "作業中" && t.S("phase") == "チェックイン") return pending;
            if (s == "実装中" || s == "検証中") return t.HasLease;
            // 待機（競合）・実装待ちは Scan の予約判定を通してから再開する
            if (s == "実装待ち" || s == "待機（競合）") return false;
            if (pending) return true;
            if (s == "未着手" || s == "差し戻し（調査）" || s == "差し戻し（実装）") return true;
            if (States.IsRunning(s) || s == "デバッグ待ち") return true; // アプリ再起動などで止まった途中状態
            if (s == "ブロック中" && t.S("block_reason").StartsWith("利用上限"))
            return t.S("phase") != "チェックイン"; // チェックイン工程は利用上限明けでも自動再開しない
            return false;
        }

        static string DeltaForScan(TaskItem t)
        {
            if (t.S("pending_delta")!= "") return t.S("pending_delta");
            if (t.State == "待機（競合）" || t.State == "実装待ち")
            return "予約取得済み。実装を続けてください。";
            if (t.State == "実装中" || t.State == "検証中")
            return "旧タスクの続きです。計画は承認済みとして扱い、計画承認をやり直さず、予約済みファイルの実装・検証を続けてください。";
            if (t.State.StartsWith("差し戻し") && t.S("reject_comment")!= "")
            return "差し戻し理由: " + t.S("reject_comment") + "\n対応して、改めて承認待ちにしてください。";
            if (t.State == "ブロック中")
            return "利用上限がリセットされました。続きを進めてください。";
            return "";
        }

        /// <summary>予約取得後に渡す差分。保存済みの承認・回答などがあれば失わずに合わせる。</summary>
        static string LeaseDelta(TaskItem t)
        {
            string pending = t.S("pending_delta");
            string lease = "予約取得済み。実装を続けてください。";
            if (pending == "") return lease;
            if (pending.IndexOf("予約取得済み", StringComparison.Ordinal) >= 0) return pending;
            return pending + "\n" + lease;
        }

        enum StartOutcome { Started, Full, Skipped, Shutdown }

        /// <summary>並列数の枠を原子的に確保してから起動する。上限到達なら Full（二重開始は Skipped）。
        /// 終了確定後は起動せず Shutdown（呼び出し側が開始待ち差分を保存して次回に回す）。</summary>
        StartOutcome StartRun(TaskItem t, string delta)
        {
            lock (gate)
            {
                if (shuttingDown) return StartOutcome.Shutdown;
                if (running.ContainsKey(t.Id) || applying.Contains(t.Id) || starting.Contains(t.Id))
                return StartOutcome.Skipped;
                if (running.Count + starting.Count >= MaxParallel) return StartOutcome.Full;
                starting.Add(t.Id);
            }
            try { return StartRunCore(t, delta);}
            finally { lock (gate) starting.Remove(t.Id);}
        }

        StartOutcome StartRunCore(TaskItem t, string delta)
        {
            var store = EnsureStore();
            // 最新を読み直す（取り下げ・完了なら起動しない）
            store.Reload();
            var fresh = store.Find(t.Id)?? t;
            // 起動処理中に終了が確定したら、開始待ち差分を消さずに取りやめる
            if (IsShuttingDown) return StartOutcome.Shutdown;
            if (fresh.State == "取り下げ" || fresh.State == "完了")
            {
                if (fresh.S("pending_delta")!= "")
                {
                    try
                    {
                        Patch(fresh, new Dictionary<string, object> { { "pending_delta", ""}, { "pending_at", ""}},
                        "開始待ちを取り消し", null);
                    }
                    catch {}
                }
                return StartOutcome.Skipped;
            }
            if (fresh.S("kind") == "外部参照" && fresh.State == "未着手" &&
            fresh.S("answer_note") == "" && fresh.S("request") == "") return StartOutcome.Skipped;

            // 人が直接再開を押した場合も、確認待ちにすべき途中状態はそのまま起動しない
            if (TryBlockLegacy(fresh)) { Raise(); return StartOutcome.Skipped; }
            delta = delta?? "";
            // 保存済みの承認・回答などが渡された差分に含まれていなければ、失わないよう前に付ける
            string pending = fresh.S("pending_delta");
            if (pending!= "" && delta.IndexOf(pending, StringComparison.Ordinal) < 0)
            delta = pending + (delta == ""? "": "\n" + delta);
            if (fresh.S("phase") == "チェックイン" ||
            fresh.S("block_reason").StartsWith("チェックイン確認待ち"))
            {
                if (delta.IndexOf("二重チェックイン", StringComparison.Ordinal) < 0)
                delta += "\nチェックイン工程の再開です。まずVCSで対象ファイルがチェックイン済みか確認してください。" +
                "済んでいれば二重にチェックインせず done、未了なら残りだけチェックインして done を返してください。";
            }
            else if (fresh.S("block_reason").StartsWith("予約確認待ち"))
            {
                delta += "\n旧タスクの実装・検証の再開です。計画は承認済みとして扱い、計画承認をやり直さないでください。" +
                "予約が無いので、ファイルを変更する前に waiting_lease（need_files=変更予定ファイル）で予約を取り直してください。";
            }

            string sessionId = fresh.S("session_id");
            long contextEst = 0;
            var sess = Json.Get(fresh.D, "usage_session") as Dictionary<string, object>;
            if (sess!= null) try { contextEst = Convert.ToInt64(Json.Get(sess, "context_est")?? 0, CultureInfo.InvariantCulture);} catch {}
            bool handover = sessionId!= "" &&
            (delta.IndexOf("要約引き継ぎ", StringComparison.Ordinal) >= 0 || contextEst > ContextLimit);
            bool isNew = sessionId == "" || handover;
            string prompt = isNew? NewPrompt(fresh, delta, handover): ResumePrompt(delta);

            var info = new RunInfo
            {
                Id = fresh.Id,
                IsNewSession = isNew,
                HadLease = fresh.HasLease,
            };
            // 起動直後の例外でも生きているプロセスを残さないための後始末用
            StreamWriter log = null;
            bool processStarted = false;
            bool exitThreadStarted = false;

            try
            {
                if (!File.Exists(ClaudeExe)) throw new FileNotFoundException("claude.exe が見つかりません: " + ClaudeExe);
                Directory.CreateDirectory(LogDir);
                info.LogPath = Path.Combine(LogDir,
                fresh.Id + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");

                // 状態を作業中にしてから起動（盤面と二重起動防止）
                var startPatch = new Dictionary<string, object>
                {
                    { "state", "作業中"}, { "wait_reason", ""},
                    { "pending_delta", ""}, { "pending_at", ""}
                };
                // デバッグ承認の直後はチェックイン工程。途中で止まったら自動再開しないよう印を付ける
                if (IsDebugApprovalStart(fresh, delta)) startPatch["phase"] = "チェックイン";
                if (fresh.S("block_reason").StartsWith("チェックイン確認待ち") ||
                fresh.S("block_reason").StartsWith("予約確認待ち"))
                startPatch["block_reason"] = "";
                var started = Patch(fresh, startPatch,
                isNew? "セッション開始": "セッション再開", null);
                if (started!= null) fresh = started;

                string args = "-p" +
                (isNew? "": " --resume " + Quote(sessionId)) +
                (Model!= ""? " --model " + Quote(Model): "") +
                " --permission-mode " + Quote(PermissionMode == ""? "auto": PermissionMode) +
                " --output-format json";
                var psi = new ProcessStartInfo(ClaudeExe)
                {
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = Directory.Exists(fresh.Repo.Path)? fresh.Repo.Path: WorkDir
                };
                var p = new Process { StartInfo = psi, EnableRaisingEvents = true};
                info.Proc = p;
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();
                object logGate = new object();
                log = new StreamWriter(info.LogPath, false, new UTF8Encoding(false)) { AutoFlush = true};
                log.WriteLine("# " + DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss") + " 起動: claude " + args + "（" + fresh.Id + "）");
                p.OutputDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    lock (logGate) { stdout.AppendLine(e.Data); try { log.WriteLine(e.Data);} catch {}}
                };
                p.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    lock (logGate) { stderr.AppendLine(e.Data); try { log.WriteLine("[stderr] " + e.Data);} catch {}}
                };
                bool alreadyRunning = false, abortShutdown = false;
                lock (gate)
                {
                    if (running.ContainsKey(fresh.Id)) alreadyRunning = true;
                    else if (shuttingDown) abortShutdown = true;
                    else
                    {
                        starting.Remove(fresh.Id); // 起動処理中から実行中へ枠を引き継ぐ
                        running[fresh.Id] = info;
                    }
                }
                if (alreadyRunning)
                {
                    try { log.Dispose();} catch {}
                    return StartOutcome.Skipped;
                }
                if (abortShutdown)
                {
                    // 起動処理中に終了が確定した。プロセスは起動せず、開始時に消した
                    // 開始待ち差分を保存し直して次回起動時（終了取消後は定期確認）に回す。
                    try { log.Dispose();} catch {}
                    try
                    {
                        Patch(fresh, new Dictionary<string, object>
                        {
                            { "pending_delta", delta},
                            { "pending_at", TaskStore.Now()},
                            { "wait_reason", "アプリ終了のため開始待ちです。次回起動時に自動で再開します。"}
                        }, "終了待ち", null);
                    }
                    catch (Exception ex) { LastError = ex.Message;}
                    Raise();
                    return StartOutcome.Shutdown;
                }
                LastError = null;
                LastLog = info.LogPath;
                StartedAt = DateTime.Now;
                LastExit = null;
                //.NET 4.0 は標準入力の文字コードを選べないので、UTF-8 のバイト列を直接書く
                var bytes = new UTF8Encoding(false).GetBytes(prompt);
                p.Start();
                processStarted = true;
                // 終了時に直接の子プロセスの終了を確認できるよう控える
                // （起動失敗で終了待ちスレッドが無いまま残る分も含む）
                lock (gate)
                {
                    stopping.RemoveAll(pr => { try { return pr.HasExited;} catch { return true;} });
                    stopping.Add(p);
                }
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                // 標準入力の書き込みと終了待ちは起動直後に別スレッドで始める。
                // 書き込みで止まっても・失敗しても、終了待ちと終了処理は必ず走る。
                var stdinThread = new Thread(() =>
                {
                    try
                    {
                        p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                        p.StandardInput.BaseStream.Flush();
                        p.StandardInput.Close();
                    }
                    catch (Exception ex)
                    {
                        // 指示を渡せなかったセッションは残さない。止めれば終了処理が
                        // ブロック中（結果不明）にして、人の再開操作でやり直せる。
                        lock (logGate) { try { log.WriteLine("[stdin] 指示を送れませんでした: " + ex.Message);} catch {}}
                        if (!info.Stopped && !IsShuttingDown)
                        {
                            LastError = "指示をセッションへ送れませんでした: " + ex.Message;
                            Raise();
                        }
                        try { p.StandardInput.Close();} catch {}
                        try { if (!p.HasExited) p.Kill();} catch {}
                    }
                });
                stdinThread.IsBackground = true;
                stdinThread.Start();
                var th = new Thread(() =>
                {
                    int exit = -1;
                    try { p.WaitForExit(); p.WaitForExit(); exit = p.ExitCode;} catch {}
                    lock (logGate) { try { log.Dispose();} catch {}}
                    string outText, errText;
                    lock (logGate) { outText = stdout.ToString(); errText = stderr.ToString();}
                    try { OnRunEnded(info, exit, outText, errText);}
                    catch (Exception ex) { LastError = ex.Message; Raise();}
                });
                th.IsBackground = true;
                th.Start();
                exitThreadStarted = true;
                // 起動直後に終了確定・停止指示が来ていたら止める
                // （StopAllTasks の対象から漏れた分、Kill が Start 前で空振りした分）
                bool stopNow;
                lock (gate) stopNow = shuttingDown || info.Stopped;
                if (stopNow)
                {
                    info.Stopped = true;
                    try { if (!p.HasExited) p.Kill();} catch {}
                }
                Raise();
                return StartOutcome.Started;
            }
            catch (Exception ex)
            {
                // 起動済みプロセスを残したまま起動失敗にしない（再開したセッションとの二重作業防止）
                bool stillAlive = false;
                if (processStarted && info.Proc!= null)
                {
                    try { if (!info.Proc.HasExited) info.Proc.Kill();} catch {}
                    if (!exitThreadStarted)
                    {
                        // 終了待ちスレッドが無いので、ここで終わるまで待ってから失敗にする
                        try { stillAlive = !info.Proc.WaitForExit(5000);} catch {}
                    }
                }
                LastError = ex.Message;
                if (exitThreadStarted)
                {
                    // 終了待ちスレッドが後始末と状態反映を行う。ここでブロック中に上書きしない。
                    Raise();
                    return StartOutcome.Started;
                }
                lock (gate) running.Remove(info.Id);
                if (log!= null) try { log.Dispose();} catch {}
                // 開始待ち差分はここで取り消す（残すと定期確認が失敗を繰り返す）。
                // 理由と再開手段をブロック理由に明示し、「対応したので再開」でやり直せるようにする。
                string reason = "セッションを起動できませんでした: " + ex.Message +
                "\n開始待ちの指示は取り消しました。原因を直してから「対応したので再開」を押してください。";
                if (stillAlive)
                reason += "\n起動したプロセスを止め切れなかった可能性があります。再開する前にタスクマネージャーで claude.exe が残っていないか確認してください。";
                try
                {
                    Patch(fresh, new Dictionary<string, object>
                    {
                        { "state", "ブロック中"},
                        { "block_reason", reason},
                        { "pending_delta", ""}, { "pending_at", ""}, { "wait_reason", ""}
                    }, "起動失敗", null);
                }
                catch (Exception pex)
                {
                    LastError = ex.Message + "（状態の保存にも失敗しました: " + pex.Message + "）";
                }
                Raise();
                return StartOutcome.Skipped;
            }
        }

        /// <summary>デバッグ結果の承認で起動するところか（履歴の直前遷移と承認の差分で判定）。</summary>
        static bool IsDebugApprovalStart(TaskItem t, string delta)
        {
            if (delta == null || delta.IndexOf("承認されました", StringComparison.Ordinal) < 0) return false;
            var hist = t.A("history");
            if (hist.Count == 0) return false;
            var last = hist[hist.Count - 1];
            return Json.S(last, "from") == "デバッグ済（承認待ち）" &&
            Json.S(last, "to") == "作業中" &&
            Json.S(last, "comment").IndexOf("承認", StringComparison.Ordinal) >= 0;
        }

        static string Quote(string s) { return "\"" + (s?? "").Replace("\"", "") + "\"";}

        // ================= プロンプト =================

        static string ResumePrompt(string delta)
        {
            string body = string.IsNullOrEmpty(delta)? "続きを進めてください。": delta.Trim();
            if (body.IndexOf("JSON", StringComparison.Ordinal) < 0)
            body += "\n（最後に指定のJSON1個だけを返してください）";
            return body;
        }

        string NewPrompt(TaskItem t, string delta, bool handover)
        {
            var sb = new StringBuilder();
            sb.AppendLine("スキル task-loop（%USERPROFILE%\\.claude\\skills\\task-loop\\SKILL.md）を最初に読み、その手順に従ってください。");
            sb.AppendLine("あなたはこのタスク専用の作業セッションです。調査→計画の承認→実装→検証→デバッグ→チェックインまで同じセッションで進め、人の承認・回答や予約が必要な所で止まって、最後にJSON1個だけを返してください。");
            sb.AppendLine();
            sb.AppendLine("リポジトリ: " + t.Repo.Name + "（" + t.Repo.Path + "）");
            sb.AppendLine("VCS: " + t.Repo.Vcs + (t.Repo.Branch == ""? "": " / ブランチ: " + t.Repo.Branch));
            if (t.Repo.Build!= "") sb.AppendLine("ビルド: " + t.Repo.Build);
            if (t.Repo.NeverCheckin.Count > 0) sb.AppendLine("never_checkin（差分・チェックインに含めない）: " + string.Join(", ", t.Repo.NeverCheckin.ToArray()));
            if (t.Repo.DebugDir!= "") sb.AppendLine("debug_dir: " + t.Repo.DebugDir);
            if (t.Repo.DebugDb!= "") sb.AppendLine("debug_db: " + t.Repo.DebugDb + (t.Repo.DebugDbWrite == ""? "": "（debug_db_write: " + t.Repo.DebugDbWrite + "）"));
            sb.AppendLine("タスクID: " + t.Id + " / 種別: " + t.S("kind") + (t.N("priority") > 0? " / 急ぎ": ""));
            sb.AppendLine("件名: " + t.S("title"));
            sb.AppendLine("依頼: " + t.S("request"));
            if (t.S("request_raw")!= "" && t.S("request_raw")!= t.S("request"))
            sb.AppendLine("元の依頼全文: " + t.S("request_raw"));
            if (t.S("answer_note")!= "") sb.AppendLine("補足: " + t.S("answer_note"));

            if (handover || t.S("summary")!= "" || t.S("plan")!= "")
            {
                sb.AppendLine();
                sb.AppendLine(handover? "前セッションの要約です。ここから続けてください。": "");
                if (t.S("summary")!= "") sb.AppendLine("summary: " + t.S("summary"));
                if (t.S("plan")!= "") sb.AppendLine("plan: " + t.S("plan"));
                var qs = t.A("questions");
                if (qs.Count > 0)
                {
                    sb.AppendLine("questions:");
                    foreach (var q in qs)
                    sb.AppendLine("- Q: " + Json.S(q, "q") + (Json.S(q, "a") == ""? "": " / A: " + Json.S(q, "a")));
                }
                var planned = t.StrList("planned_files");
                if (planned.Count > 0) sb.AppendLine("planned_files: " + string.Join(", ", planned.ToArray()));
                var changed = t.StrList("changed_files");
                if (changed.Count > 0) sb.AppendLine("changed_files: " + string.Join(", ", changed.ToArray()));
            }

            sb.AppendLine();
            var lease = t.StrList("lease_files");
            if (lease.Count > 0)
            sb.AppendLine("予約取得済みです（" + string.Join(", ", lease.ToArray()) + "）。実装を続けてください。");
            else
            sb.AppendLine("予約は未取得です。ファイルを変更する前に status=waiting_lease で need_files（変更予定ファイル、リポジトリ相対パス）を返して止まってください。予約なしにファイルを変更しないでください。調査だけなら予約は要りません。");

            if (!string.IsNullOrEmpty(delta) && delta.IndexOf("要約引き継ぎ", StringComparison.Ordinal) < 0)
            {
                sb.AppendLine();
                sb.AppendLine("追加指示: " + delta.Trim());
            }

            sb.AppendLine();
            sb.AppendLine("返すJSON（これ以外は書かない）:");
            sb.AppendLine("{\"status\":\"waiting_approval|waiting_answer|waiting_lease|blocked|done\",\"gate\":\"plan|implement|debug|\",\"summary\":\"\",\"planned_files\":[],\"need_files\":[],\"questions\":[{\"q\":\"\",\"a\":\"\"}],\"changed_files\":[]}");
            sb.AppendLine("status: waiting_approval=人の承認待ち（gateで計画/実装/デバッグを区別） / waiting_answer=質問あり / waiting_lease=実装予約が必要 / blocked=進められない（summaryに理由） / done=チェックインまで完了。");
            sb.AppendLine("planned_files=変更予定、changed_files=実際に変更したファイル（どちらもリポジトリ相対パス）。");
            return sb.ToString();
        }

        // ================= 終了処理 =================

        void OnRunEnded(RunInfo info, int exit, string stdout, string stderr)
        {
            // applying は即再開経路で先に外れることがあるため、終了処理スレッド自体も数える
            // （アプリ終了時に結果反映の途中で終わらないよう、完了まで待てるようにする）
            lock (gate) { running.Remove(info.Id); applying.Add(info.Id); backgroundOps++;}
            EndedAt = DateTime.Now;
            LastExit = exit;
            try
            {
                ApplyResult(info, exit, stdout, stderr);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                try
                {
                    var store = EnsureStore();
                    store.Reload();
                    var t = store.Find(info.Id);
                    if (t!= null && t.State!= "取り下げ" && t.State!= "完了")
                    Patch(t, new Dictionary<string, object>
                    {
                        { "state", "ブロック中"},
                        { "block_reason", "終了処理で失敗しました: " + ex.Message}
                    }, "終了処理失敗", null);
                }
                catch {}
            }
            finally
            {
                lock (gate) applying.Remove(info.Id);
            }
            try
            {
                if (OnEnded!= null)
                {
                    var h = OnEnded;
                    if (disp!= null &&!disp.CheckAccess())
                    disp.BeginInvoke(new Action(() => { try { h(this, EventArgs.Empty);} catch {} }));
                    else h(this, EventArgs.Empty);
                }
            }
            catch {}
            Raise();
            try
            {
                // 空いた枠・予約で待っていたタスクを起動。利用上限中・終了確定後は Scan 側で止まり、
                // 例外は Scan 側で捕捉して LastError に残し、定期確認で再試行する。
                Scan();
            }
            finally { lock (gate) backgroundOps--;}
        }

        void ApplyResult(RunInfo info, int exit, string stdout, string stderr)
        {
            var store = EnsureStore();
            store.Reload();
            var t = store.Find(info.Id);
            if (t == null) return;
            bool withdrawn = t.State == "取り下げ" || t.State == "完了";

            var reported = Usage.ParseText(stdout)?? Usage.ParseLog(info.LogPath);
            string resultText = reported!= null? reported.ResultText: "";
            var session = ParseSessionJson(resultText);
            string status = session == null? "": Json.S(session, "status").Trim().ToLowerInvariant();
            string gateName = session == null? "": Json.S(session, "gate").Trim().ToLowerInvariant();
            bool statusOk = status == "waiting_approval" || status == "waiting_answer" ||
            status == "waiting_lease" || status == "blocked" || status == "done";

            // ---- 使用量（累計差分で二重計上しない） ----
            var patch = new Dictionary<string, object>();
            // 開始時に渡した差分は消費済み。終了結果の保存で開始待ちを残さない
            // （waiting_lease で枠が無かった場合だけ、後で改めて保存する）
            patch["pending_delta"] = "";
            patch["pending_at"] = "";
            Usage deltaUsage = null;
            if (reported!= null)
            {
                var baseline = Usage.FromDict(Json.Get(t.D, "usage_session"));
                bool sessionChanged = info.IsNewSession ||
                (baseline.SessionId!= "" && reported.SessionId!= "" && baseline.SessionId!= reported.SessionId);
                deltaUsage = sessionChanged? reported: reported.DeltaFrom(baseline);
                var cumulative = Usage.FromDict(Json.Get(t.D, "usage_cumulative")).Plus(deltaUsage);
                var baseDict = reported.ToDict();
                baseDict["session_id"] = reported.SessionId;
                baseDict["context_est"] = deltaUsage.ContextEstimate();
                patch["usage_cumulative"] = cumulative.ToDict();
                patch["usage_session"] = baseDict;
                if (reported.SessionId!= "") patch["session_id"] = reported.SessionId;
                else if (info.IsNewSession) patch["session_id"] = "";
                LastUsage = deltaUsage;
                Usage.RewriteLog(info.LogPath, reported, deltaUsage);
                Usage.AppendCsv(LogDir, info.Id, info.LogPath, deltaUsage, cumulative);
            }
            else if (info.IsNewSession)
            {
                patch["session_id"] = "";
            }

            if (withdrawn)
            {
                // 実行中に取り下げ・完了されていたら状態は戻さない（使用量だけ記録）
                if (patch.Count > 0) Patch(t, patch, "使用量記録", null);
                return;
            }

            // ---- 手動停止 ----
            if (info.Stopped)
            {
                patch["state"] = "ブロック中";
                patch["block_reason"] = "手動で停止しました。指示を添えて再開できます。";
                Patch(t, patch, "手動停止", null);
                return;
            }

            // ---- 読めない／利用上限 ----
            if (!statusOk)
            {
                var limit = DetectLimit(resultText + "\n" + stderr + "\n" + stdout);
                if (limit.HasValue)
                {
                    LimitResetAt = limit;
                    patch["state"] = "ブロック中";
                    patch["block_reason"] = "利用上限で止まりました。" + limit.Value.ToString("M/d HH:mm") + " ごろに自動で再開します。";
                    Patch(t, patch, "利用上限", null);
                    ScheduleLimitResume();
                    Raise();
                    return;
                }
                string reason = "セッションの結果を読めませんでした（終了コード " + exit + "）。";
                string detail = FirstLines(resultText!= ""? resultText: stderr, 5);
                if (detail!= "") reason += "\n" + detail;
                if ((stderr + resultText).IndexOf("resume", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (stderr + resultText).IndexOf("session", StringComparison.OrdinalIgnoreCase) >= 0)
                reason += "\nセッションを再開できない場合は、指示に「要約引き継ぎ」と書いて再開してください。";
                reason += "\nログ: " + info.LogPath;
                patch["state"] = "ブロック中";
                patch["block_reason"] = reason;
                CaptureDiffIfNeeded(t, patch, t.StrList("changed_files"), true);
                Patch(t, patch, "結果不明", null);
                return;
            }

            // ---- セッション申告の取り込み（厳密検証はしない） ----
            string summary = Json.S(session, "summary");
            if (summary!= "") patch["summary"] = summary;
            var planned = StrListOf(session, "planned_files");
            if (planned.Count > 0) patch["planned_files"] = planned.Cast<object>().ToList();
            var changed = StrListOf(session, "changed_files");
            if (changed.Count > 0) patch["changed_files"] = changed.Cast<object>().ToList();
            var need = StrListOf(session, "need_files");
            var questions = MergeQuestions(t, session);
            if (questions!= null) patch["questions"] = questions;
            if (gateName == "plan") patch["phase"] = "調査";
            else if (gateName == "implement") patch["phase"] = "実装";
            else if (gateName == "debug") patch["phase"] = "デバッグ";
            patch["block_reason"] = "";
            patch["wait_reason"] = "";
            // 承認待ち等まで進んだら、予約取得の繰り返し回数は数え直す
            if (status!= "waiting_lease") lock (gate) autoResumes.Remove(info.Id);

            if (status == "waiting_lease")
            {
                // 予約保持中の追加分（need_files）もここで既存予約へ足す。自タスクの予約は競合扱いしない。
                var files = CleanFiles(need.Count > 0? need: (planned.Count > 0? planned: t.Files()));
                patch["waiting_files"] = files.Cast<object>().ToList();
                // 先に申告内容を保存してから予約を試みる
                var saved = Patch(t, patch, "予約待ち", null)?? t;
                int n;
                lock (gate) { autoResumes.TryGetValue(info.Id, out n);}
                if (n >= 5)
                {
                    Patch(saved, new Dictionary<string, object>
                    {
                        { "state", "ブロック中"},
                        { "block_reason", "予約取得と再開を繰り返しました。指示を添えて再開してください。"}
                    }, "予約待ちの繰り返し", null);
                    return;
                }
                string reason;
                store.Reload();
                var fresh = store.Find(info.Id)?? saved;
                if (store.TryAcquireLease(fresh, files, out reason))
                {
                    string delta = info.HadLease
                    ? "追加予約取得済み。既存予約と合わせて、予約されたファイルだけを編集して実装を続けてください。"
                    : "予約取得済み。実装を続けてください。";
                    // 予約取得済み再開であることを先に開始待ち差分として保存する。
                    // チェックイン工程中でも確認待ちに落とさず再開でき、並列上限・終了確定・
                    // アプリ終了を挟んでも、枠が空いたとき／次回起動時に Scan が再開する。
                    var queued = Patch(fresh, new Dictionary<string, object>
                    {
                        { "pending_delta", delta},
                        { "pending_at", TaskStore.Now()}
                    }, "開始待ち", null);
                    if (queued!= null) fresh = queued;
                    lock (gate) applying.Remove(info.Id); // 同じセッションを即再開するため先に外す
                    var outcome = StartRun(fresh, delta);
                    if (outcome == StartOutcome.Started)
                    {
                        lock (gate) autoResumes[info.Id] = n + 1;
                    }
                    else if (outcome == StartOutcome.Full || outcome == StartOutcome.Shutdown)
                    {
                        // 予約は取れたが並列数の枠が無い／終了確定済み。保存済みの差分で待たせ、
                        // 枠が空いたら（終了時は次回起動時に）Scan が再開する
                        Patch(fresh, new Dictionary<string, object>
                        {
                            { "pending_delta", delta},
                            { "pending_at", TaskStore.Now()},
                            { "wait_reason", outcome == StartOutcome.Full? ParallelWaitReason()
                                : "アプリ終了のため開始待ちです。次回起動時に自動で再開します。"}
                        }, outcome == StartOutcome.Full? "並列待ち": "終了待ち", null);
                    }
                    // Skipped のときも保存済みの差分を残し、定期確認の Scan で再試行する
                    // （確認待ちに落とされた場合は人の再開操作で差分が上書きされる）
                }
                else if (files.Count == 0 &&!fresh.HasLease)
                {
                    // 空予約では無予約のまま再開しない
                    Patch(fresh, new Dictionary<string, object>
                    {
                        { "state", "ブロック中"}, { "block_reason", reason},
                        { "waiting_files", new List<object>()}, { "wait_reason", ""}
                    }, "予約対象なし", null);
                }
                else
                {
                    // 競合で待つ間も既存予約（lease_files）はそのまま保持する。
                    // 予約が空けば Scan が追加分を取得して自動で再開する。
                    lock (gate) autoResumes.Remove(info.Id);
                    Patch(fresh, new Dictionary<string, object>
                    {
                        { "state", "待機（競合）"},
                        { "waiting_files", files.Cast<object>().ToList()},
                        { "wait_reason", reason}
                    }, "予約待ち（競合）", null);
                }
                return;
            }

            if (status == "done")
            {
                patch["state"] = "完了";
                patch["lease_files"] = new List<object>();
                patch["lease_at"] = "";
                patch["waiting_files"] = new List<object>();
                patch["wait_reason"] = "";
                Patch(t, patch, "完了", null);
                return;
            }

            if (status == "blocked")
            {
                patch["state"] = "ブロック中";
                patch["block_reason"] = summary!= ""? summary: "理由は書かれていません。";
                // 予約は解放しない（途中変更を保持）
                CaptureDiffIfNeeded(t, patch, changed, t.HasLease);
                Patch(t, patch, "ブロック", null);
                return;
            }

            if (status == "waiting_answer")
            {
                patch["state"] = "調査済（回答待ち）";
                Patch(t, patch, "回答待ち", null);
                return;
            }

            // waiting_approval: gate で承認待ち状態を決める。差分は承認待ちになる前に機械作成する。
            string nextState;
            if (gateName == "implement") nextState = "検証済（承認待ち）";
            else if (gateName == "debug") nextState = "デバッグ済（承認待ち）";
            else if (gateName == "plan") nextState = "調査済（承認待ち）";
            else nextState = changed.Count > 0? "検証済（承認待ち）": "調査済（承認待ち）";
            patch["state"] = nextState;
            if (nextState == "調査済（承認待ち）" && changed.Count == 0)
            {
                // 計画段階では古い差分を見せない
                try { if (File.Exists(t.PatchPath)) File.Delete(t.PatchPath);} catch {}
                patch["diff_error"] = "";
            }
            else
            {
                CaptureDiffIfNeeded(t, patch, changed, true);
            }
            Patch(t, patch, "承認待ち", null);
        }

        void ScheduleLimitResume()
        {
            if (!LimitResetAt.HasValue) return;
            var wait = LimitResetAt.Value.AddMinutes(2) - DateTime.Now;
            if (wait < TimeSpan.FromMinutes(1)) wait = TimeSpan.FromMinutes(1);
            Action set = () => { try { limitTimer.Stop(); limitTimer.Interval = wait; limitTimer.Start();} catch {} };
            // 終了中の Dispatcher への投入失敗で終了処理ごと落とさない（定期確認でも再開判定される）
            try
            {
                if (disp!= null &&!disp.CheckAccess()) disp.BeginInvoke(set);
                else set();
            }
            catch {}
        }

        static Dictionary<string, object> ParseSessionJson(string resultText)
        {
            try
            {
                if (string.IsNullOrEmpty(resultText)) return null;
                string s = resultText.Trim();
                int a = s.IndexOf('{'), b = s.LastIndexOf('}');
                if (a < 0 || b <= a) return null;
                return Json.Parse(s.Substring(a, b - a + 1)) as Dictionary<string, object>;
            }
            catch { return null;}
        }

        static List<string> StrListOf(Dictionary<string, object> d, string key)
        {
            var l = new List<string>();
            foreach (var x in Json.A(d, key))
            {
                string s = Convert.ToString(x);
                if (!string.IsNullOrEmpty(s) &&!l.Contains(s)) l.Add(s);
            }
            return l;
        }

        /// <summary>質問を既存と統合する（回答済みを消さない）。申告が無ければ null。</summary>
        static List<object> MergeQuestions(TaskItem t, Dictionary<string, object> session)
        {
            var incoming = Json.A(session, "questions");
            if (incoming.Count == 0) return null;
            var merged = new List<object>();
            foreach (var q in t.A("questions"))
            merged.Add(q is Dictionary<string, object>? (object)Json.Copy(q): q);
            foreach (var q in incoming)
            {
                string qText = q is string? (string)q: Json.S(q, "q");
                if (qText == "") continue;
                Dictionary<string, object> found = null;
                foreach (var m in merged)
                {
                    var md = m as Dictionary<string, object>;
                    if (md!= null && Json.S(md, "q") == qText) { found = md; break;}
                }
                if (found == null)
                {
                    merged.Add(q is Dictionary<string, object>? (object)Json.Copy(q)
                    : new Dictionary<string, object> { { "q", qText}, { "a", ""}});
                }
                else if (Json.S(q, "a")!= "")
                {
                    found["a"] = Json.S(q, "a");
                }
            }
            return merged;
        }

        static string FirstLines(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var lines = s.Replace("\r\n", "\n").Split('\n');
            var take = new List<string>();
            foreach (var l in lines)
            {
                if (l.Trim() == "") continue;
                take.Add(l.Trim());
                if (take.Count >= n) break;
            }
            string r = string.Join("\n", take.ToArray());
            return r.Length > 600? r.Substring(0, 600) + "…": r;
        }

        /// <summary>最新を読み直してから更新する。競合したら1回だけ読み直して再試行。</summary>
        TaskItem Patch(TaskItem t, Dictionary<string, object> patch, string comment, string expectState)
        {
            var store = EnsureStore();
            for (int i = 0; i < 2; i++)
            {
                store.Reload();
                var fresh = store.Find(t.Id)?? t;
                try
                {
                    store.Update(fresh, patch, comment, expectState);
                    return fresh;
                }
                catch (ConflictException)
                {
                    if (i == 1) throw;
                }
            }
            return null;
        }

        public string UsageSummary(TaskItem t)
        {
            if (t == null) return "";
            return Usage.FromDict(Json.Get(t.D, "usage_cumulative")).Summary();
        }

        public string LatestLog()
        {
            if (LastLog!= null && File.Exists(LastLog)) return LastLog;
            if (!Directory.Exists(LogDir)) return null;
            return Directory.GetFiles(LogDir, "*.log").OrderByDescending(f => f).FirstOrDefault();
        }

        // ================= 差分の機械作成 =================

        /// <summary>必要なときだけ差分を取得し、結果（成功なら空、失敗・空なら理由）を patch の diff_error に入れる。</summary>
        void CaptureDiffIfNeeded(TaskItem t, Dictionary<string, object> patch, List<string> changed, bool force)
        {
            var files = new List<string>();
            foreach (var f in changed) AddFile(files, f);
            foreach (var f in t.StrList("planned_files")) AddFile(files, f);
            foreach (var f in t.StrList("extra_files")) AddFile(files, f);
            foreach (var f in t.StrList("lease_files")) AddFile(files, f);
            // patch 側で更新される planned_files / changed_files も対象に含める
            object v;
            if (patch.TryGetValue("planned_files", out v))
            foreach (var x in (System.Collections.IEnumerable)v) AddFile(files, Convert.ToString(x));
            if (patch.TryGetValue("changed_files", out v))
            foreach (var x in (System.Collections.IEnumerable)v) AddFile(files, Convert.ToString(x));

            if (!force && changed.Count == 0) return;
            patch["diff_error"] = CaptureDiff(t, files);
        }

        static void AddFile(List<string> files, string f)
        {
            if (!string.IsNullOrEmpty(f) &&!files.Contains(f)) files.Add(f);
        }

        /// <summary>VCS の実差分を.tasks/&lt;id&gt;.patch に保存する。成功なら ""、失敗・空なら理由を返す。
        /// 呼び出しは終了処理のバックグラウンドスレッドから（UIを固めない）。上限60秒。</summary>
        string CaptureDiff(TaskItem t, List<string> rawFiles)
        {
            try
            {
                var files = new List<string>();
                foreach (var f in rawFiles)
                {
                    string rel = NormalizeRel(t.Repo.Path, f);
                    if (rel == "") continue;
                    if (rel == ".tasks" || rel.StartsWith(".tasks/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (IsNeverCheckin(t.Repo, rel)) continue;
                    if (!files.Contains(rel)) files.Add(rel);
                }
                if (files.Count == 0)
                {
                    DeletePatch(t);
                    return "差分対象ファイルがありません（changed_files / planned_files / 予約が空、または除外対象のみ）。";
                }
                string vcs = (t.Repo.Vcs?? "").Trim().ToLowerInvariant();
                var deadline = DateTime.Now.AddSeconds(60);
                string diff;
                string err;
                if (vcs == "git") diff = GitDiff(t, files, deadline, out err);
                else if (vcs == "tfs") diff = TfsDiff(t, files, deadline, out err);
                else { DeletePatch(t); return "VCS が未設定です（repos.json の vcs: " + t.Repo.Vcs + "）。";}

                if (diff == null || diff.Trim() == "")
                {
                    DeletePatch(t);
                    return err!= ""? err
                    : "差分がありませんでした（対象: " + string.Join(", ", files.ToArray()) + "）。";
                }
                Directory.CreateDirectory(t.Repo.TasksDir);
                File.WriteAllText(t.PatchPath, diff, new UTF8Encoding(false));
                return "";
            }
            catch (Exception ex)
            {
                DeletePatch(t);
                return "差分取得に失敗しました: " + ex.Message;
            }
        }

        static void DeletePatch(TaskItem t)
        {
            try { if (File.Exists(t.PatchPath)) File.Delete(t.PatchPath);} catch {}
        }

        static string NormalizeRel(string repoPath, string f)
        {
            string s = (f?? "").Trim().Replace('\\', '/');
            if (s == "") return "";
            string root = (repoPath?? "").Replace('\\', '/').TrimEnd('/');
            if (root!= "" && s.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(root.Length + 1);
            while (s.StartsWith("./")) s = s.Substring(2);
            return s.TrimStart('/');
        }

        static bool IsNeverCheckin(RepoInfo repo, string rel)
        {
            foreach (var pat in repo.NeverCheckin)
            {
                string p = (pat?? "").Trim().Replace('\\', '/');
                if (p == "") continue;
                if (WildMatch(p, rel)) return true;
                if (p.IndexOf('/') < 0 && WildMatch(p, Path.GetFileName(rel))) return true;
            }
            return false;
        }

        static bool WildMatch(string pattern, string value)
        {
            var sb = new StringBuilder("^");
            foreach (char c in pattern)
            {
                if (c == '*') sb.Append(".*");
                else if (c == '?') sb.Append(".");
                else sb.Append(System.Text.RegularExpressions.Regex.Escape(c.ToString()));
            }
            sb.Append("$");
            return System.Text.RegularExpressions.Regex.IsMatch(value, sb.ToString(),
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        static int RemainingMs(DateTime deadline)
        {
            int ms = (int)(deadline - DateTime.Now).TotalMilliseconds;
            return ms < 1000? 1000: ms;
        }

        string GitDiff(TaskItem t, List<string> files, DateTime deadline, out string err)
        {
            err = "";
            var quoted = files.Select(f => Quote(f)).ToArray();
            string outText, errText;
            int exit;
            if (!RunCapture("git", "-C " + Quote(t.Repo.Path) + " diff HEAD -- " + string.Join(" ", quoted),
            t.Repo.Path, Encoding.UTF8, RemainingMs(deadline), out outText, out errText, out exit))
            {
                err = "git diff が時間内に終わりませんでした（60秒）。";
                return null;
            }
            if (exit!= 0 && outText.Trim() == "")
            {
                err = "git diff に失敗しました: " + FirstLines(errText, 3);
                return null;
            }
            var sb = new StringBuilder(outText);
            // 未追跡ファイルは diff HEAD に出ないので、新規ファイルとして差分相当を付ける
            string stOut, stErr;
            int stExit;
            if (RunCapture("git", "-C " + Quote(t.Repo.Path) + " status --porcelain -- " + string.Join(" ", quoted),
            t.Repo.Path, Encoding.UTF8, RemainingMs(deadline), out stOut, out stErr, out stExit) && stExit == 0)
            {
                foreach (var line in stOut.Replace("\r\n", "\n").Split('\n'))
                {
                    if (line.Length < 4 ||!line.StartsWith("??")) continue;
                    string rel = line.Substring(3).Trim().Trim('"').Replace('\\', '/');
                    if (rel == "" || rel.StartsWith(".tasks/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (IsNeverCheckin(t.Repo, rel)) continue;
                    sb.Append(UntrackedDiff(t.Repo.Path, rel));
                }
            }
            return sb.ToString();
        }

        static string UntrackedDiff(string repoPath, string rel)
        {
            string full = Path.Combine(repoPath, rel.Replace('/', '\\'));
            var sb = new StringBuilder();
            sb.AppendLine("diff --git a/" + rel + " b/" + rel);
            sb.AppendLine("new file (untracked)");
            try
            {
                var info = new FileInfo(full);
                if (!info.Exists) { sb.AppendLine("（ファイルがありません）"); return sb.ToString();}
                if (info.Length > 512 * 1024) { sb.AppendLine("（大きいため内容は省略: " + info.Length + " bytes）"); return sb.ToString();}
                var bytes = File.ReadAllBytes(full);
                for (int i = 0; i < Math.Min(bytes.Length, 8192); i++)
                if (bytes[i] == 0) { sb.AppendLine("（バイナリのため内容は省略）"); return sb.ToString();}
                string text = new UTF8Encoding(false, false).GetString(bytes);
                sb.AppendLine("--- /dev/null");
                sb.AppendLine("+++ b/" + rel);
                foreach (var l in text.Replace("\r\n", "\n").Split('\n'))
                sb.AppendLine("+" + l);
            }
            catch (Exception ex)
            {
                sb.AppendLine("（読めませんでした: " + ex.Message + "）");
            }
            return sb.ToString();
        }

        string TfsDiff(TaskItem t, List<string> files, DateTime deadline, out string err)
        {
            err = "";
            // tf は ~/.local\bin\tf.cmd（ラッパー）経由。UseShellExecute=false では.cmd を直接起動できないため cmd.exe /c で呼ぶ。
            var quoted = files.Select(f => Quote(f)).ToArray();
            string outText, errText;
            int exit;
            if (!RunCapture("cmd.exe", "/c tf vc diff " + string.Join(" ", quoted) + " /format:unified",
            t.Repo.Path, Encoding.Default, RemainingMs(deadline), out outText, out errText, out exit))
            {
                err = "tf vc diff が時間内に終わりませんでした（60秒）。";
                return null;
            }
            if (outText.Trim() == "" && exit!= 0)
            {
                err = "tf vc diff に失敗しました: " + FirstLines(errText!= ""? errText: outText, 3);
                return null;
            }
            return outText;
        }

        /// <summary>コマンドを実行して標準出力を取る。時間切れなら殺して false。</summary>
        static bool RunCapture(string exe, string args, string workDir, Encoding enc, int timeoutMs,
        out string stdout, out string stderr, out int exit)
        {
            stdout = ""; stderr = ""; exit = -1;
            var psi = new ProcessStartInfo(exe)
            {
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = enc,
                StandardErrorEncoding = enc,
                WorkingDirectory = Directory.Exists(workDir)? workDir: Environment.CurrentDirectory
            };
            var outSb = new StringBuilder();
            var errSb = new StringBuilder();
            using (var p = new Process { StartInfo = psi})
            {
                p.OutputDataReceived += (s, e) => { if (e.Data!= null) lock (outSb) outSb.AppendLine(e.Data);};
                p.ErrorDataReceived += (s, e) => { if (e.Data!= null) lock (errSb) errSb.AppendLine(e.Data);};
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill();} catch {}
                    return false;
                }
                p.WaitForExit();
                exit = p.ExitCode;
            }
            lock (outSb) stdout = outSb.ToString();
            lock (errSb) stderr = errSb.ToString();
            return true;
        }

        // ================= 利用上限 =================

        /// <summary>テキストから利用上限のメッセージを探し、リセット時刻を返す。分からなければ30分後。無ければ null。</summary>
        static DateTime? DetectLimit(string text)
        {
            try
            {
                if (string.IsNullOrEmpty(text)) return null;
                if (text.Length > 4000) text = text.Substring(text.Length - 4000);
                var m = System.Text.RegularExpressions.Regex.Match(text,
                @"(usage limit|hit your limit|hit my usage limit|rate[_]limit|limit reached|5-hour limit|weekly limit|利用上限)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success) return null;
                string tail = text.Substring(m.Index);
                var ep = System.Text.RegularExpressions.Regex.Match(tail, @"\b(1[7-9]\d{8})\b");
                if (ep.Success)
                {
                    var t = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                    .AddSeconds(long.Parse(ep.Groups[1].Value)).ToLocalTime();
                    if (t > DateTime.Now.AddMinutes(-5) && t < DateTime.Now.AddDays(8)) return t;
                }
                var rs = System.Text.RegularExpressions.Regex.Match(tail,
                @"resets?\s+(?:at\s+)?(\d{1,2})(?::(\d{2}))?\s*(am|pm)?",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (rs.Success)
                {
                    int h = int.Parse(rs.Groups[1].Value);
                    int mi = rs.Groups[2].Success? int.Parse(rs.Groups[2].Value): 0;
                    string ap = rs.Groups[3].Value.ToLowerInvariant();
                    if (ap == "pm" && h < 12) h += 12;
                    if (ap == "am" && h == 12) h = 0;
                    if (h < 24 && mi < 60)
                    {
                        var t = DateTime.Today.AddHours(h).AddMinutes(mi);
                        if (t < DateTime.Now) t = t.AddDays(1);
                        return t;
                    }
                }
                var inh = System.Text.RegularExpressions.Regex.Match(tail,
                @"in (?:about)?(\d+)\s*(hour|minute)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (inh.Success)
                {
                    int n = int.Parse(inh.Groups[1].Value);
                    return inh.Groups[2].Value.ToLowerInvariant().StartsWith("hour")
                    ? DateTime.Now.AddHours(n): DateTime.Now.AddMinutes(n);
                }
                return DateTime.Now.AddMinutes(30);
            }
            catch { return null;}
        }
    }
}
