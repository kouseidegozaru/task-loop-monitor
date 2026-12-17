using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Threading;

namespace TaskBoard
{
    public class RepoInfo
    {
        public string Name, Path, Vcs, Branch;
        public List<string> Env = new List<string>();
        /// <summary>repos.json の never_checkin（差分・チェックインから除外するパターン）。</summary>
        public List<string> NeverCheckin = new List<string>();
        public string Build = "", Server = "", CheckinComment = "";
        public string DebugDir = "", DebugDb = "", DebugDbWrite = "";
        public bool Push;
        public string TasksDir { get { return System.IO.Path.Combine(Path, ".tasks"); } }
    }

    public class TaskItem
    {
        public Dictionary<string, object> D;
        public RepoInfo Repo;
        public string FilePath;
        public string Id { get { return S("id"); } }
        public string State { get { return S("state"); } }
        public string S(string k) { return Json.S(D, k); }
        public List<object> A(string k) { return Json.A(D, k); }
        public int N(string k)
        {
            object v = Json.Get(D, k);
            if (v == null || v is string && (string)v == "") return 0;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }
        public bool B(string k) { object v = Json.Get(D, k); return v is bool && (bool)v; }
        public List<string> Files()
        {
            var l = new List<string>();
            foreach (var x in A("planned_files")) l.Add(Convert.ToString(x));
            foreach (var x in A("extra_files")) l.Add(Convert.ToString(x));
            return l;
        }
        /// <summary>文字列配列の項目（lease_files / waiting_files / changed_files など）。</summary>
        public List<string> StrList(string k)
        {
            var l = new List<string>();
            foreach (var x in A(k))
            {
                string s = Convert.ToString(x);
                if (!string.IsNullOrEmpty(s)) l.Add(s);
            }
            return l;
        }
        public bool HasLease { get { return StrList("lease_files").Count > 0; } }
        public string PatchPath { get { return System.IO.Path.Combine(Repo.TasksDir, Id + ".patch"); } }
    }

    public class ConflictException : Exception
    {
        public ConflictException(string m) : base(m) { }
    }

    /// <summary>各リポジトリの .tasks フォルダ（1タスク1JSON）を読み書きする。</summary>
    public class TaskStore
    {
        public static readonly object Delete = new object();
        public string ReposJsonPath;
        public List<RepoInfo> Repos = new List<RepoInfo>();
        public List<TaskItem> Tasks = new List<TaskItem>();
        public string LoadError;
        public event EventHandler Changed;

        readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        readonly DispatcherTimer debounce;

        public TaskStore()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            ReposJsonPath = System.IO.Path.Combine(home, @".claude\skills\task-loop\repos.json");
            // 旧版からの移行直後は旧スキルの repos.json を読む（install が引き継ぐまでの保険）
            if (!File.Exists(ReposJsonPath))
            {
                string old = System.IO.Path.Combine(home, @".claude\skills\task-orchestrator\repos.json");
                if (File.Exists(old)) ReposJsonPath = old;
            }
            debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            debounce.Tick += (s, e) => { debounce.Stop(); Reload(); if (Changed != null) Changed(this, EventArgs.Empty); };
            // 変更通知を取りこぼしても、3秒おきに更新日時を見て読み直す
            poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            poll.Tick += (s, e) =>
            {
                string st = Stamp();
                if (st != lastStamp) { Reload(); if (Changed != null) Changed(this, EventArgs.Empty); }
            };
            poll.Start();
        }

        readonly DispatcherTimer poll;
        string lastStamp = "";

        string Stamp()
        {
            var sb = new StringBuilder();
            foreach (var r in Repos)
            {
                try
                {
                    if (!Directory.Exists(r.TasksDir)) continue;
                    foreach (var f in new DirectoryInfo(r.TasksDir).GetFiles())
                    {
                        var ext = f.Extension.ToLowerInvariant();
                        if (ext != ".json" && ext != ".patch") continue;
                        sb.Append(f.Name).Append(':').Append(f.LastWriteTimeUtc.Ticks).Append(':').Append(f.Length).Append(';');
                    }
                }
                catch { }
            }
            return sb.ToString();
        }

        public void Load()
        {
            LoadError = null;
            Repos.Clear();
            foreach (var w in watchers) w.Dispose();
            watchers.Clear();
            try
            {
                var root = Json.Parse(File.ReadAllText(ReposJsonPath, Encoding.UTF8));
                var repos = Json.Get(root, "repos") as IDictionary<string, object>;
                if (repos != null)
                {
                    foreach (var kv in repos)
                    {
                        var r = new RepoInfo
                        {
                            Name = kv.Key,
                            Path = Json.S(kv.Value, "path"),
                            Vcs = Json.S(kv.Value, "vcs"),
                            Branch = Json.S(kv.Value, "branch")
                        };
                        foreach (var x in Json.A(kv.Value, "env")) r.Env.Add(Convert.ToString(x));
                        foreach (var x in Json.A(kv.Value, "never_checkin")) r.NeverCheckin.Add(Convert.ToString(x));
                        r.Build = Json.S(kv.Value, "build");
                        r.Server = Json.S(kv.Value, "server");
                        r.CheckinComment = Json.S(kv.Value, "checkin_comment");
                        r.DebugDir = Json.S(kv.Value, "debug_dir");
                        r.DebugDb = Json.S(kv.Value, "debug_db");
                        r.DebugDbWrite = Json.S(kv.Value, "debug_db_write");
                        object push = Json.Get(kv.Value, "push");
                        r.Push = push is bool && (bool)push;
                        if (r.Path == "" || !Directory.Exists(r.Path)) continue;
                        Repos.Add(r);
                    }
                }
            }
            catch (Exception ex)
            {
                LoadError = "repos.json を読めませんでした（" + ex.Message + "）";
            }
            foreach (var r in Repos)
            {
                try
                {
                    Directory.CreateDirectory(r.TasksDir);
                    var w = new FileSystemWatcher(r.TasksDir) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
                    FileSystemEventHandler h = (s, e) => Poke(e.Name);
                    w.Changed += h; w.Created += h; w.Deleted += h;
                    w.Renamed += (s, e) => Poke(e.Name);
                    w.EnableRaisingEvents = true;
                    watchers.Add(w);
                }
                catch { }
            }
            Reload();
        }

        void Poke(string name)
        {
            var ext = System.IO.Path.GetExtension(name ?? "").ToLowerInvariant();
            if (ext != ".json" && ext != ".patch") return;
            debounce.Dispatcher.BeginInvoke(new Action(() => { debounce.Stop(); debounce.Start(); }));
        }

        public void Reload()
        {
            lastStamp = Stamp();
            var list = new List<TaskItem>();
            foreach (var r in Repos)
            {
                if (!Directory.Exists(r.TasksDir)) continue;
                foreach (var f in Directory.GetFiles(r.TasksDir, "*.json"))
                {
                    var d = ReadTask(f);
                    if (d == null) continue;
                    if (Json.S(d, "id") == "") d["id"] = System.IO.Path.GetFileNameWithoutExtension(f);
                    list.Add(new TaskItem { D = d, Repo = r, FilePath = f });
                }
            }
            Tasks = list;
        }

        static Dictionary<string, object> ReadTask(string path)
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    var o = Json.Parse(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
                    return o;
                }
                catch (IOException) { Thread.Sleep(80); }
                catch { return null; }
            }
            return null;
        }

        public TaskItem Find(string id)
        {
            return Tasks.FirstOrDefault(t => t.Id == id);
        }

        static FileStream AcquireLock(string dir)
        {
            string p = System.IO.Path.Combine(dir, ".lock");
            for (int i = 0; i < 60; i++)
            {
                try { return new FileStream(p, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { Thread.Sleep(100); }
            }
            throw new ConflictException("ほかの書き込みが進行中です。少し待ってからもう一度押してください。");
        }

        static void WriteAtomic(string path, Dictionary<string, object> d)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, Json.Write(d), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        public static string Now() { return DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"); }

        /// <summary>version と state を確かめてから、変える項目だけ書く。state が変われば history に1件足す。</summary>
        public void Update(TaskItem t, Dictionary<string, object> patch, string comment, string expectState)
        {
            using (AcquireLock(t.Repo.TasksDir))
            {
                if (!File.Exists(t.FilePath)) throw new ConflictException("このタスクは削除されています。");
                var cur = ReadTask(t.FilePath);
                if (cur == null) throw new ConflictException("タスクのファイルを読めませんでした。");
                var curItem = new TaskItem { D = cur, Repo = t.Repo, FilePath = t.FilePath };
                if (curItem.N("version") != t.N("version") || (expectState != null && curItem.State != expectState))
                    throw new ConflictException("このタスクは他の場所で更新されていました。最新の内容を表示し直したので、確認してからもう一度操作してください。");
                string from = curItem.State;
                foreach (var kv in patch)
                {
                    if (kv.Value == Delete) cur.Remove(kv.Key);
                    else cur[kv.Key] = kv.Value;
                }
                string now = Now();
                cur["version"] = curItem.N("version") + 1;
                cur["updated_at"] = now;
                cur["updated_by"] = "app";
                object st;
                if (patch.TryGetValue("state", out st) && st is string && (string)st != from)
                {
                    var hist = Json.A(cur, "history");
                    hist.Add(new Dictionary<string, object> { { "from", from }, { "to", st }, { "by", Orchestrator.UserName + "（アプリ）" }, { "at", now }, { "comment", comment ?? "" } });
                    cur["history"] = hist;
                }
                WriteAtomic(t.FilePath, cur);
                t.D = cur;
            }
        }

        public string NewId()
        {
            string prefix = "t-" + DateTime.Now.ToString("yyyyMMdd") + "-";
            int max = 0;
            foreach (var r in Repos)
            {
                if (!Directory.Exists(r.TasksDir)) continue;
                foreach (var f in Directory.GetFiles(r.TasksDir, prefix + "*.json"))
                {
                    int n;
                    if (int.TryParse(System.IO.Path.GetFileNameWithoutExtension(f).Substring(prefix.Length), out n) && n > max) max = n;
                }
            }
            return prefix + (max + 1).ToString("000");
        }

        public string NewGroupId()
        {
            string prefix = "req-" + DateTime.Now.ToString("yyyyMMdd") + "-";
            int max = 0;
            foreach (var t in Tasks)
            {
                string g = t.S("request_group");
                int n;
                if (g.StartsWith(prefix) && int.TryParse(g.Substring(prefix.Length), out n) && n > max) max = n;
            }
            return prefix + (max + 1);
        }

        public TaskItem Create(RepoInfo repo, string title, string request, string kind, bool urgent)
        {
            return Create(repo, title, request, kind, urgent, null, null, null);
        }

        /// <summary>外部参照（中身が別の場所にある）は「調査済（回答待ち）」で登録し、高橋さんに中身を貼ってもらう。</summary>
        public TaskItem Create(RepoInfo repo, string title, string request, string kind, bool urgent, string requestRaw, string group, string note)
        {
            var t = CreateCore(repo, title, request, kind, urgent);
            var patch = new Dictionary<string, object>();
            if (!string.IsNullOrEmpty(requestRaw)) patch["request_raw"] = requestRaw;
            if (!string.IsNullOrEmpty(group)) patch["request_group"] = group;
            if (kind == "外部参照")
            {
                patch["state"] = "調査済（回答待ち）";
                patch["summary"] = "依頼の中身が別の場所にあります。" + (string.IsNullOrEmpty(note) ? "" : note) + "\n内容を下に貼り付けてください。";
            }
            if (patch.Count > 0)
            {
                using (AcquireLock(repo.TasksDir))
                {
                    foreach (var kv in patch) t.D[kv.Key] = kv.Value;
                    if (patch.ContainsKey("state"))
                    {
                        var h = Json.A(t.D, "history");
                        h.Add(new Dictionary<string, object> { { "from", "未着手" }, { "to", "調査済（回答待ち）" }, { "by", Orchestrator.UserName + "（アプリ）" }, { "at", Now() }, { "comment", "中身が別の場所にあるため回答待ちで登録" } });
                        t.D["history"] = h;
                    }
                    WriteAtomic(t.FilePath, t.D);
                }
            }
            return t;
        }

        TaskItem CreateCore(RepoInfo repo, string title, string request, string kind, bool urgent)
        {
            Directory.CreateDirectory(repo.TasksDir);
            using (AcquireLock(repo.TasksDir))
            {
                string id = NewId();
                string now = Now();
                var d = new Dictionary<string, object>();
                d["id"] = id;
                d["title"] = title;
                d["request"] = request;
                d["source"] = "app";
                d["kind"] = kind;
                d["state"] = "未着手";
                d["phase"] = "調査";
                d["difficulty"] = "未定";
                d["priority"] = urgent ? 1 : 0;
                d["repo"] = repo.Name;
                d["vcs"] = repo.Vcs;
                d["branch"] = repo.Branch;
                d["env"] = repo.Env.Cast<object>().ToList();
                d["questions"] = new List<object>();
                d["inquiries"] = new List<object>();
                // 簡素版: 1タスク=1セッション。予約・差分・使用量はアプリが管理する。
                d["session_id"] = "";
                d["planned_files"] = new List<object>();
                d["changed_files"] = new List<object>();
                d["lease_files"] = new List<object>();
                d["lease_at"] = "";
                d["waiting_files"] = new List<object>();
                d["wait_reason"] = "";
                d["pending_delta"] = "";   // 承認・回答などを保存して開始待ちの差分
                d["pending_at"] = "";
                d["diff_error"] = "";
                d["usage_cumulative"] = new Dictionary<string, object>();
                d["version"] = 1;
                d["created_at"] = now;
                d["updated_at"] = now;
                d["updated_by"] = "app";
                d["history"] = new List<object> { new Dictionary<string, object> { { "from", "" }, { "to", "未着手" }, { "by", Orchestrator.UserName + "（アプリ）" }, { "at", now }, { "comment", "登録" } } };
                string path = System.IO.Path.Combine(repo.TasksDir, id + ".json");
                WriteAtomic(path, d);
                var t = new TaskItem { D = d, Repo = repo, FilePath = path };
                Tasks.Add(t);
                return t;
            }
        }

        /// <summary>機械作成した差分（.tasks/&lt;id&gt;.patch）だけを返す。旧タスクJSONの申告差分（patch項目）は
        /// 現在の差分として見せない。diff_error があるときは古い差分を見せないため null。</summary>
        public string ReadPatch(TaskItem t)
        {
            if (t.S("diff_error") != "") return null;
            if (File.Exists(t.PatchPath)) return File.ReadAllText(t.PatchPath, Encoding.UTF8);
            return null;
        }

        /// <summary>同じリポジトリで予約（lease_files 非空）を保持している他タスク。無ければ null。
        /// 完了・取り下げの残った予約は無視する。手元の Tasks を見るだけ（判定の正本は TryAcquireLease）。</summary>
        public TaskItem LeaseHolder(RepoInfo repo, string excludeId)
        {
            foreach (var t in Tasks)
            {
                if (t.Repo != repo || t.Id == excludeId) continue;
                if (t.State == "完了" || t.State == "取り下げ") continue;
                if (t.HasLease) return t;
            }
            return null;
        }

        /// <summary>予約取得を原子的に試みる。共有ワークスペース直列化のため、同じリポジトリで
        /// 他タスクが lease_files を保持していれば失敗する（ファイル重なりもこれで防げる）。
        /// 判定と書き込みは .tasks のファイルロックの中で、ディスク上の最新JSONに対して行う。
        /// 成功時は lease_files / lease_at を書き、waiting_files / wait_reason を消す。状態は変えない。</summary>
        public bool TryAcquireLease(TaskItem t, List<string> files, out string reason)
        {
            reason = "";
            var want = new List<string>();
            foreach (var f in files ?? new List<string>())
            {
                string s = (f ?? "").Trim().Replace('\\', '/');
                if (s != "" && !want.Contains(s)) want.Add(s);
            }
            using (AcquireLock(t.Repo.TasksDir))
            {
                if (!File.Exists(t.FilePath)) { reason = "このタスクは削除されています。"; return false; }
                var cur = ReadTask(t.FilePath);
                if (cur == null) { reason = "タスクのファイルを読めませんでした。"; return false; }
                var curItem = new TaskItem { D = cur, Repo = t.Repo, FilePath = t.FilePath };
                // 既に自分が保持していれば、追加分を足してそのまま成功（自タスクの予約は競合扱いしない）
                var merged = new List<string>();
                foreach (var f in curItem.StrList("lease_files"))
                {
                    string s = f.Trim().Replace('\\', '/');
                    if (s != "" && !merged.Contains(s)) merged.Add(s);
                }
                // 空の予約は成功にしない（既存予約がある場合の追加なしは成功でよい）
                if (want.Count == 0 && merged.Count == 0)
                {
                    reason = "予約対象ファイルがありません（planned_files / need_files が空です）。" +
                             "変更予定ファイルを入れてから再開してください。";
                    return false;
                }
                // 他タスクの予約を確認（ディスク上の最新）
                foreach (var path in Directory.GetFiles(t.Repo.TasksDir, "*.json"))
                {
                    if (string.Equals(path, t.FilePath, StringComparison.OrdinalIgnoreCase)) continue;
                    var d = ReadTask(path);
                    if (d == null) continue;
                    string st = Json.S(d, "state");
                    if (st == "完了" || st == "取り下げ") continue;
                    var lease = new TaskItem { D = d, Repo = t.Repo, FilePath = path }.StrList("lease_files");
                    if (lease.Count == 0) continue;
                    string title = Json.S(d, "title");
                    reason = "「" + (title == "" ? Json.S(d, "id") : title) + "」が予約中です" +
                             (Json.S(d, "lease_at") == "" ? "" : "（" + Json.S(d, "lease_at") + "〜）") +
                             "。予約が空けば自動で再開します。";
                    return false;
                }
                foreach (var f in want) if (!merged.Contains(f)) merged.Add(f);
                cur["lease_files"] = merged.Cast<object>().ToList();
                if (curItem.S("lease_at") == "") cur["lease_at"] = Now();
                cur["waiting_files"] = new List<object>();
                cur["wait_reason"] = "";
                cur["version"] = curItem.N("version") + 1;
                cur["updated_at"] = Now();
                cur["updated_by"] = "app";
                WriteAtomic(t.FilePath, cur);
                t.D = cur;
                return true;
            }
        }

        /// <summary>予約を手動で解放する（項目を消す）。完了・取り下げ時は Orchestrator / 画面側の更新でも消える。</summary>
        public void ReleaseLease(TaskItem t)
        {
            Update(t, new Dictionary<string, object>
            {
                { "lease_files", new List<object>() }, { "lease_at", "" },
                { "waiting_files", new List<object>() }, { "wait_reason", "" }
            }, "予約を手動で解放", null);
        }

        public static bool LockExpired(TaskItem t)
        {
            DateTime exp;
            return t.S("lock_expires_at") != "" &&
                DateTime.TryParse(t.S("lock_expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out exp) && exp < DateTime.UtcNow;
        }

        /// <summary>オーケストレーターを起動する意味があるか（トークンを使わずにアプリ側で判定する）。</summary>
        public bool HasWork() { return WorkSignature() != ""; }

        /// <summary>動かせるタスクの id と version を並べた文字列。空なら仕事なし。
        /// 同じ中身で何度も起動しないよう、前回の実行が終わった時点の値と比べるのに使う。</summary>
        public string WorkSignature()
        {
            // 簡素版: Scan() が起動し得るタスク。調査（未着手・差し戻し）は予約と無関係に並列可、
            // 待機（競合）・実装待ちは同じリポジトリの予約が空いているときだけ。
            // 承認・回答などの差分を保存した開始待ち（pending_delta）も仕事に含める。
            var sb = new StringBuilder();
            foreach (var t in Tasks.OrderBy(x => x.Id))
            {
                if (t.Id.StartsWith("sample-")) continue;
                string s = t.State;
                bool w = false;
                if (t.S("pending_delta") != "" && s != "完了" && s != "取り下げ")
                    w = true;
                else if (s == "未着手" || s == "差し戻し（調査）" || s == "差し戻し（実装）")
                    w = !(t.S("kind") == "外部参照" && t.S("answer_note") == "" && t.S("request") == "");
                else if (s == "待機（競合）" || s == "実装待ち")
                    // 自タスクの既存予約は競合ではない。他タスクが保持している間は追加取得もできない
                    w = LeaseHolder(t.Repo, t.Id) == null;
                else if (s == "チェックイン中" || (s == "作業中" && t.S("phase") == "チェックイン") ||
                         ((s == "実装中" || s == "検証中") && !t.HasLease))
                    w = true; // Scan が人の確認待ち（ブロック中）へ移す分
                else if (s == "ブロック中" && t.S("block_reason").StartsWith("利用上限"))
                    w = true; // phase=チェックイン の分は Scan が確認待ちへ移す
                if (w) sb.Append(t.Id).Append('@').Append(t.N("version")).Append(';');
            }
            return sb.ToString();
        }
    }
}
