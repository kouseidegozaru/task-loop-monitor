using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace TaskBoard
{
    /// <summary>簡素版の画面。複数タスクの作業ループ（1タスク=1作業セッション）を一画面で見る。
    /// 開始・再開・競合判定は核（Orchestrator）が持ち、画面は状態表示と
    /// 承認／差し戻し／回答／再開の差分（delta）を RunTask で渡すだけにする。</summary>
    public partial class MainWindow : Window
    {
        readonly TaskStore store = new TaskStore();
        readonly Orchestrator orch = new Orchestrator();
        readonly Dictionary<string, string> drafts = new Dictionary<string, string>();
        string sel;            // 開いているタスク
        bool creating;         // 新規登録フォームを開いている
        int shownVersion;      // 詳細に表示中の version
        bool busy;
        bool showDone;
        bool stopOnClose;      // 更新再起動で「止めて閉じる」確定済み（終了確認を繰り返さない）
        bool closingDeferred;  // 終了処理の完了待ちで閉じる処理を止めている
        bool shutdownReady;    // 背景処理の完了を確認済み（次に閉じるときはそのまま閉じる）
        bool suppressParallel; // 並列数コンボの初期設定で変更イベントを起こさない
        string lastRunKey = "";   // 実行中タスクの集合（変わったときだけ一覧を描き直す）
        readonly DispatcherTimer flashTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        readonly DispatcherTimer scanTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        Action noteAction;
        StackPanel wdHost;     // 取り下げ確認の置き場
        TextBox errText;

        public MainWindow()
        {
            InitializeComponent();
            orch.Store = store;   // 核と画面で同じ TaskStore を使う
            ParallelBox.ItemsSource = Enumerable.Range(1, 20).ToList();
            suppressParallel = true;
            ParallelBox.SelectedItem = orch.MaxParallel;
            suppressParallel = false;
            store.Changed += (s, e) => OnStoreChanged();
            orch.StatusChanged += (s, e) => { RenderOrch(); RefreshRunState(); };
            flashTimer.Tick += (s, e) => { flashTimer.Stop(); if (noteAction == null) Note.Visibility = Visibility.Collapsed; };
            // 定期確認。動かせるタスクがなければ何も起動しないのは核側の責務。
            scanTimer.Tick += (s, e) => { ScanQuiet(); RenderOrch(); RefreshRunState(); };
            Loaded += (s, e) =>
            {
                store.Load();
                RenderList();
                RenderOrch();
                lastRunKey = RunKey();
                // 引数: --open <id> でそのタスクを開く / --no-auto で自動確認をしない（動作確認用）
                var args = Environment.GetCommandLineArgs();
                bool noAuto = args.Contains("--no-auto");
                int oi = Array.IndexOf(args, "--open");
                if (oi >= 0 && oi + 1 < args.Length) Select(args[oi + 1]);
                if (!noAuto) { scanTimer.Start(); ScanQuiet(); RenderList(); RenderOrch(); lastRunKey = RunKey(); }
                updateTimer.Tick += (s2, e2) => CheckUpdate();
                updateTimer.Start();
            };
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape && DetailLayer.Visibility == Visibility.Visible) CloseDetail(); };
        }

        /// <summary>終了確認。実行中・起動処理中・終了処理中なら「止めて閉じる／閉じない」の2択だけにする
        /// （止めずに閉じると孤児セッションと次回起動時の二重再開になるため）。
        /// 閉じることが決まったら、いったん閉じる処理を止め、新規起動の門を閉めて作業へ停止を指示し、
        /// 起動処理中・終了処理中の背景スレッドと子プロセスが終わるまで背景で待ってから閉じる
        /// （開始待ち差分の保存し直しや終了結果の反映が途中で切れないため。画面は固めない）。
        /// 何も動いていなければ確認は出さず、待ちもすぐ終わる。更新再起動も同じ経路を通る。</summary>
        protected override void OnClosing(CancelEventArgs e)
        {
            if (shutdownReady)
            {
                base.OnClosing(e);
                return;
            }
            if (closingDeferred)
            {
                e.Cancel = true; // 完了待ちの間は閉じ直さない
                base.OnClosing(e);
                return;
            }
            if (orch.Running && !stopOnClose)
            {
                var r = MessageBox.Show(
                    "Claude が作業中です。\n\n「はい」: 作業を止めて閉じる\n「いいえ」: 閉じない（作業を続ける）",
                    "タスクリストを閉じる", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (r != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    base.OnClosing(e);
                    return;
                }
            }
            // 閉じることが決まった。閉じる処理を止め、背景で後始末の完了を待つ。
            e.Cancel = true;
            closingDeferred = true;
            scanTimer.Stop();
            updateTimer.Stop();
            IsEnabled = false;
            flashTimer.Stop();
            noteAction = null;
            NoteBtn.Visibility = Visibility.Collapsed;
            NoteText.Text = "作業を止めて、終了処理が終わるのを待っています…";
            NoteText.Foreground = OK;
            Note.Background = INSET;
            Note.Visibility = Visibility.Visible;
            var th = new Thread(() =>
            {
                bool done = false;
                string detail = "";
                try { done = orch.StopAllAndWait(90000, out detail); }
                catch (Exception ex) { detail = ex.Message; }
                Dispatcher.BeginInvoke(new Action(() => FinishClose(done, detail)));
            });
            th.IsBackground = true;
            th.Start();
            base.OnClosing(e);
        }

        /// <summary>背景の後始末待ちが終わったあとの閉じ直し。上限（90秒）内に終わらなければ
        /// 閉じずに門を開け直し、理由と次の一手を表示する（無限に待たない・黙って閉じない）。
        /// 更新再起動では新しい版の起動が既に始まっているので、待てなくても閉じるのをやめない。</summary>
        void FinishClose(bool done, string detail)
        {
            closingDeferred = false;
            if (done || stopOnClose)
            {
                shutdownReady = true;
                Close();
                return;
            }
            orch.CancelShutdown();
            IsEnabled = true;
            scanTimer.Start();
            updateTimer.Start();
            Note.Visibility = Visibility.Collapsed;
            MessageBox.Show(
                "終了処理を90秒以内に完了できなかったため、画面は閉じませんでした。" +
                (detail == ""? "": "\n残っているもの: " + detail) +
                "\n作業へは停止を指示済みです。少し待ってから、もう一度閉じてください。" +
                "\n繰り返す場合は、タスクマネージャーで claude.exe が残っていないか確認してください。",
                "タスクリストを閉じる", MessageBoxButton.OK, MessageBoxImage.Warning);
            ScanQuiet(); // 閉じないので、開始待ちがあれば通常どおり再開する
            RenderList();
            RenderOrch();
        }

        // ================= 状態の見分け（画面側の分類） =================

        static bool IsDoneState(string s) { return s == "完了" || s == "取り下げ"; }
        static bool IsWorkState(string s)
        {
            return s == "作業中" || s == "調査中" || s == "実装中" || s == "デバッグ中" || s == "デバッグ待ち" || s == "検証中" || s == "チェックイン中";
        }
        static bool IsApprovalState(string s)
        {
            return s == "調査済（承認待ち）" || s == "検証済（承認待ち）" || s == "デバッグ済（承認待ち）";
        }
        /// <summary>人の対応が要る状態か（回答・承認・ブロック）。</summary>
        static bool NeedsUser(TaskItem t)
        {
            return t.State == "調査済（回答待ち）" || IsApprovalState(t.State) || t.State == "ブロック中" || t.State == "失敗";
        }

        bool IsRun(TaskItem t)
        {
            try { return orch.IsRunningTask(t.Id); } catch { return false; }
        }

        string UsageText(TaskItem t)
        {
            try
            {
                string u = Convert.ToString(orch.UsageSummary(t), CultureInfo.InvariantCulture);
                return u == null ? "" : u.Trim();
            }
            catch { return ""; }
        }

        static List<string> StrList(TaskItem t, string key)
        {
            var l = new List<string>();
            foreach (var x in t.A(key))
            {
                string v = Convert.ToString(x, CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(v)) l.Add(v);
            }
            return l;
        }

        static string PatchPathOf(TaskItem t)
        {
            return Path.Combine(t.Repo.TasksDir, t.Id + ".patch");
        }

        /// <summary>notes.md（.tasks\<id>.notes.md）の承認材料。Plan / Debug は節が無ければ null、節が空なら ""。</summary>
        class NotesText
        {
            public string Plan;
            public string Debug;
            public string Error;   // ファイルが無い・読めない理由（読めたら null）
        }

        static NotesText ReadNotes(TaskItem t)
        {
            var n = new NotesText();
            try
            {
                if (t == null || t.Repo == null || string.IsNullOrEmpty(t.Id))
                {
                    n.Error = "notes.mdの場所が分かりません。";
                    return n;
                }
                string path = Path.Combine(t.Repo.TasksDir, t.Id + ".notes.md");
                if (!File.Exists(path))
                {
                    n.Error = "notes.mdがありません。";
                    return n;
                }
                string text;
                // セッションが書き換えている最中でも読めるよう共有で開く
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                    text = sr.ReadToEnd();
                n.Plan = NotesSection(text, "## 計画");
                n.Debug = NotesSection(text, "## デバッグ結果");
            }
            catch (Exception ex)
            {
                n.Plan = null;
                n.Debug = null;
                n.Error = "notes.mdを読み取れませんでした: " + ex.Message;
            }
            return n;
        }

        /// <summary>「## 見出し」の節の中身（次の「## 」見出しまで）。節が無ければ null、空なら ""。</summary>
        static string NotesSection(string text, string heading)
        {
            if (text == null) return null;
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var sb = new StringBuilder();
            bool inside = false;
            foreach (var line in lines)
            {
                string s = line.Trim();
                if (!inside)
                {
                    if (s == heading || s.StartsWith(heading + " ") || s.StartsWith(heading + "　")) inside = true;
                    continue;
                }
                if (s.StartsWith("## ")) break;
                sb.AppendLine(line);
            }
            if (!inside) return null;
            return sb.ToString().Trim();
        }

        /// <summary>承認画面で空欄にしないための理由文。</summary>
        static string NotesProblem(NotesText n, string label, string section)
        {
            if (n.Error != null) return n.Error;
            if (section == null) return "notes.mdに「## " + label + "」節がありません。";
            return "notes.mdの「## " + label + "」節が空です。";
        }

        /// <summary>長い文章は既存の計画表示と同じく600字超で折りたたむ。</summary>
        static void AddLongText(StackPanel body, string label, string text, bool headingShown)
        {
            if (text.Length > 600)
                body.Children.Add(new Expander { Header = T(label + "の全文を見る", 13, false, MUT), Content = Sel(text), Margin = new Thickness(0, 14, 0, 0) });
            else
            {
                if (!headingShown) body.Children.Add(H3(label));
                body.Children.Add(Sel(text));
            }
        }

        // ================= 色・部品 =================

        static readonly Dictionary<string, SolidColorBrush> brushCache = new Dictionary<string, SolidColorBrush>();
        static SolidColorBrush Br(string hex)
        {
            SolidColorBrush b;
            if (!brushCache.TryGetValue(hex, out b))
            {
                b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                b.Freeze();
                brushCache[hex] = b;
            }
            return b;
        }
        static readonly SolidColorBrush MUT = Br("#73726C"), FG = Br("#141413"), BD = Br("#261F1E1D"), BDM = Br("#141F1E1D"),
            INSET = Br("#F0EEE6"), DNG = Br("#B53C33"), ACC = Br("#C96442"), OK = Br("#4F7A3A"), SEV = Br("#B0583A");
        static readonly FontFamily MONO = new FontFamily("BIZ UDGothic, Consolas");

        static TextBlock T(string s, double size = 14, bool bold = false, Brush fg = null)
        {
            var t = new TextBlock { Text = s ?? "", FontSize = size, TextWrapping = TextWrapping.Wrap };
            if (bold) t.FontWeight = FontWeights.SemiBold;
            if (fg != null) t.Foreground = fg;
            return t;
        }

        /// <summary>選択してコピーできる文章。枠・背景なしで TextBlock と同じ見た目にする。
        /// Tab 移動の対象にはしない（クリック／ドラッグで選択して Ctrl+C はできる）。</summary>
        static TextBox Sel(string s, double size = 14, Brush fg = null, bool bold = false)
        {
            var t = new TextBox
            {
                Text = s ?? "", IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                TextWrapping = TextWrapping.Wrap, FontSize = size, Padding = new Thickness(0), Margin = new Thickness(-2, 0, 0, 0),
                FocusVisualStyle = null, IsTabStop = false, VerticalContentAlignment = VerticalAlignment.Top
            };
            if (bold) t.FontWeight = FontWeights.SemiBold;
            if (fg != null) t.Foreground = fg;
            return t;
        }

        /// <summary>太字・色付きのまま選択してコピーできる文章（変更履歴用）。</summary>
        static RichTextBox SelRich(double size = 13)
        {
            var r = new RichTextBox
            {
                IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                FontSize = size, Padding = new Thickness(0), Margin = new Thickness(-2, 0, 0, 8),
                FocusVisualStyle = null, IsTabStop = false, VerticalContentAlignment = VerticalAlignment.Top,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            r.Document.PagePadding = new Thickness(0);
            return r;
        }

        static TextBlock H3(string s)
        {
            var t = T(s, 14, true);
            t.Margin = new Thickness(0, 22, 0, 6);
            return t;
        }

        static Border Box(params UIElement[] kids)
        {
            var sp = new StackPanel();
            foreach (var k in kids) if (k != null) sp.Children.Add(k);
            return new Border { Background = Brushes.White, BorderBrush = BD, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 18), Child = sp };
        }

        static Border Chip(string s, string dot = null, Brush fg = null, Brush bg = null)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            if (dot != null) sp.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = Br(dot), Margin = new Thickness(0, 1, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = s, FontSize = 12, Foreground = fg ?? (dot != null ? FG : MUT) });
            return new Border { Background = bg ?? INSET, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 1, 8, 2), Margin = new Thickness(0, 4, 4, 0), Child = sp };
        }

        Button Btn(string text, string style, Action click)
        {
            var b = new Button { Content = text, Style = (Style)FindResource(style) };
            b.Click += (s, e) => click();
            return b;
        }

        static WrapPanel Row(params UIElement[] kids)
        {
            var w = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            foreach (var k in kids) if (k != null) w.Children.Add(k);
            return w;
        }

        /// <summary>下書きを覚えている入力欄（空のときは薄い説明を出す）</summary>
        Grid TA(string key, string placeholder, double minH = 72)
        {
            string v;
            drafts.TryGetValue(key, out v);
            var tb = new TextBox
            {
                Style = (Style)FindResource("Ta"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = minH,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 320, Text = v ?? "", Tag = key
            };
            var ph = new TextBlock { Text = placeholder, Foreground = MUT, Margin = new Thickness(13, 9, 0, 0), IsHitTestVisible = false, TextWrapping = TextWrapping.Wrap };
            ph.Visibility = string.IsNullOrEmpty(tb.Text) ? Visibility.Visible : Visibility.Collapsed;
            tb.TextChanged += (s, e) => { drafts[key] = tb.Text; ph.Visibility = tb.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; };
            var g = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            g.Children.Add(tb);
            g.Children.Add(ph);
            return g;
        }

        string Gv(string key)
        {
            string v;
            return drafts.TryGetValue(key, out v) && v != null ? v.Trim() : "";
        }

        static string Fmt(string iso)
        {
            if (string.IsNullOrEmpty(iso)) return "";
            DateTime d;
            if (DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d))
                return d.ToLocalTime().ToString("yyyy/M/d HH:mm");
            return iso;
        }

        // ================= お知らせ =================

        void Flash(string msg, bool bad = false, string btn = null, Action act = null)
        {
            NoteText.Text = msg;
            NoteText.Foreground = bad ? DNG : OK;
            Note.Background = bad ? Br("#F9E7E3") : INSET;
            noteAction = act;
            NoteBtn.Visibility = btn != null ? Visibility.Visible : Visibility.Collapsed;
            NoteBtn.Content = btn;
            Note.Visibility = Visibility.Visible;
            flashTimer.Stop();
            flashTimer.Start();
        }

        void NoteBtn_Click(object sender, RoutedEventArgs e)
        {
            var a = noteAction;
            noteAction = null;
            Note.Visibility = Visibility.Collapsed;
            if (a != null) a();
        }

        // ================= 核（Orchestrator）とのやり取り =================

        /// <summary>定期確認・操作後の確認。空振り起動しないのは核側の責務。</summary>
        void ScanQuiet()
        {
            orch.Scan(); // 例外は核側で捕捉して LastError に残し、定期確認で再試行する
        }

        void ScanManual()
        {
            if (orch.Scan()) Flash("動かせるタスクがないか確認しました。");
            else Flash("確認できませんでした: " + orch.LastError, true);
            RenderOrch();
            RefreshRunState();
        }

        string RunKey()
        {
            return string.Join(",", store.Tasks.Where(IsRun).Select(t => t.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray())
                + "|" + orch.RunningCount + "/" + orch.MaxParallel
                + "|" + string.Join(",", store.Tasks.Where(t => orch.IsQueued(t)).Select(t => t.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        }

        /// <summary>実行中の集合が変わったら一覧（と、入力中でなければ詳細）を描き直す。</summary>
        void RefreshRunState()
        {
            string k = RunKey();
            if (k == lastRunKey) return;
            lastRunKey = k;
            RenderList();
            RefreshDetailIfIdle();
        }

        bool Typing()
        {
            return sel != null && drafts.Any(kv => kv.Key.StartsWith(sel + ":") && !string.IsNullOrWhiteSpace(kv.Value));
        }

        void RefreshDetailIfIdle()
        {
            if (creating || sel == null || busy || Typing()) return;
            if (DetailLayer.Visibility != Visibility.Visible) return;
            RenderDetail();
        }

        void RenderOrch()
        {
            int n = orch.RunningCount;
            string count = "（" + n + " / " + orch.MaxParallel + "）";
            if (n > 0)
            {
                OrchDot.Fill = Br("#3D6B99");
                OrchText.Text = "Claude が " + n + " 件作業中" + count;
            }
            else if (orch.LimitResetAt.HasValue)
            {
                OrchDot.Fill = Br("#B0583A");
                OrchText.Text = "利用上限で止まりました。" + orch.LimitResetAt.Value.ToString("M/d HH:mm") + " に自動で再開します" + count;
            }
            else if (!string.IsNullOrEmpty(orch.LastError))
            {
                OrchDot.Fill = DNG;
                OrchText.Text = "エラー: " + orch.LastError + count;
            }
            else
            {
                OrchDot.Fill = Br("#A6A39B");
                OrchText.Text = "待機中" + count;
            }
        }

        void ParallelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (suppressParallel || ParallelBox.SelectedItem == null) return;
            int n = (int)ParallelBox.SelectedItem;
            if (n == orch.MaxParallel) return;
            try
            {
                orch.SetMaxParallel(n);   // 保存して即時反映。上げたら待っていたタスクが始まる
            }
            catch (Exception ex)
            {
                Flash("並列数を保存できませんでした: " + ex.Message, true);
                suppressParallel = true;
                ParallelBox.SelectedItem = orch.MaxParallel;
                suppressParallel = false;
                return;
            }
            RenderList();
            RefreshDetailIfIdle();
            RenderOrch();
            lastRunKey = RunKey();
        }

        void DoneBtn_Click(object sender, RoutedEventArgs e) { showDone = !showDone; RenderList(); }

        void RunBtn_Click(object sender, RoutedEventArgs e) { ScanManual(); }

        void LogBtn_Click(object sender, RoutedEventArgs e)
        {
            string p = null;
            try
            {
                if (Directory.Exists(orch.LogDir))
                    p = Directory.GetFiles(orch.LogDir, "*.log").OrderByDescending(f => File.GetLastWriteTimeUtc(f)).FirstOrDefault();
            }
            catch { }
            if (p == null) { Flash("ログはまだありません。"); return; }
            try { Process.Start("notepad.exe", "\"" + p + "\""); } catch (Exception ex) { Flash(ex.Message, true); }
        }

        // ================= ボード =================

        void OnStoreChanged()
        {
            RenderList();
            if (creating || sel == null || busy) return;
            var t = store.Find(sel);
            if (t == null) { RenderDetail(); return; }
            if (t.N("version") == shownVersion) return;
            if (Typing()) Flash("このタスクが他の場所で更新されました。", false, "最新を表示", RenderDetail);
            else RenderDetail();
        }

        /// <summary>このタスクの予約（lease_files）を待っている他タスク（予約はリポジトリ単位）。</summary>
        List<TaskItem> Blocking(TaskItem t)
        {
            if (StrList(t, "lease_files").Count == 0) return new List<TaskItem>();
            return store.Tasks.Where(u => u.Id != t.Id && u.Repo == t.Repo && !IsDoneState(u.State) &&
                (u.State == "待機（競合）" || StrList(u, "waiting_files").Count > 0)).ToList();
        }

        /// <summary>このタスクが待っている予約の持ち主（同じリポジトリ）。</summary>
        List<TaskItem> WaitingOn(TaskItem t)
        {
            if (t.State != "待機（競合）" && StrList(t, "waiting_files").Count == 0) return new List<TaskItem>();
            return store.Tasks.Where(u => u.Id != t.Id && u.Repo == t.Repo && !IsDoneState(u.State) &&
                StrList(u, "lease_files").Count > 0).ToList();
        }

        IEnumerable<TaskItem> SortSec(string key, IEnumerable<TaskItem> l)
        {
            if (key == "未着手")
                return l.OrderByDescending(t => t.N("priority")).ThenBy(t => t.S("created_at"), StringComparer.Ordinal);
            return l.OrderByDescending(t => NeedsUser(t) && !IsRun(t) ? 1 : 0)
                    .ThenByDescending(t => t.S("updated_at"), StringComparer.Ordinal);
        }

        void RenderList()
        {
            Board.Children.Clear();
            Board.ColumnDefinitions.Clear();
            var groups = States.Secs.Select(s => new { Sec = s, Items = store.Tasks.Where(t => States.SecOfTask(t) == s && !IsDoneState(t.State)).ToList() }).ToList();
            var doneItems = store.Tasks.Where(t => IsDoneState(t.State)).ToList();
            var other = store.Tasks.Where(t => States.SecOfTask(t) == null && !IsDoneState(t.State)).ToList();
            int need = store.Tasks.Count(t => NeedsUser(t) && !IsRun(t));
            if (store.LoadError != null) { Sub.Text = store.LoadError; Sub.Foreground = DNG; }
            else
            {
                Sub.Foreground = MUT;
                Sub.Text = store.Tasks.Count == 0 ? "タスクはまだありません。「新しいタスク」から登録できます。" : need > 0 ? "対応待ち " + need + " 件" : "対応待ちはありません";
            }
            DoneBtn.Content = showDone ? "ボードに戻る" : "完了済み（" + doneItems.Count + "）";
            if (showDone) { RenderDone(doneItems); return; }
            var cols = groups.Where(g => g.Sec.Key != "完了").Select(g => new { Key = g.Sec.Key, Color = g.Sec.Color, Items = g.Items }).ToList();
            if (other.Count > 0) cols.Add(new { Key = "その他", Color = "#B0583A", Items = other });
            int col = 0;
            foreach (var g in cols)
            {
                Board.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var items = SortSec(g.Key, g.Items).ToList();
                var dock = new DockPanel { Margin = new Thickness(6, 0, 6, 0) };
                var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 6, 0, 10) };
                head.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = Br(g.Color), Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center });
                head.Children.Add(new TextBlock { Text = g.Key, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = MUT, VerticalAlignment = VerticalAlignment.Center });
                head.Children.Add(new Border { Background = BDM, CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 0, 7, 1), Margin = new Thickness(8, 0, 0, 0), Child = new TextBlock { Text = items.Count.ToString(), FontSize = 12, Foreground = MUT } });
                DockPanel.SetDock(head, Dock.Top);
                dock.Children.Add(head);
                var cards = new StackPanel();
                foreach (var t in items) cards.Children.Add(Card(t));
                if (items.Count == 0) cards.Children.Add(new TextBlock { Text = "タスクはありません", FontSize = 12, Foreground = MUT, Margin = new Thickness(8, 0, 0, 0) });
                dock.Children.Add(new ScrollViewer { Content = cards, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 2, 0) });
                Grid.SetColumn(dock, col++);
                Board.Children.Add(dock);
            }
        }

        UIElement Card(TaskItem t)
        {
            bool run = IsRun(t);
            bool done = IsDoneState(t.State);
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = t.S("title") == "" ? "(件名なし)" : t.S("title"), TextWrapping = TextWrapping.Wrap, FontSize = 14, Foreground = run ? MUT : FG });
            var chips = new WrapPanel();
            var sec = States.SecOfTask(t);
            // 現在地（状態）
            chips.Children.Add(Chip(t.State == "" ? "状態なし" : t.State, sec != null ? sec.Color : "#B0583A"));
            // セッション有無／実行中
            if (run)
            {
                var rc = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 6, 6, 0) };
                rc.Children.Add(Pulse(Br("#3D6B99")));
                rc.Children.Add(new TextBlock { Text = "実行中", FontSize = 12, Foreground = MUT, Margin = new Thickness(6, 0, 0, 0) });
                chips.Children.Add(rc);
            }
            else if (!done)
            {
                chips.Children.Add(Chip(t.S("session_id") != "" ? "セッション有" : "セッション無"));
            }
            if (!run && orch.IsQueued(t)) chips.Children.Add(Chip("開始待ち", "#B0583A"));
            if (t.S("kind") != "" && t.S("kind") != "改修") chips.Children.Add(Chip(t.S("kind")));
            if (t.N("priority") > 0) chips.Children.Add(Chip("急ぎ", null, ACC, Br("#1AC96442")));
            var b = Blocking(t);
            if (b.Count > 0) chips.Children.Add(Chip(b.Count + "件を待たせています", null, SEV, Br("#F7ECE4")));
            chips.Margin = new Thickness(0, 2, 0, 0);
            sp.Children.Add(chips);
            // 待機理由（並列数上限のときは現在の実行数で出す）
            string waitText = orch.IsWaitingForParallel(t)
                ? "並列数上限（実行中 " + orch.RunningCount + " / 上限 " + orch.MaxParallel + "）のため待機中です。枠が空けば自動で再開します。"
                : t.S("wait_reason");
            if (waitText != "" && !done)
            {
                var wr = T("待機理由: " + waitText, 12, false, SEV);
                wr.Margin = new Thickness(0, 4, 0, 0);
                sp.Children.Add(wr);
            }
            // 使用量
            string usage = UsageText(t);
            if (usage != "")
            {
                var ut = T("使用量 " + usage, 12, false, MUT);
                ut.Margin = new Thickness(0, 4, 0, 0);
                sp.Children.Add(ut);
            }
            bool on = t.Id == sel;
            var card = new Border
            {
                Background = run ? Br("#F3F1EC") : Brushes.White, BorderBrush = on ? FG : run ? Br("#00000000") : BD, BorderThickness = new Thickness(on ? 2 : 1),
                CornerRadius = new CornerRadius(12), Padding = on ? new Thickness(13, 11, 13, 11) : new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 8), Cursor = Cursors.Hand, Child = sp, ToolTip = t.Id + "（" + t.Repo.Name + "）"
            };
            card.MouseEnter += (s, e) => { if (t.Id != sel) card.BorderBrush = Br("#661F1E1D"); };
            card.MouseLeave += (s, e) => { if (t.Id != sel) card.BorderBrush = run ? Br("#00000000") : BD; };
            card.MouseLeftButtonUp += (s, e) => Select(t.Id);
            return card;
        }

        /// <summary>完了・取り下げになった時刻（history の最後の該当エントリ。無ければ updated_at）。</summary>
        static DateTime DoneAt(TaskItem t)
        {
            string at = "";
            foreach (var h in t.A("history"))
            {
                string to = Json.S(h, "to");
                if (to == "完了" || to == "取り下げ") at = Json.S(h, "at");
            }
            if (at == "") at = t.S("updated_at");
            DateTime d;
            if (DateTime.TryParse(at, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d))
                return d.ToLocalTime();
            return DateTime.MinValue;
        }

        /// <summary>完了済み: 新しい順のタイムライン。日付ごとの見出し、左に時刻。</summary>
        void RenderDone(List<TaskItem> list)
        {
            Board.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Board.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(760) });
            Board.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var sp = new StackPanel { Margin = new Thickness(6, 0, 6, 20) };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 6) };
            head.Children.Add(new TextBlock { Text = "完了済み", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = FG });
            head.Children.Add(new TextBlock { Text = "新しい順・" + list.Count + " 件", FontSize = 13, Foreground = MUT, Margin = new Thickness(10, 2, 0, 0) });
            sp.Children.Add(head);
            if (list.Count == 0) sp.Children.Add(T("完了したタスクはまだありません。", 13, false, MUT));
            string lastDay = null;
            foreach (var t in list.Select(x => new { T = x, At = DoneAt(x) }).OrderByDescending(x => x.At).Take(300))
            {
                string day = t.At == DateTime.MinValue ? "日付不明"
                    : t.At.Date == DateTime.Today ? "今日"
                    : t.At.Date == DateTime.Today.AddDays(-1) ? "昨日"
                    : t.At.ToString("M月d日") + "（" + "日月火水木金土"[(int)t.At.DayOfWeek] + "）";
                if (day != lastDay)
                {
                    lastDay = day;
                    var dh = new DockPanel { Margin = new Thickness(0, 16, 0, 8) };
                    dh.Children.Add(new TextBlock { Text = day, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = MUT, Margin = new Thickness(0, 0, 10, 0) });
                    dh.Children.Add(new Border { Height = 1, Background = BD, VerticalAlignment = VerticalAlignment.Center });
                    sp.Children.Add(dh);
                }
                var row = new DockPanel();
                var time = new TextBlock { Text = t.At == DateTime.MinValue ? "" : t.At.ToString("H:mm"), Width = 52, FontSize = 13, Foreground = MUT, Margin = new Thickness(0, 13, 0, 0) };
                DockPanel.SetDock(time, Dock.Left);
                row.Children.Add(time);
                var card = (Border)Card(t.T);
                if (t.T.State == "取り下げ") card.Opacity = 0.7;
                row.Children.Add(card);
                sp.Children.Add(row);
            }
            var sv = new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Grid.SetColumn(sv, 1);
            Board.Children.Add(sv);
        }

        /// <summary>ゆっくり明滅する点（実行中の印）。</summary>
        static UIElement Pulse(Brush fill)
        {
            var e = new Ellipse { Width = 7, Height = 7, Fill = fill, VerticalAlignment = VerticalAlignment.Center };
            var an = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.25, new Duration(TimeSpan.FromSeconds(0.9)))
            { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever };
            e.BeginAnimation(UIElement.OpacityProperty, an);
            return e;
        }

        void Select(string id)
        {
            sel = id;
            creating = false;
            RenderList();
            RenderDetail();
        }

        void CloseDetail()
        {
            sel = null;
            creating = false;
            DetailLayer.Visibility = Visibility.Collapsed;
            RenderList();
        }

        void Veil_Click(object sender, MouseButtonEventArgs e) { CloseDetail(); }

        // ================= 詳細 =================

        void RenderDetail()
        {
            var t = sel == null ? null : store.Find(sel);
            if (t == null)
            {
                if (sel != null) Flash("このタスクは見つかりませんでした。", true);
                CloseDetail();
                return;
            }
            shownVersion = t.N("version");
            string s = t.State;
            var sec = States.SecOfTask(t);
            bool done = IsDoneState(s);
            bool run = IsRun(t);

            // 上のバー
            var bar = new DockPanel { LastChildFill = false };
            var left = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(Chip(s == "" ? "状態なし" : s, sec != null ? sec.Color : "#B0583A"));
            left.Children.Add(Chip(run ? "実行中" : t.S("session_id") != "" ? "セッション有" : "セッション無", run ? "#3D6B99" : null));
            string usage = UsageText(t);
            if (usage != "") left.Children.Add(Chip("使用量 " + usage));
            if (t.S("kind") != "") left.Children.Add(Chip(t.S("kind")));
            if (t.N("priority") > 0) left.Children.Add(Chip("急ぎ", null, ACC, Br("#1AC96442")));
            DockPanel.SetDock(left, Dock.Left);
            bar.Children.Add(left);
            var close = Btn("✕", "Ghost", CloseDetail);
            close.ToolTip = "閉じる（Esc）";
            DockPanel.SetDock(close, Dock.Right);
            bar.Children.Add(close);
            if (!done)
            {
                var wd = Btn("取り下げ", "Ghost", () => Act("withdraw"));
                var urg = Btn(t.N("priority") > 0 ? "急ぎを外す" : "急ぎにする", "Ghost", () => Act("urgent"));
                DockPanel.SetDock(wd, Dock.Right);
                DockPanel.SetDock(urg, Dock.Right);
                bar.Children.Add(wd);
                bar.Children.Add(urg);
                if (run)
                {
                    var stop = Btn("停止", "Ghost", () => Act("stop"));
                    stop.ToolTip = "このタスクのセッションを止めます";
                    DockPanel.SetDock(stop, Dock.Right);
                    bar.Children.Add(stop);
                }
            }
            DetailBar.Child = bar;

            var body = DetailBody;
            body.Children.Clear();
            wdHost = new StackPanel();
            body.Children.Add(wdHost);
            errText = Sel("", 13, DNG);
            errText.Margin = new Thickness(0, 0, 0, 4);
            body.Children.Add(errText);
            var title = Sel(t.S("title") == "" ? "(件名なし)" : t.S("title"), 20, null, true);
            title.Margin = new Thickness(0, 4, 0, 16);
            body.Children.Add(title);

            var act = ActionBox(t);
            if (act != null) body.Children.Add(act);

            string detailWait = orch.IsWaitingForParallel(t)
                ? "並列数上限（実行中 " + orch.RunningCount + " / 上限 " + orch.MaxParallel + "）のため待機中です。枠が空けば自動で再開します。"
                : t.S("wait_reason");
            if (detailWait != "" && !done)
                body.Children.Add(Box(T("待機理由", 14, true), Sel(detailWait)));
            var w = WaitingOn(t);
            if (w.Count > 0)
                body.Children.Add(Box(Sel("ファイルの予約が重なるため、次のタスクの完了待ちです：" + string.Join("、", w.Select(u => u.S("title") == "" ? u.Id : u.S("title")).ToArray()))));
            if (t.S("reject_comment") != "" && !done)
                body.Children.Add(Box(T("差し戻し理由", 14, true), Sel(t.S("reject_comment"))));

            // 依頼
            body.Children.Add(H3("依頼"));
            body.Children.Add(Sel(t.S("request") == "" ? "（依頼文はありません）" : t.S("request")));
            if (t.S("request_raw") != "" && t.S("request_raw") != t.S("request"))
                body.Children.Add(new Expander { Header = T("元の依頼全文を見る", 13, false, MUT), Content = Sel(t.S("request_raw")), Margin = new Thickness(0, 10, 0, 0) });

            // ブロック理由が summary にだけある場合は操作の枠に出すので、概要では繰り返さない
            bool summaryInBlockBox = !run && (s == "ブロック中" || s == "失敗") &&
                t.S("block_reason") == "" && t.S("wait_reason") == "";
            if (t.S("summary") != "" && !summaryInBlockBox) { body.Children.Add(H3("概要")); body.Children.Add(Sel(t.S("summary"))); }

            // 質問と回答（回答入力は操作の枠に出るので、ここは記録として出す）
            var qs = t.A("questions").Select(Q).ToList();
            if (qs.Count > 0 && (s != "調査済（回答待ち）" || qs.Any(q => Json.S(q, "a") != "")))
            {
                body.Children.Add(H3("質問と回答"));
                foreach (var q in qs)
                {
                    var qq = Sel(Json.S(q, "q"), 14, null, true);
                    qq.Margin = new Thickness(0, 4, 0, 2);
                    body.Children.Add(qq);
                    var qa = Sel(Json.S(q, "a") != "" ? "→ " + Json.S(q, "a") : "未回答", 14, MUT);
                    qa.Margin = new Thickness(0, 0, 0, 8);
                    body.Children.Add(qa);
                }
            }
            if (t.S("report") != "") { body.Children.Add(H3("調査報告")); body.Children.Add(Sel(t.S("report"))); }
            if (t.S("assumptions") != "") { body.Children.Add(H3("解釈と前提")); body.Children.Add(Sel(t.S("assumptions"))); }
            // 計画・デバッグ結果は notes.md を正とし、旧項目（plan / test_result / debug）は
            // notes.md に無い場合だけ出す（重複表示を避ける）。
            var notes = ReadNotes(t);
            if (!string.IsNullOrEmpty(notes.Plan))
                AddLongText(body, "計画", notes.Plan, false);
            else
            {
                bool planApproval = s == "調査済（承認待ち）";
                if (planApproval)
                {
                    body.Children.Add(H3("計画"));
                    body.Children.Add(Sel(NotesProblem(notes, "計画", notes.Plan) +
                        (t.S("plan") != "" ? "旧項目の計画を表示しています。" : ""), 13, DNG));
                }
                if (t.S("plan") != "") AddLongText(body, "計画", t.S("plan"), planApproval);
            }

            // ファイル（変更・予定・予約・待機）
            body.Children.Add(H3("変更ファイル"));
            AddFileList(body, StrList(t, "changed_files"), "変更ファイルはまだありません。");
            var planned = StrList(t, "planned_files");
            if (planned.Count > 0) { body.Children.Add(H3("変更予定のファイル")); AddFileList(body, planned, null); }
            var lease = StrList(t, "lease_files");
            if (lease.Count > 0) { body.Children.Add(H3("予約中のファイル")); AddFileList(body, lease, null); }
            var waiting = StrList(t, "waiting_files");
            if (waiting.Count > 0) { body.Children.Add(H3("競合で待っているファイル")); AddFileList(body, waiting, null); }
            // 解放ボタンは予約保持中だけ。待機中（waiting のみ）に出すと予約なしで進む空予約経路になる。
            if (!done && lease.Count > 0)
                body.Children.Add(Row(Btn("予約を解放", "Btn", () => Act("release"))));

            if (!string.IsNullOrEmpty(notes.Debug))
                AddLongText(body, "デバッグ結果", notes.Debug, false);
            else
            {
                bool debugApproval = s == "デバッグ済（承認待ち）";
                bool hasOldDebug = t.S("test_result") != "" || Json.Get(t.D, "debug") is Dictionary<string, object>;
                if (debugApproval)
                {
                    body.Children.Add(H3("デバッグ結果"));
                    body.Children.Add(Sel(NotesProblem(notes, "デバッグ結果", notes.Debug) +
                        (hasOldDebug ? "旧項目のデバッグ結果を表示しています。" : ""), 13, DNG));
                }
                if (t.S("test_result") != "") { body.Children.Add(H3("テスト結果")); body.Children.Add(Sel(t.S("test_result"))); }
                DebugView(body, t);
            }

            // 差分（欄は消さない。取れなければ理由を出す）
            body.Children.Add(H3("差分"));
            string patch = null;
            string patchErr = null;
            try { patch = store.ReadPatch(t); }
            catch (Exception ex) { patchErr = ex.Message; }
            if (!string.IsNullOrEmpty(patch)) body.Children.Add(DiffView(t, patch));
            else if (patchErr != null) body.Children.Add(Sel("差分を取得できませんでした: " + patchErr, 13, DNG));
            else if (t.S("diff_error") != "") body.Children.Add(Sel("差分を取得できませんでした: " + t.S("diff_error"), 13, DNG));
            else body.Children.Add(Sel("差分はまだありません。", 13, MUT));

            body.Children.Add(MoreInfo(t));

            DetailLayer.Visibility = Visibility.Visible;
            DetailScroll.ScrollToTop();
        }

        static void AddFileList(StackPanel body, List<string> files, string emptyText)
        {
            if (files.Count == 0)
            {
                if (emptyText != null) body.Children.Add(Sel(emptyText, 13, MUT));
                return;
            }
            foreach (var f in files)
            {
                var fb = Sel(f, 12);
                fb.FontFamily = MONO;
                fb.Margin = new Thickness(0);
                body.Children.Add(fb);
            }
        }

        /// <summary>デバッグ: Claude が自動で確かめた結果と、人が確かめる手順。</summary>
        void DebugView(StackPanel body, TaskItem t)
        {
            var d = Json.Get(t.D, "debug") as Dictionary<string, object>;
            if (d == null) return;
            body.Children.Add(H3("デバッグ"));
            var auto = Json.A(d, "auto");
            if (auto.Count > 0)
            {
                body.Children.Add(T("Claude が確かめたこと", 13, true, MUT));
                foreach (var o in auto)
                {
                    var a = o as Dictionary<string, object>;
                    if (a == null) continue;
                    string r = Json.S(a, "result");
                    var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
                    var mark = new TextBlock { Text = r == "ok" ? "✓" : r == "ng" ? "✕" : "－", Width = 22, FontWeight = FontWeights.SemiBold,
                        Foreground = r == "ok" ? Br("#4F7A3A") : r == "ng" ? DNG : MUT };
                    DockPanel.SetDock(mark, Dock.Left);
                    row.Children.Add(mark);
                    var sp = new StackPanel();
                    sp.Children.Add(Sel(Json.S(a, "check"), 14, FG));
                    if (Json.S(a, "detail") != "") sp.Children.Add(Sel(Json.S(a, "detail"), 12, MUT));
                    row.Children.Add(sp);
                    body.Children.Add(row);
                }
            }
            var manual = Json.A(d, "manual");
            if (manual.Count > 0)
            {
                var hd = T(Orchestrator.UserName + "に確かめてほしいこと（承認の前に）", 13, true, MUT);
                hd.Margin = new Thickness(0, 12, 0, 0);
                body.Children.Add(hd);
                int i = 0;
                foreach (var o in manual)
                {
                    var m = o as Dictionary<string, object>;
                    if (m == null) continue;
                    i++;
                    string key = "dbg:" + t.Id + ":" + i;
                    var sp = new StackPanel();
                    sp.Children.Add(Sel(Json.S(m, "step"), 14, FG));
                    if (Json.S(m, "expect") != "") sp.Children.Add(Sel("→ " + Json.S(m, "expect"), 12, MUT));
                    // 手順の文章を選択できるよう、チェックボックスの Content には入れず横に並べる
                    var cb = new CheckBox { IsChecked = drafts.ContainsKey(key), Margin = new Thickness(0, 3, 6, 0), VerticalAlignment = VerticalAlignment.Top };
                    cb.Checked += (s, e) => drafts[key] = "1";
                    cb.Unchecked += (s, e) => drafts.Remove(key);
                    var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
                    DockPanel.SetDock(cb, Dock.Left);
                    row.Children.Add(cb);
                    row.Children.Add(sp);
                    body.Children.Add(row);
                }
            }
            string dir = Json.S(d, "dir");
            if (dir != "")
            {
                var link = Btn("資料のフォルダを開く", "Ghost", () => { try { Process.Start("explorer.exe", "\"" + dir + "\""); } catch { } });
                link.HorizontalAlignment = HorizontalAlignment.Left;
                link.Margin = new Thickness(0, 10, 0, 0);
                body.Children.Add(link);
            }
        }

        UIElement MoreInfo(TaskItem t)
        {
            var sp = new StackPanel();
            sp.Children.Add(H3("項目"));
            var meta = new WrapPanel();
            var m = new[]
            {
                new[] { "ID", t.Id }, new[] { "種別", t.S("kind") }, new[] { "状態", t.State },
                new[] { "セッション", t.S("session_id") == "" ? "なし" : t.S("session_id") },
                new[] { "使用量", UsageText(t) },
                new[] { "リポジトリ", t.S("repo") }, new[] { "優先度", t.N("priority") > 0 ? "急ぎ" : "通常" },
                new[] { "登録", Fmt(t.S("created_at")) }, new[] { "更新", Fmt(t.S("updated_at")) },
                new[] { "バージョン", t.S("version") }, new[] { "ファイル", t.FilePath }
            };
            foreach (var x in m)
            {
                if (x[1] == "") continue;
                var cell = new StackPanel { Width = x[0] == "ファイル" || x[0] == "セッション" ? 700 : 170, Margin = new Thickness(0, 0, 12, 8) };
                cell.Children.Add(T(x[0], 12, false, MUT));
                cell.Children.Add(Sel(x[1], 13));
                meta.Children.Add(cell);
            }
            sp.Children.Add(new Border { BorderBrush = BD, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 10, 14, 2), Child = meta });
            if (t.S("block_reason") != "" && t.State != "ブロック中") { sp.Children.Add(H3("前回止まった理由")); sp.Children.Add(Sel(t.S("block_reason"))); }
            sp.Children.Add(H3("変更履歴"));
            var hist = t.A("history");
            if (hist.Count == 0) sp.Children.Add(Sel("履歴はまだありません。", 13, MUT));
            for (int i = hist.Count - 1; i >= 0; i--)
            {
                var h = hist[i];
                var tb = SelRich(13);
                var para = new System.Windows.Documents.Paragraph { Margin = new Thickness(0) };
                para.Inlines.Add(new System.Windows.Documents.Run((Json.S(h, "from") == "" ? "（新規）" : Json.S(h, "from")) + " → "));
                para.Inlines.Add(new System.Windows.Documents.Bold(new System.Windows.Documents.Run(Json.S(h, "to"))));
                para.Inlines.Add(new System.Windows.Documents.Run("　" + Json.S(h, "by") + "　" + Fmt(Json.S(h, "at"))) { Foreground = MUT });
                if (Json.S(h, "comment") != "") { para.Inlines.Add(new System.Windows.Documents.LineBreak()); para.Inlines.Add(new System.Windows.Documents.Run(Json.S(h, "comment"))); }
                tb.Document.Blocks.Clear();
                tb.Document.Blocks.Add(para);
                sp.Children.Add(tb);
            }
            var openDir = Btn("フォルダを開く", "Btn", () => { try { Process.Start("explorer.exe", "/select,\"" + t.FilePath + "\""); } catch { } });
            openDir.Margin = new Thickness(0, 12, 0, 0);
            openDir.HorizontalAlignment = HorizontalAlignment.Left;
            sp.Children.Add(openDir);
            return new Expander { Header = T("詳細情報", 13, false, MUT), Content = sp, Margin = new Thickness(0, 28, 0, 0), BorderBrush = BD, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 8, 0, 0) };
        }

        // ---- 操作の枠（状態ごと） ----

        static object Q(object q) { return q is string ? new Dictionary<string, object> { { "q", q } } : q; }

        UIElement ActionBox(TaskItem t)
        {
            string s = t.State, id = t.Id;
            bool run = IsRun(t);
            if (run)
            {
                return Box(T("Claude が作業中です", 14, true),
                    Sel("終わるとこの画面に結果が出ます。止めたいときは上の「停止」を押してください。", 13, MUT));
            }
            if (orch.IsQueued(t))
            {
                // 承認・回答などの指示は保存済み。ここで再操作させて差分を上書きしない
                var kids = new List<UIElement>();
                kids.Add(T(orch.IsWaitingForParallel(t) ? "並列数上限のため待機中です" : "開始待ちです", 14, true));
                kids.Add(Sel("承認・回答などの指示は保存済みです。枠が空けば自動で始まります（実行中 " +
                    orch.RunningCount + " / 上限 " + orch.MaxParallel + "）。", 13, MUT));
                if (t.S("wait_reason") != "" && !orch.IsWaitingForParallel(t)) kids.Add(Sel(t.S("wait_reason")));
                kids.Add(Row(Btn("今すぐ確認", "Btn", ScanManual)));
                return Box(kids.ToArray());
            }
            if (s == "調査済（回答待ち）")
            {
                var qs = t.A("questions").Select(Q).ToList();
                var open = Enumerable.Range(0, qs.Count).Where(i => Json.S(qs[i], "a") == "").ToList();
                bool ext = t.S("kind") == "外部参照" && qs.Count == 0;
                var kids = new List<UIElement>();
                kids.Add(T(ext ? "依頼の中身" : open.Count > 1 ? "質問 " + open.Count + "件" : "質問", 14, true));
                if (open.Count > 0)
                {
                    int n = 0;
                    foreach (var i in open)
                    {
                        var qq = Sel((open.Count > 1 ? ++n + ". " : "") + Json.S(qs[i], "q"), 14, null, true);
                        qq.Margin = new Thickness(0, 10, 0, 0);
                        kids.Add(qq);
                        if (Json.S(qs[i], "detail") != "") kids.Add(Sel(Json.S(qs[i], "detail"), 13, MUT));
                        kids.Add(TA(id + ":q" + i, "回答を入力"));
                    }
                    kids.Add(TA(id + ":memo", "補足（任意）", 52));
                }
                else if (ext)
                {
                    kids.Add(Sel("チャットワークなどの内容を貼り付けてください。", 14));
                    kids.Add(TA(id + ":memo", "依頼の中身（必須）"));
                }
                else
                {
                    kids.Add(Sel("未回答の質問はありません。", 14));
                    kids.Add(TA(id + ":memo", "補足（任意）"));
                }
                kids.Add(Row(Btn(ext ? "送って調査を始める" : "回答して再開", "Pri", () => Act("answer"))));
                return Box(kids.ToArray());
            }
            if (s == "ブロック中" || s == "失敗")
            {
                // 理由は block_reason / wait_reason、無ければ summary（核が summary に理由を入れる場合）
                string reason = t.S("block_reason") != "" ? t.S("block_reason")
                    : t.S("wait_reason") != "" ? t.S("wait_reason") : t.S("summary");
                return Box(T((s == "失敗" ? "失敗" : "ブロック") + "の理由", 14, true), Sel(reason == "" ? "理由は書かれていません。" : reason),
                    TA(id + ":memo", "対応した内容（任意）"),
                    Row(Btn("対応したので再開", "Pri", () => Act("resume"))));
            }
            if (IsApprovalState(s))
            {
                var kids = new List<UIElement>();
                string what = s == "調査済（承認待ち）" ? "計画" : s == "検証済（承認待ち）" ? "実装" : "デバッグ結果";
                kids.Add(T(what + "の承認", 14, true));
                var b = Blocking(t);
                if (b.Count > 0)
                {
                    var bt = Sel("このタスクの予約を " + b.Count + " 件が待っています", 13, MUT);
                    bt.Margin = new Thickness(0, 4, 0, 0);
                    kids.Add(bt);
                }
                var row = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
                row.Children.Add(Btn(what + "を承認", "Pri", () => Act("approve")));
                var rej = new StackPanel { Margin = new Thickness(0, 12, 0, 0), Visibility = Gv(id + ":rej") != "" ? Visibility.Visible : Visibility.Collapsed };
                rej.Children.Add(TA(id + ":rej", "差し戻す理由（必須）"));
                rej.Children.Add(Row(Btn("差し戻す", "Neg", () => Act("reject"))));
                row.Children.Add(Btn("差し戻す…", "Btn", () => { rej.Visibility = Visibility.Visible; }));
                kids.Add(row);
                kids.Add(rej);
                return Box(kids.ToArray());
            }
            if (s == "待機（競合）")
            {
                var kids = new List<UIElement>();
                kids.Add(T("競合のため待機中です", 14, true));
                if (t.S("wait_reason") != "") kids.Add(Sel(t.S("wait_reason")));
                kids.Add(Sel("予約が空けば自動で始まります。", 13, MUT));
                kids.Add(Row(Btn("今すぐ確認", "Btn", ScanManual)));
                return Box(kids.ToArray());
            }
            if (s == "未着手" || s == "実装待ち" || s == "差し戻し（調査）" || s == "差し戻し（実装）")
            {
                return Box(T("まだ始まっていません", 14, true),
                    Sel("定期確認で自動で始まります。", 13, MUT),
                    Row(Btn("今すぐ確認", "Btn", ScanManual)));
            }
            if (IsWorkState(s))
            {
                // 状態は作業中だがセッションは動いていない（中断・再起動後など）
                return Box(T("作業中のはずですが、セッションは動いていません", 14, true),
                    Sel("再開すると同じセッションで続きを行います。", 13, MUT),
                    Row(Btn("再開する", "Pri", () => Act("restart")), Btn("今すぐ確認", "Btn", ScanManual)));
            }
            if (!IsDoneState(s) && s != "")
            {
                return Box(Sel("状態「" + s + "」", 14, null, true),
                    Row(Btn("今すぐ確認", "Btn", ScanManual)));
            }
            return null;
        }

        // ---- 差分 ----

        class DFile { public string Name = ""; public List<string> Meta = new List<string>(); public List<string[]> Lines = new List<string[]>(); public int Add, Del; }

        static List<DFile> ParseDiff(string text)
        {
            var L = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var files = new List<DFile>();
            DFile f = null;
            int ro = 0, rn = 0, o = 0, n = 0;
            bool inHunk = false;
            var hunkRe = new Regex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@");
            for (int i = 0; i < L.Length; i++)
            {
                string s = L[i];
                if (inHunk && (ro > 0 || rn > 0) && f != null)
                {
                    char c = s.Length > 0 ? s[0] : ' ';
                    if (c == '+') { f.Lines.Add(new[] { "a", "", (n++).ToString(), s.Substring(1) }); rn--; f.Add++; continue; }
                    if (c == '-') { f.Lines.Add(new[] { "r", (o++).ToString(), "", s.Substring(1) }); ro--; f.Del++; continue; }
                    if (c == ' ') { f.Lines.Add(new[] { "x", (o++).ToString(), (n++).ToString(), s.Length > 0 ? s.Substring(1) : "" }); ro--; rn--; continue; }
                    if (c == '\\') { f.Lines.Add(new[] { "m", "", "", s }); continue; }
                }
                var m = hunkRe.Match(s);
                if (m.Success)
                {
                    if (f == null) { f = new DFile(); files.Add(f); }
                    f.Lines.Add(new[] { "h", "", "", s });
                    o = int.Parse(m.Groups[1].Value); n = int.Parse(m.Groups[3].Value);
                    ro = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 1;
                    rn = m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : 1;
                    inHunk = true;
                    continue;
                }
                if (s.StartsWith("diff --git ") || s.StartsWith("Index: "))
                {
                    f = new DFile(); files.Add(f); inHunk = false;
                    var g = Regex.Match(s, @"^diff --git a/(.+?) b/(.+)$");
                    f.Name = g.Success ? g.Groups[2].Value : s.StartsWith("Index: ") ? s.Substring(7).Trim() : "";
                    continue;
                }
                if (s.StartsWith("--- ") && i + 1 < L.Length && L[i + 1].StartsWith("+++ "))
                {
                    if (f == null || f.Lines.Count > 0) { f = new DFile(); files.Add(f); }
                    string a = CleanName(s.Substring(4)), b = CleanName(L[i + 1].Substring(4));
                    f.Name = (b != "" && b != "/dev/null" ? b : a);
                    if (a == "/dev/null") f.Meta.Add("新規ファイル");
                    if (b == "/dev/null") f.Meta.Add("削除");
                    i++;
                    inHunk = false;
                    continue;
                }
            }
            return files.Where(x => x.Lines.Count > 0 || x.Meta.Count > 0).ToList();
        }

        static string CleanName(string s)
        {
            s = s.Split('\t')[0].Trim();
            if (s.StartsWith("a/") || s.StartsWith("b/")) s = s.Substring(2);
            return s;
        }

        UIElement DiffView(TaskItem t, string text)
        {
            var sp = new StackPanel();
            var files = ParseDiff(text);
            var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            if (files.Count > 0)
            {
                top.Children.Add(new TextBlock { Text = files.Count + " ファイル", Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
                top.Children.Add(new TextBlock { Text = "+" + files.Sum(f => f.Add), Foreground = OK, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
                top.Children.Add(new TextBlock { Text = "−" + files.Sum(f => f.Del), Foreground = DNG, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
            }
            var cp = Btn("差分をコピー", "Btn", () => { try { Clipboard.SetText(text); Flash("差分をコピーしました。"); } catch { Flash("コピーできませんでした。", true); } });
            cp.Padding = new Thickness(10, 4, 10, 4); cp.FontSize = 13;
            top.Children.Add(cp);
            if (File.Exists(PatchPathOf(t)))
            {
                var op = Btn("メモ帳で開く", "Btn", () => { try { Process.Start("notepad.exe", "\"" + PatchPathOf(t) + "\""); } catch { } });
                op.Padding = new Thickness(10, 4, 10, 4); op.FontSize = 13;
                top.Children.Add(op);
            }
            sp.Children.Add(top);
            if (files.Count == 0)
            {
                var raw = Sel(text, 12);
                raw.FontFamily = MONO;
                sp.Children.Add(raw);
                return sp;
            }
            int budget = 3000;
            foreach (var f in files)
            {
                var lines = new StackPanel();
                foreach (var r in f.Lines)
                {
                    if (budget-- <= 0) break;
                    var g = new Grid();
                    g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
                    g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
                    g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    Brush bg = null, nbg = null;
                    string prefix = "  ";
                    if (r[0] == "a") { bg = Br("#E9F2E1"); nbg = Br("#D3E6C4"); prefix = "+ "; }
                    else if (r[0] == "r") { bg = Br("#F7E4DF"); nbg = Br("#EFCABF"); prefix = "- "; }
                    else if (r[0] == "h") { bg = INSET; prefix = ""; }
                    else if (r[0] == "m") prefix = "";
                    if (bg != null) g.Background = bg;
                    if (r[0] == "h")
                    {
                        var ht = Sel(r[3], 12, MUT);
                        ht.FontFamily = MONO; ht.Margin = new Thickness(0); ht.Padding = new Thickness(10, 3, 10, 3);
                        Grid.SetColumnSpan(ht, 3);
                        g.Children.Add(ht);
                    }
                    else
                    {
                        for (int c = 0; c < 2; c++)
                        {
                            var nb = Sel(r[1 + c], 12, MUT);
                            nb.FontFamily = MONO; nb.Margin = new Thickness(0);
                            nb.TextAlignment = TextAlignment.Right; nb.Padding = new Thickness(0, 0, 8, 0);
                            nb.TextWrapping = TextWrapping.NoWrap;
                            if (nbg != null) nb.Background = nbg;
                            Grid.SetColumn(nb, c);
                            g.Children.Add(nb);
                        }
                        var ct = Sel(prefix + r[3], 12);
                        ct.FontFamily = MONO; ct.Margin = new Thickness(0); ct.Padding = new Thickness(8, 0, 8, 0);
                        if (r[0] == "m") { ct.Foreground = MUT; ct.FontStyle = FontStyles.Italic; }
                        Grid.SetColumn(ct, 2);
                        g.Children.Add(ct);
                    }
                    lines.Children.Add(g);
                }
                var head = new WrapPanel();
                var fn = Sel(f.Name == "" ? "(ファイル名なし)" : f.Name, 12, null, true);
                fn.FontFamily = MONO; fn.Margin = new Thickness(0, 0, 10, 0); fn.TextWrapping = TextWrapping.NoWrap;
                head.Children.Add(fn);
                head.Children.Add(new TextBlock { Text = "+" + f.Add, Foreground = OK, FontSize = 12, Margin = new Thickness(0, 0, 6, 0) });
                head.Children.Add(new TextBlock { Text = "−" + f.Del, Foreground = DNG, FontSize = 12, Margin = new Thickness(0, 0, 6, 0) });
                foreach (var mm in f.Meta) head.Children.Add(Chip(mm));
                bool big = f.Add + f.Del > 400;
                if (big) head.Children.Add(new TextBlock { Text = "大きいので折りたたみ中", FontSize = 12, Foreground = MUT });
                var ex = new Expander { Header = head, Content = lines, IsExpanded = !big, Padding = new Thickness(0, 6, 0, 0) };
                sp.Children.Add(new Border { BorderBrush = BD, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Background = Brushes.White, Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 0, 12), Child = ex });
            }
            if (budget < 0) sp.Children.Add(Sel("差分が長いので途中までです。全体は「メモ帳で開く」で見られます。", 13, MUT));
            return sp;
        }

        // ================= 操作 =================

        void Act(string a)
        {
            var t = store.Find(sel);
            if (t == null || busy) return;
            string id = t.Id;
            if (errText != null) errText.Text = "";

            if (a == "withdraw")
            {
                wdHost.Children.Clear();
                wdHost.Children.Add(Box(Sel("取り下げると、このタスクは完了済みに移り、ファイルの予約は解放されます。" + (IsRun(t) ? "実行中のセッションは停止します。" : "")),
                    TA(id + ":wd", "理由（任意）", 52),
                    Row(Btn("取り下げる", "Neg", () => Act("withdrawOk")), Btn("やめる", "Ghost", () => wdHost.Children.Clear()))));
                DetailScroll.ScrollToTop();
                return;
            }
            if (a == "stop")
            {
                try { orch.StopTask(id); Flash("停止を指示しました。"); }
                catch (Exception ex) { Flash("停止できませんでした: " + ex.Message, true); }
                RenderOrch();
                RefreshRunState();
                return;
            }
            if (a == "restart")
            {
                if (IsRun(t)) { Flash("すでに実行中です。"); return; }
                try
                {
                    orch.RunTask(t, "中断した作業を再開してください。現在の状態を確認して、続きを行ってください。");
                    var after = store.Find(id);
                    Flash(after != null && orch.IsQueued(after)
                        ? "開始待ちにしました（並列数上限のため、枠が空けば自動で再開します）。"
                        : "再開を指示しました。");
                }
                catch (Exception ex) { Flash("開始できませんでした: " + ex.Message, true); }
                RenderList();
                RenderDetail();
                RenderOrch();
                lastRunKey = RunKey();
                return;
            }
            if (a == "release")
            {
                var lease = StrList(t, "lease_files");
                var waiting = StrList(t, "waiting_files");
                // 待機中（予約を持っていない）タスクの解放は受け付けない（空予約で進む経路を塞ぐ）
                if (lease.Count == 0) { Flash("このタスクは予約を保持していないため、解放するものはありません。", true); return; }
                var sb = new StringBuilder();
                sb.AppendLine("このタスクのファイル予約を手動で解放します。");
                if (lease.Count > 0) sb.AppendLine("予約中: " + string.Join(", ", lease.ToArray()));
                if (waiting.Count > 0) sb.AppendLine("待機中: " + string.Join(", ", waiting.ToArray()));
                if (t.S("wait_reason") != "") sb.AppendLine("待機理由: " + t.S("wait_reason"));
                if (IsRun(t)) sb.AppendLine("注意: セッションが実行中です。解放すると他のタスクが同じファイルを触る可能性があります。");
                sb.Append("解放しますか？");
                if (MessageBox.Show(sb.ToString(), "予約の解放", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                var p = new Dictionary<string, object>
                {
                    { "lease_files", new List<object>() },
                    { "lease_at", "" },
                    { "waiting_files", new List<object>() },
                    { "wait_reason", "" }
                };
                Apply(t, p, "予約を手動解放", t.State, null, "予約を解放しました。", true, false);
                return;
            }

            var patch = new Dictionary<string, object>();
            string comment = "", delta = null, doneMsg = null;
            bool scanAfter = false, clearDrafts = true;

            if (a == "answer" || a == "approve" || a == "reject" || a == "resume")
            {
                if (IsRun(t))
                {
                    if (errText != null) errText.Text = "実行中です。停止してから操作してください。";
                    DetailScroll.ScrollToTop();
                    return;
                }
            }
            if (a == "answer")
            {
                var qs = t.A("questions").Select(q => Json.Copy(Q(q))).ToList();
                string now = TaskStore.Now();
                int miss = 0;
                var sb = new StringBuilder();
                sb.AppendLine("質問への回答です。作業を再開してください。");
                for (int i = 0; i < qs.Count; i++)
                {
                    var q = qs[i];
                    if (Json.S(q, "a") != "") continue;
                    string v = Gv(id + ":q" + i);
                    if (v == "") { miss++; continue; }
                    q["a"] = v;
                    q["answered_at"] = now;
                    sb.AppendLine();
                    sb.AppendLine("質問: " + Json.S(q, "q"));
                    sb.AppendLine("回答: " + v);
                }
                if (miss > 0) { errText.Text = "未回答が " + miss + " 件あります。"; DetailScroll.ScrollToTop(); return; }
                string memo = Gv(id + ":memo");
                bool ext = t.S("kind") == "外部参照" && qs.Count == 0;
                if (ext && memo == "") { errText.Text = "依頼の中身を入力してください。"; DetailScroll.ScrollToTop(); return; }
                if (ext)
                {
                    sb.Length = 0;
                    sb.AppendLine("依頼の中身です。調査を始めてください。");
                    sb.AppendLine();
                    sb.AppendLine(memo);
                }
                else if (memo != "")
                {
                    sb.AppendLine();
                    sb.AppendLine("補足: " + memo);
                }
                patch["state"] = "作業中";
                patch["questions"] = qs.Cast<object>().ToList();
                if (memo != "") patch["answer_note"] = memo;
                comment = "回答";
                delta = sb.ToString();
                doneMsg = "回答を送りました。";
            }
            else if (a == "approve")
            {
                string what = t.State == "調査済（承認待ち）" ? "計画" : t.State == "検証済（承認待ち）" ? "実装" : "デバッグ結果";
                patch["state"] = "作業中";
                patch["reject_comment"] = "";
                comment = what + "を承認";
                delta = "承認されました。次の工程へ進んでください。";
                doneMsg = what + "を承認しました。";
            }
            else if (a == "reject")
            {
                string r = Gv(id + ":rej");
                if (r == "") { errText.Text = "差し戻す理由を入力してください。"; DetailScroll.ScrollToTop(); return; }
                patch["state"] = "作業中";
                patch["reject_comment"] = r;
                comment = "差し戻し: " + r;
                delta = "差し戻しです。次の理由に対応して、改めて承認待ちにしてください。\n\n理由: " + r;
                doneMsg = "差し戻しました。";
            }
            else if (a == "resume")
            {
                string memo = Gv(id + ":memo");
                patch["state"] = "作業中";
                if (memo != "") patch["user_note"] = memo;
                comment = memo == "" ? "再開" : memo;
                delta = "ブロックが解消しました。再開してください。" + (memo == "" ? "" : "\n\n対応内容: " + memo);
                doneMsg = "再開を指示しました。";
            }
            else if (a == "withdrawOk")
            {
                string r = Gv(id + ":wd");
                if (IsRun(t)) { try { orch.StopTask(id); } catch { } }
                patch["state"] = "取り下げ";
                patch["lease_files"] = new List<object>();
                patch["lease_at"] = "";
                patch["waiting_files"] = new List<object>();
                patch["wait_reason"] = "";
                patch["pending_delta"] = "";
                patch["pending_at"] = "";
                patch["withdrawn_from"] = t.State;
                patch["user_note"] = r;
                comment = r == "" ? "取り下げ" : r;
                doneMsg = "取り下げました。";
                scanAfter = true;
            }
            else if (a == "urgent")
            {
                patch["priority"] = t.N("priority") > 0 ? 0 : 1;
                comment = "";
                doneMsg = "優先度を変えました。";
                clearDrafts = false;
                Apply(t, patch, comment, null, null, doneMsg, false, clearDrafts);
                return;
            }
            else return;

            Apply(t, patch, comment, t.State, delta, doneMsg, scanAfter, clearDrafts);
        }

        /// <summary>タスクを更新してから、必要ならセッションへ差分を渡す（RunTask）か確認（Scan）する。</summary>
        void Apply(TaskItem t, Dictionary<string, object> patch, string comment, string expect,
                   string delta, string doneMsg, bool scanAfter, bool clearDrafts)
        {
            string id = t.Id;
            busy = true;
            try
            {
                store.Update(t, patch, comment, expect);
            }
            catch (ConflictException ex)
            {
                busy = false;
                store.Reload();
                Flash(ex.Message, true);
                RenderList();
                RenderDetail();
                return;
            }
            catch (Exception ex)
            {
                busy = false;
                if (errText != null) errText.Text = "保存できませんでした（" + ex.Message + "）。もう一度お試しください。";
                else Flash("保存できませんでした（" + ex.Message + "）", true);
                return;
            }
            busy = false;
            if (clearDrafts)
                foreach (var k in drafts.Keys.Where(x => x.StartsWith(id + ":")).ToList()) drafts.Remove(k);
            string runErr = null;
            if (delta != null)
            {
                try { orch.RunTask(t, delta); }
                catch (Exception ex) { runErr = ex.Message; }
            }
            else if (scanAfter) ScanQuiet();
            RenderList();
            RenderDetail();
            RenderOrch();
            lastRunKey = RunKey();
            if (runErr != null) Flash("保存しましたが、開始できませんでした: " + runErr, true);
            else
            {
                var after = store.Find(id);
                if (delta != null && after != null && orch.IsQueued(after))
                    Flash((doneMsg ?? "保存しました。") + "並列数上限のため開始待ちです（枠が空けば自動で再開します）。");
                else Flash(doneMsg ?? "保存しました。");
            }
        }

        // ================= 新しいタスク =================

        void NewBtn_Click(object sender, RoutedEventArgs e)
        {
            if (store.Repos.Count == 0) { Flash("repos.json にリポジトリがありません。", true); return; }
            sel = null;
            creating = true;
            RenderList();
            var bar = new DockPanel { LastChildFill = false };
            var tt = T("新しいタスク", 15, true);
            tt.VerticalAlignment = VerticalAlignment.Center;
            bar.Children.Add(tt);
            var close = Btn("✕", "Ghost", CloseDetail);
            DockPanel.SetDock(close, Dock.Right);
            bar.Children.Add(close);
            DetailBar.Child = bar;

            ShowIntake(null);
        }

        List<SplitItem> splitItems;
        bool splitting;
        int newRepoIndex = 0;
        bool newUrgent = false;

        /// <summary>新規登録: まとめて貼る → Claude が1件ずつに分ける → 確かめて登録</summary>
        void ShowIntake(string error)
        {
            var b = DetailBody;
            b.Children.Clear();
            var err = T(error ?? "", 13, false, DNG);
            b.Children.Add(err);
            b.Children.Add(T("依頼をそのまま貼ってください。複数の依頼が混ざっていても、Claude が1件ずつのタスクに分けます。", 14, false, MUT));
            b.Children.Add(TA("new:raw", "例: お客さんからの修正依頼のメールやチャットをそのまま", 200));
            var opts = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            opts.Children.Add(new TextBlock { Text = "リポジトリ", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            var repo = new ComboBox { ItemsSource = store.Repos.Select(r => r.Name).ToList(), SelectedIndex = Math.Max(0, newRepoIndex), MinWidth = 220, FontSize = 14, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 20, 0) };
            repo.SelectionChanged += (s, e) => newRepoIndex = repo.SelectedIndex;
            opts.Children.Add(repo);
            var urgent = new CheckBox { Content = "急ぎ", FontSize = 14, VerticalAlignment = VerticalAlignment.Center, IsChecked = newUrgent };
            urgent.Checked += (s, e) => newUrgent = true;
            urgent.Unchecked += (s, e) => newUrgent = false;
            opts.Children.Add(urgent);
            b.Children.Add(opts);

            var splitBtn = Btn(splitting ? "分けています…" : "Claude で分ける", "Pri", () =>
            {
                string raw = Gv("new:raw");
                if (raw == "") { err.Text = "依頼を貼ってください。"; return; }
                splitting = true;
                splitItems = null;
                ShowIntake(null);
                Intake.SplitAsync(orch.ClaudeExe, orch.WorkDir, raw, (items, e2) =>
                {
                    splitting = false;
                    if (!creating) return;
                    splitItems = items;
                    ShowIntake(e2 != null ? "分けられませんでした（" + e2 + "）" : null);
                });
            });
            splitBtn.IsEnabled = !splitting;
            var oneBtn = Btn("分けずに1件で登録", "Btn", () =>
            {
                string raw = Gv("new:raw");
                if (raw == "") { err.Text = "依頼を貼ってください。"; return; }
                string first = raw.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x != "") ?? "依頼";
                if (first.Length > 40) first = first.Substring(0, 40);
                splitItems = new List<SplitItem> { new SplitItem { Title = first, Request = raw } };
                ShowIntake(null);
            });
            oneBtn.IsEnabled = !splitting;
            b.Children.Add(Row(splitBtn, oneBtn));
            if (splitting) b.Children.Add(T("30秒ほどかかります。", 13, false, MUT));

            if (splitItems != null && splitItems.Count > 0)
            {
                b.Children.Add(H3(splitItems.Count + " 件に分けました。確かめて登録してください"));
                foreach (var it in splitItems)
                {
                    var item = it;
                    var sp = new StackPanel();
                    var head = new DockPanel();
                    var inc = new CheckBox { IsChecked = item.Include, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), ToolTip = "外すと登録しません" };
                    inc.Checked += (s, e) => item.Include = true;
                    inc.Unchecked += (s, e) => item.Include = false;
                    DockPanel.SetDock(inc, Dock.Left);
                    head.Children.Add(inc);
                    var kind = new ComboBox { ItemsSource = new[] { "改修", "データ調査", "外部参照" }, SelectedItem = item.Kind, Width = 120, FontSize = 13, Margin = new Thickness(8, 0, 0, 0) };
                    kind.SelectionChanged += (s, e) => { item.Kind = (string)kind.SelectedItem; item.External = item.Kind == "外部参照"; };
                    DockPanel.SetDock(kind, Dock.Right);
                    head.Children.Add(kind);
                    var title = new TextBox { Style = (Style)FindResource("Ta"), Text = item.Title, FontWeight = FontWeights.SemiBold, Padding = new Thickness(8, 4, 8, 4) };
                    title.TextChanged += (s, e) => item.Title = title.Text;
                    head.Children.Add(title);
                    sp.Children.Add(head);
                    var req = new TextBox { Style = (Style)FindResource("Ta"), Text = item.Request, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Margin = new Thickness(26, 6, 0, 0), Padding = new Thickness(8, 4, 8, 4), FontSize = 13 };
                    req.TextChanged += (s, e) => item.Request = req.Text;
                    sp.Children.Add(req);
                    if (item.External) { var nt = T("中身が別の場所にあるので「回答待ち」で登録します。" + item.Note, 12, false, SEV); nt.Margin = new Thickness(26, 4, 0, 0); sp.Children.Add(nt); }
                    b.Children.Add(new Border { Background = Brushes.White, BorderBrush = BD, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 10), Child = sp });
                }
                b.Children.Add(Row(Btn("登録して開始", "Pri", () =>
                {
                    var list = splitItems.Where(x => x.Include && x.Title.Trim() != "").ToList();
                    if (list.Count == 0) { err.Text = "登録するタスクがありません。"; DetailScroll.ScrollToTop(); return; }
                    try
                    {
                        var r = store.Repos[Math.Max(0, newRepoIndex)];
                        string raw = Gv("new:raw");
                        string group = list.Count > 1 ? store.NewGroupId() : null;
                        TaskItem last = null;
                        foreach (var x in list)
                            last = store.Create(r, x.Title.Trim(), x.Request.Trim(), x.Kind, newUrgent, raw, group, x.Note);
                        drafts.Remove("new:raw");
                        splitItems = null;
                        Flash(list.Count + " 件を登録しました。");
                        if (list.Count == 1) Select(last.Id); else CloseDetail();
                        ScanQuiet();
                        RenderList();
                        RenderOrch();
                        lastRunKey = RunKey();
                    }
                    catch (Exception ex) { err.Text = "登録できませんでした（" + ex.Message + "）"; DetailScroll.ScrollToTop(); }
                })));
            }
            DetailLayer.Visibility = Visibility.Visible;
        }

        // ================= 更新 =================
        // ビルド先（bin\Debug）とは別の場所（Documents\task-orchestrator\app）から動かし、
        // 新しいビルドがあれば「再起動して更新」を出す（動いている exe は上書きできないため）。
        readonly DispatcherTimer updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        bool updateShown;

        static string BuildExe
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), @"Visual Studio 2010\Projects\TaskBoard\TaskBoard\bin\Debug\TaskBoard.exe"); }
        }

        void CheckUpdate()
        {
            if (updateShown) return;
            try
            {
                string me = System.Reflection.Assembly.GetExecutingAssembly().Location;
                if (string.Equals(Path.GetFullPath(me), Path.GetFullPath(BuildExe), StringComparison.OrdinalIgnoreCase)) return;
                if (!File.Exists(BuildExe) || File.GetLastWriteTimeUtc(BuildExe) <= File.GetLastWriteTimeUtc(me)) return;
                updateShown = true;
                Flash("新しい版があります。", false, "再起動して更新", () =>
                {
                    // 実行中・起動処理中・終了処理中は再起動しない
                    // （孤児・二重再開と、単一インスタンス化との競合を避ける）。
                    // 何も動いていない判定と新規起動の門を閉めるのを同時に行い、
                    // 確認後に始まった分と旧・新が重ならないようにする。
                    // 次の定期確認で改めて知らせる。
                    if (!orch.TryBeginShutdownIfIdle())
                    {
                        updateShown = false;
                        Flash("Claude が作業中のため、再起動できません。作業が終わってから更新してください。", true);
                        return;
                    }
                    stopOnClose = true;
                    try
                    {
                        string cmd = "/c timeout /t 2 /nobreak >nul & copy /y \"" + BuildExe + "\" \"" + me + "\" >nul & start \"\" \"" + me + "\"";
                        Process.Start(new ProcessStartInfo("cmd.exe", cmd) { CreateNoWindow = true, UseShellExecute = false });
                    }
                    catch (Exception ex)
                    {
                        orch.CancelShutdown();
                        stopOnClose = false;
                        updateShown = false;
                        Flash("再起動できませんでした: " + ex.Message, true);
                        ScanQuiet(); // 再起動しないので、開始待ちがあれば通常どおり再開する
                        return;
                    }
                    Application.Current.Shutdown();
                });
                flashTimer.Stop();
            }
            catch { }
        }
    }
}
