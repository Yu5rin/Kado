using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using Kado.App.Editing;
using Kado.App.Google;
using Kado.App.Update;
using Kado.App.Views;
using Kado.App.Notifications;
using Kado.App.Settings;
using Kado.App.Themes;
using Kado.Presentation.Infrastructure;
using Kado.Presentation.Settings;
using Kado.Data;
using Kado.Data.Backup;
using Kado.Presentation;
using Kado.Presentation.Net;
using Kado.Presentation.Sync;
using Kado.Presentation.Update;
using Kado.Presentation.ViewModels;

namespace Kado.App;

/// <summary>
/// アプリケーションの入口。
/// <para>
/// データベースを開き、スキーマを最新へ進めてからウィンドウを出す。
/// </para>
/// </summary>
public partial class App : Application
{
    private SqliteConnection? _connection;

    /// <summary>
    /// Google 同期専用の接続。
    /// <para>
    /// <see cref="GoogleSyncService"/> は <see cref="GoogleConnection"/> が <c>Task.Run</c> の中で動かし、
    /// <c>ConfigureAwait(false)</c> で書かれているので、同期の最初から最後まで、スレッドプール上のスレッドで
    /// リポジトリを叩く。<see cref="_connection"/>
    /// を UI スレッドと同時に使うと、どちらかが張っているトランザクションともう片方の
    /// トランザクション無しのコマンドがかち合い、<see cref="InvalidOperationException"/> で
    /// 落ちることがある。SQLite は WAL なので接続を分ければ読み書きを並行できる
    /// （書き込みどうしがかち合ったときは <c>busy_timeout</c> で待たせる。
    /// <see cref="CalendarDatabase.Connect"/> 側で設定済み）。
    /// </para>
    /// </summary>
    private SqliteConnection? _syncConnection;

    private GoogleConnection? _google;
    private SingleInstance? _instance;

    /// <summary>更新の引き継ぎで起動されたときの、いままでの版と合図の名前。合図を出したら null。</summary>
    private (string From, string Signal)? _handoff;

    /// <summary>
    /// 引き継ぎで起動して、まだ合図を出していない。このあいだに失敗したら窓を出さずにすぐ終わる。
    /// 窓を出して止まると、旧版が「動いている」とみなして戻せなくなる。
    /// </summary>
    private static volatile bool s_handoffPending;
    private BackgroundSync? _background;
    private UpdateService? _updater;

    /// <summary>常駐しているあいだの、新しい版の確認の段取り（起動から24時間ごと）。</summary>
    private readonly UpdateCheckSchedule _updateSchedule = new();

    /// <summary>確認の時期が来ているかを、30分ごとに見る。確認そのものは <see cref="_updateSchedule"/> が決める。</summary>
    private DispatcherTimer? _updatePoll;

    /// <summary>直近の確認で見つかった、まだ入れていない版。</summary>
    private UpdateCheck? _availableUpdate;

    /// <summary>手で押した確認の最中か（二重に走らせない）。</summary>
    private bool _checkingUpdate;

    /// <summary>新しい版へ引き継いでいる最中か。このあいだは、2本目の起動で本体を前に出さない。</summary>
    private bool _handingOff;

    private AppSettings? _settings;
    private Shell.ShellController? _shellController;
    private Shell.TrayIcon? _tray;
    private Shell.GlobalHotKeys? _hotKeys;
    private DockPlacementStore? _dockStore;

    /// <summary>閉じるボタンで終わるのではなくトレイに入る（要件書 7.4）。</summary>
    private bool _reallyExiting;

    /// <summary>
    /// 立ち上げ直す・終わるために、接続を閉じ始めたか。
    /// <para>閉じたあと終わるまでのわずかな間に画面のタイマーが読み込みを試みて失敗しても、予期しないエラーとして見せない。</para>
    /// </summary>
    private volatile bool _leaving;

    /// <summary>終了の問い合わせ（<c>WM_QUERYENDSESSION</c>）を受けて、WPF が自分を終わらせにかかったか。</summary>
    private volatile bool _sessionEndQueried;

    private Shell.SessionEndWatcher? _sessionWatcher;

    /// <summary>直近に「保存できませんでした」を出した時刻。同じ失敗の連続で窓を出し続けないための印。</summary>
    private DateTimeOffset? _lastRecoverableNoticeAt;

    /// <summary>異常終了の記録先。データベースと同じ場所に置く。</summary>
    private static string CrashLogPath => System.IO.Path.Combine(
        DataLocation.Directory, "crash.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        // 起動にかかった時間の記録（項目B-5）。1回の起動で shell.log に1行（startup-timing）と、
        // 100ms を超えた処理ごとに1行（startup-slow）を残す。起点は Process.StartTime
        // （OS が数える、Main より前）なので、ここではもう何 ms か経っている。
        // 書き先を先に決めておかないと、これより前の処理を測れない
        StartupTrace.Sink = Shell.ShellDiagnosticsLog.Write;
        StartupTrace.Mark("OnStartup");

        base.OnStartup(e);

        // 入れ替え直後・立ち上げ直しの直後は、前のプロセスがまだ終わりきっていない。待たずに判定すると
        // 「すでに起動しています」で即座に終わり、更新したのに（復元したのに）起動しないように見える
        var waitsForPrevious = StartupArguments.WaitsForPreviousProcess(e.Args);

        // 更新の引き継ぎで起動された。旧版は「起動できた」の合図を受けるまで終わらず、錠も持ったまま
        _handoff = StartupArguments.Handoff(e.Args);
        s_handoffPending = _handoff is not null;
        if (s_handoffPending)
        {
            // 旧版が合図を待つのをやめたあとは戻す役がいないので、失敗を窓で知らせる
            _ = Task.Delay(UpdateService.SignalWait + TimeSpan.FromSeconds(10))
                .ContinueWith(_ => s_handoffPending = false, TaskScheduler.Default);
        }

        // 2本動くと同期が壊れる。同じデータベースを開き、同じカレンダーへ書き戻すため
        if (_handoff is null)
        {
            _instance = SingleInstance.TryAcquire(waitsForPrevious ? StartupArguments.PreviousProcessWait : TimeSpan.Zero);
            if (_instance is null)
            {
                // すでに動いているほうを前に出して、こちらは静かに終わる
                SingleInstance.AskRunningInstanceToShow();
                Shutdown();
                return;
            }
        }

        // 保存先を決める。初回だけ、従来の場所（%LOCALAPPDATA%\Kado）からの引っ越しも行う。
        // データベース・設定・トークン・ログを開く前に済ませる。単一起動を確保したあとにするのは、
        // 2本が同時に引っ越して、同じ写し先を取り合わないようにするため。
        // この時点ではまだ shell.log を開けなかったので、溜めておいた行をここで書く
        var location = DataLocation.EnsureResolved();
        foreach (var note in location.Notes) Shell.ShellDiagnosticsLog.Write(note);
        Shell.ShellDiagnosticsLog.Write($"保存先: {location.Directory}");

        // data にデータがあるのに書き込めない。従来の場所へ黙って切り替えず、知らせて止める
        if (location.IsBlocked)
        {
            var answer = Shell.FrontMessageBox.Show(
                location.Warning ?? "data フォルダに書き込めません。",
                Shell.FrontButtons.RetryCancel, Shell.FrontIcon.Error);

            if (answer == Shell.FrontResult.Retry)
            {
                // 保存先の決定は1回きりなので、立ち上げ直して決め直す
                RestartProcess();
            }
            else
            {
                _instance?.Dispose();
                Shutdown(1);
            }

            return;
        }

        // 2本目の起動の合図は、できるだけ早く受け付ける。データベースを開く・案内を出す・窓を作る
        // あいだに2本目を起動されても、前に出てこないままにしない（窓がまだ無ければ何もしない）
        _instance?.ListenForActivation(() => Dispatcher.InvokeAsync(BringToFront));

        // 拾わないと OS の「動作を停止しました」だけが出て、理由が何も残らない。
        //
        // あわせて AppBar を外す。外さずに落ちると、ワークエリアが削られたまま残り、
        // 最大化したウィンドウが画面いっぱいにならなくなる。アプリを消しても
        // 直らないので、ここで必ず戻す（要件書 2.3）
        DispatcherUnhandledException += (_, args) =>
        {
            // 復元の後片付けで接続を閉じたあと、終わるまでのわずかな間に来たもの。
            // これを「予期しないエラー」として見せると、復元できたのに失敗したように見える
            if (_leaving)
            {
                args.Handled = true;
                return;
            }

            // 画面のスレッドで漏れた、利用者の側で直せる失敗（ディスクがいっぱい・
            // ほかのアプリが使っている）。アプリごと終わらせず、案内して続ける
            // 更新を引き継いだ旧版は窓を隠して待っているだけ。ここで終わると、戻す役がいなくなる
            if (_handingOff && !_leaving)
            {
                args.Handled = true;
                Shell.ShellDiagnosticsLog.Write($"更新の引き継ぎ中の失敗（続行）: {args.Exception.GetType().Name}: {args.Exception.Message}");
                return;
            }

            if (!s_handoffPending && UnhandledFailurePolicy.IsRecoverable(args.Exception))
            {
                args.Handled = true;
                Shell.ShellDiagnosticsLog.Write($"書き込みの失敗を案内して続行: {args.Exception.GetType().Name}: {args.Exception.Message}");

                // 画面のタイマーが同じ失敗を毎回漏らすことがある。続けて窓を出さない
                var now = DateTimeOffset.Now;
                if (UnhandledFailurePolicy.ShouldNotify(_lastRecoverableNoticeAt, now))
                {
                    _lastRecoverableNoticeAt = now;
                    Shell.FrontMessageBox.Show(
                        UnhandledFailurePolicy.Describe(args.Exception), Shell.FrontButtons.Ok, Shell.FrontIcon.Warning);
                }

                return;
            }

            ReleaseShell();
            ReportFatal(args.Exception);
            args.Handled = true;
            Shutdown(1);
        };

        // Dispatcher を通らないところ（バックグラウンドのスレッドなど）で落ちても外す。
        // ここは画面以外のスレッドで来る。ReleaseShell は画面のスレッドのものを触るので、
        // 画面のスレッドへ渡し、終わるのを（時間を区切って）待つ
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            ReleaseShellFromAnyThread();

            if (args.ExceptionObject is Exception fatal) ReportFatal(fatal);
        };

        // 終了の合図（サインアウトやシャットダウン）。
        // 保存と後片付けの準備だけをする。AppBar を外すのは、実際に終わるとき（OnExit）にする
        SessionEnding += (_, args) => HandleSessionEnding(args);

        // あとから開く窓（編集画面・設定・ショートカットなど）にも当てる。
        // タイトルバーは OS が描くので、窓ごとに頼まないと白いまま残る
        EventManager.RegisterClassHandler(
            typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window window) TitleBarTheme.Apply(window);
            }));

        // 配色を当てるのはウィンドウを作る前。あとから当てると一瞬ちらつく。
        // 設定を読むにはデータベースが要るので、ここでは Windows に合わせておく
        ThemeManager.Apply(ThemeChoice.Auto);

        // データベースを開く前に、DB を介さない印だけで前回の異常終了を確かめて戻す。
        // 壊れて開けなくなっていた場合、DB 版の印（下の RecoverIfNeeded(_dockStore)）は
        // 読めないので、ここが最後の砦になる（要件書 2.3）
        StartupTrace.Measure("WorkAreaGuard.RecoverIfNeeded", Shell.WorkAreaGuard.RecoverIfNeeded);

        // 見張りは、窓や接続より先に始める。ここから先で落ちても、取り消された終了の合図は受けられる
        _sessionWatcher = new Shell.SessionEndWatcher(OnSessionResolved);
        _sessionWatcher.Start();

        _connection = StartupTrace.Measure("DB接続・移行", OpenDatabaseOrAskUser);
        if (_connection is null) return;

        StartupTrace.Mark("DB接続後");

        // 起動時の自動バックアップ（世代保存）。取り込み系は Undo に積まないので、
        // 戻したいときの拠り所がこれしか無い。裏の別接続で取るので起動は待たせず、
        // 失敗しても起動そのものは止めない（AutoBackupService.TryRunStartup が例外を外へ出さない）
        _ = AutoBackupService.RunInBackgroundAsync();

        var workspace = StartupTrace.Measure("CalendarWorkspace(画面用)", () => new CalendarWorkspace(_connection));
        workspace.Log = Shell.ShellDiagnosticsLog.Write;
        var today = DateOnly.FromDateTime(DateTime.Today);

        // 設定を読み、選ばれている配色に切り替える。自動のままなら当て直しても変わらない
        // （起動時の1回目は ThemeChoice.Auto。ここで同じ Auto のままなら、
        // Theme.xaml を作り直す2回目は要らない）
        var settings = _settings = StartupTrace.Measure("AppSettings", () => new AppSettings(workspace.Settings));
        if (settings.Theme != ThemeManager.Current)
        {
            StartupTrace.Measure("ThemeManager.Apply", () => ThemeManager.Apply(settings.Theme));
        }

        // 設定が変わるたびに来るが、配色（Theme）が実際に変わったときだけ当て直す。
        // ThemeManager.Apply は Theme.xaml ごと作り直すので、無関係な設定
        // （通知音など）まで来るたびに払うには重い
        var appliedTheme = settings.Theme;
        settings.Changed += (_, _) =>
        {
            if (settings.Theme == appliedTheme) return;

            appliedTheme = settings.Theme;
            ThemeManager.Apply(appliedTheme);
        };

        // 配色が「自動」のときは、Windows の明暗の切り替えにも追随する
        WatchSystemTheme();

        // 更新の確認・ダウンロード・入れ替えの各段階は shell.log に残す
        _updater = StartupTrace.Measure("UpdateService構築", () => new UpdateService(Shell.ShellDiagnosticsLog.Write));

        try
        {
            // 編集画面はウィンドウを親にして出す。その参照は作ったあとでないと渡せない
            MainWindow? window = null;
            var editors = new DialogEditorPresenter(() => window);
            var files = new ShellFileDialogs(() => window);

            // データベースと同じ場所に置く。デスクトップアプリ型のシークレットは
            // 秘密として扱えないので暗号化しない。守るべきはトークンのほう
            var googleClient = new Kado.Google.OAuth.GoogleClientSecretsStore(
                Path.Combine(
                    DataLocation.Directory, "google-client.json"));

            // トークンは DPAPI で守る。守るべきはこちら。クライアント設定のほうは
            // デスクトップアプリ型である以上どのみち手元に置かれ、秘密として扱えない
            //
            // DPAPI は会社の PC（ドメイン参加）だと最初の呼び出しが遅いことがある。以下のデータベースを開く・組み立てる処理と重ねられるよう、
            // 先に別スレッドで読み始める（DpapiTokenStore は読み込みを1本にして、復号できた
            // 控えを覚える。あとで画面のスレッドが呼んでも二重には復号しない）
            var tokenStore = new DpapiTokenStore(
                Path.Combine(DataLocation.Directory, "google-tokens.dat"),
                Shell.ShellDiagnosticsLog.Write);
            _ = Task.Run(() => tokenStore.Load());

            // Google 同期には UI と別の接続・別の CalendarWorkspace を渡す（_syncConnection
            // のコメント参照）。同じファイルを見ているので、書き込んだ内容は同期が
            // 終わった時点で UI 側の接続からも読める。EnsureSources・実働日の組み直しは
            // Sync.Synced を受けた側（MainViewModel）が UI 側の workspace で読み直している
            _syncConnection = StartupTrace.Measure(
                "DB接続・移行(同期用)", () => CalendarDatabase.OpenDefault().ConnectAndMigrate());
            // 同期は実働日・マイルストーンを見ない（GoogleSyncService が触るのは
            // Sources／Events／Tasks／Tombstones／Settings と WorkingDayCalendars だけ）。
            // 全予定を読む LoadWorkingDays を起動のたびに2回払わなくてよいよう、
            // こちらは軽い構築にする（CalendarWorkspace のコンストラクタのコメント参照）
            var syncWorkspace = StartupTrace.Measure(
                "CalendarWorkspace(同期用)", () => new CalendarWorkspace(_syncConnection, loadWorkingDays: false));

            // ここで一度読んでおく。GoogleConnection が読むタイミングでは
            // 「復号に失敗したか」を伝える先が無いため、先に確かめておく
            // （DpapiTokenStore.DecryptionFailed を見るのは、ここと下の起動時通知の2か所だけ）
            //
            // DPAPI は、会社の PC（ドメイン参加）だと最初の呼び出しが遅いことがある。
            // 復号できた控えは DpapiTokenStore が覚えているので、2回目以降は呼ばない
            StartupTrace.Measure("DPAPI(トークン読み込み)", () => tokenStore.Load());

            // Google の通信の失敗は、1行ずつ shell.log に残す（更新の確認と同じ流儀）。
            // 経路（プロキシ）の記録を二重にしないよう、同期・接続・添付で同じ記録係を使う
            var googleLog = new NetworkLog(Shell.ShellDiagnosticsLog.Write);

            _google = new GoogleConnection(
                syncWorkspace,
                googleClient,
                tokenStore,
                OpenInBrowser,
                log: googleLog);

            // 前回、ワークエリアを削ったまま落ちていたら元に戻す（要件書 2.3）。
            // ウィンドウを作る前に済ませる。削られたままの画面を基準に位置を決めない
            _dockStore = new DockPlacementStore(workspace.Settings);
            Shell.WorkAreaGuard.RecoverIfNeeded(_dockStore);

            var dock = _dockStore.Load();
            StartupTrace.Mark("シェル設定の読み込み後");

            // 組み立ての順序は、もとの初期化子（MainWindow → Placements → Settings →
            // DataContext）と同じ。区間ごとに測るため、3つに分けてある
            var mainWindow = StartupTrace.Measure("MainWindow構築", () => new MainWindow
            {
                // 閉じたときの置き場所と大きさを覚え、次はそこで出す
                Placements = new WindowPlacementStore(workspace.Settings),

                // いちばん細くできる幅は設定から。窓の下限をそのまま決める
                Settings = settings,
            });
            window = mainWindow;
            StartupTrace.Mark("MainWindow構築後");

            var mainViewModel = StartupTrace.Measure("MainViewModel構築", () => new MainViewModel(
                workspace, today, editors: editors, files: files,
                googleClient: googleClient, google: _google,
                settings: settings, startup: new StartupRegistration(),
                notifier: new ToastNotifier(), shell: dock,
                // 添付は UI 側から Google ドライブへ直接アップロードする。
                // フォルダ ID の控えは UI 側の workspace.Settings に持つ（同じ
                // ファイルを同期用の接続とも共有している）
                attachmentUploader: new Kado.Presentation.Sync.GoogleDriveAttachmentUploader(
                    _google, workspace.Settings, googleLog),
                // 実働日の配信の取得。失敗は shell.log に残し、通信は認証付きプロキシ（407）にも対応する
                feed: new WorkdayFeedClient(log: new NetworkLog(Shell.ShellDiagnosticsLog.Write)),
                // 右クリックメニューと編集画面の「リンクを開く」「添付を開く」。何を開いてよいかの
                // 判断は Kado.Presentation.Links が済ませ、ここは言われたものを起動するだけ
                linkOpener: new Kado.Presentation.Links.ShellLinkOpener(),
                // 右クリックメニューの「題名と日時をコピー」「題名をコピー」
                clipboard: new Kado.App.Editing.WpfClipboard()));
            StartupTrace.Mark("MainViewModel構築後");

            // ここでバインディングが評価される。年・一覧のビューは表示するまで
            // 作らない（MainViewModel.YearForView／AgendaForView）
            StartupTrace.Measure("DataContext設定(バインディング評価)", () => mainWindow.DataContext = mainViewModel);

            // 「MainWindow を作り終えた時点」
            StartupTrace.Mark("画面作成");

            MainWindow = window;

            // 閉じるボタンではトレイに入るだけにする。終了はトレイのメニューから
            window.Closing += OnMainWindowClosing;

            // 起動にかかった時間の区間ごとの印。Show の中で何が起きているかを切り分ける
            // （窓のハンドルができた時点・最初のレイアウトが済んだ時点・Loaded）。
            // 1回の起動で複数回来ないよう、記録したらすぐ外す
            void OnSourceInitializedOnce(object? sender, EventArgs args)
            {
                window.SourceInitialized -= OnSourceInitializedOnce;
                StartupTrace.Mark("SourceInitialized");
            }

            void OnFirstLayoutUpdated(object? sender, EventArgs args)
            {
                window.LayoutUpdated -= OnFirstLayoutUpdated;
                StartupTrace.Mark("最初のLayoutUpdated");
            }

            void OnLoadedOnce(object? sender, RoutedEventArgs args)
            {
                window.Loaded -= OnLoadedOnce;
                StartupTrace.Mark("Loaded");
            }

            window.SourceInitialized += OnSourceInitializedOnce;
            window.LayoutUpdated += OnFirstLayoutUpdated;
            window.Loaded += OnLoadedOnce;

            // 起動にかかった時間の最後の1点。最初の描画が終わったところで
            // 印を1行にまとめて書く（項目B-5）。1回の起動で複数回来ないよう、
            // 書いたらすぐ外す。これ以後、起動の記録は止まる
            void LogStartupTiming(object? sender, EventArgs args)
            {
                window.ContentRendered -= LogStartupTiming;

                StartupTrace.Finish("ContentRendered");
            }

            window.ContentRendered += LogStartupTiming;

            // スライド・ピン留めで始まるときは、最初からタスクバーに出さない。
            // 出してからでは、Restore までの一瞬だけボタンが見えてしまう。
            // 窓のハンドルができる前（Show より前）なら、作り直しも起きない
            window.ShowInTaskbar = Shell.ShellGeometry.ShowsInTaskbar(dock.Mode);

            StartupTrace.Mark("Show開始");
            window.Show();
            StartupTrace.Mark("Show終了");

            StartupTrace.Measure("SetUpShell", () => SetUpShell(window));

            // 常駐中の自動更新で再起動したときは、トレイに入っていた窓を前へ出さない
            // （最初の描画が済んでから隠す。トレイのアイコンが出ていないときは隠さない）
            if (StartupArguments.KeepsHidden(e.Args) && window.DataContext is MainViewModel { Shell.IsAtEdge: false })
            {
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    if (_tray?.IsShown == true) window.Hide();
                });
            }

            // 更新したあとの最初の起動なら、一度だけ知らせる（トレイのアイコンができたあとに回す）
            var args = e.Args;
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => AnnounceUpdateResult(args));

            // exe と data をまとめて別の場所へ移したとき、自動起動の登録は元の場所を指したまま。
            // 自動起動が有効なときだけ、いまの場所に書き直す（無効なら何もしない）
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                if (new StartupRegistration().RepairIfMoved() is { } line) Shell.ShellDiagnosticsLog.Write(line);
            });

            // 保存されていたトークンが、退避して読み直してもなお復号できなかったときだけ、理由を一度伝える
            // （DpapiTokenStore.Load。1度目の失敗は一時的かもしれないので伝えない）。
            // 黙って「Google 未接続」に戻ると、Windows パスワードの強制リセットや
            // プロファイル移行のあとに理由が分からなくなる。
            //
            // 案内は最初の画面が出て、トレイや2本目の起動の受け付けが整ったあとに回す。
            // 先に出すと、その間に2本目を起動しても前に出てこない
            if (tokenStore.DecryptionFailed)
            {
                Dispatcher.InvokeAsync(
                    () => Shell.FrontMessageBox.Show(
                        "保存されていた Google の接続情報を、何度か試しても読めませんでした。"
                        + "別の PC から移した場合などは、Google にもう一度接続してください"
                        + "（予定とタスクはそのまま残っています）。\n\n"
                        + "接続情報はその PC のその Windows ユーザーだけが読める形で守っているので、"
                        + "別の PC・別のユーザーへ移したり、Windows のパスワードを変えたりすると読めなくなります。",
                        Shell.FrontButtons.Ok, Shell.FrontIcon.Warning),
                    DispatcherPriority.ApplicationIdle);
            }

            // 残してある古い写し（%LOCALAPPDATA%\Kado）で立ち上げているときは、その旨を一度だけ伝える。
            // 黙っていると、新しいほうに入れたはずの予定が無い理由が分からない。
            // 案内は最初の画面が出たあとに回す（上のトークンの案内と同じ理由）
            if (DataLocation.Warning is { Length: > 0 } dataWarning)
            {
                Dispatcher.InvokeAsync(
                    () => Shell.FrontMessageBox.Show(dataWarning, Shell.FrontButtons.Ok, Shell.FrontIcon.Warning),
                    DispatcherPriority.ApplicationIdle);
            }

            // 前回の入れ替えで残ったものを片付ける。ファイルの削除（同期I/O）なので、
            // 最初の画面が出てからでよい。ApplicationIdle まで待たせば、初回描画の
            // あとに回る。CleanupOldFiles は他の起動処理を待たない独立した後片付けで、
            // 何かの前提になっていない（_updater フィールド自体はここで先に作っておく）
            // （_updater は窓を作る前に作ってある）
            // 引き継ぎで起動したときは、合図を出すまで旧版の退避（.old）を消さない（戻せなくなる）
            if (_handoff is null)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _updater.CleanupLeftovers());
            }

            // 裏でも静かに同期する。押し忘れても、開いている間は追いついていく
            if (window.DataContext is MainViewModel main)
            {
                main.CheckForUpdate = CheckForUpdateManuallyAsync;
                main.LoadUpdatePolicy = UpdateService.LoadPolicy;
                main.OpenLogFolder = () => OpenPage(DataLocation.Directory);

                // バックアップの書き出し・復元の口を結ぶ。ここを結ばないと、⚙メニューの
                // 「バックアップ」は常に「この画面からは書き出せません」を返し、
                // 「復元」は CanExecute が false のまま押せない
                main.SaveBackup = backupPath => DatabaseBackup.SaveTo(_connection!, backupPath);
                main.RestoreBackup = RestoreAndRestart;

                // 取り込みの直前にも世代バックアップを取る。取り込みは Undo に
                // 積まないので、これが唯一の戻り道になる
                main.AutoBackupBeforeImport = () =>
                {
                    if (_connection is { } current) AutoBackupService.TryRunSafety(current);
                };

                // RelayCommand は CommandManager に乗っていない。RestoreBackup を
                // あとから入れても、これを呼ばないと「復元」ボタンが無効のまま戻らない
                main.RestoreCommand.RaiseCanExecuteChanged();

                _background = new BackgroundSync(
                    token => Dispatcher.InvokeAsync(
                        () => main.Sync.SyncQuietlyAsync(token)).Task.Unwrap());

                // 古い写しで立ち上げているときは、自動の同期を始めない。古い内容のまま Google と
                // 同期すると、新しいほうで済ませた変更の上に、古い内容の送信や取り込みが重なる。
                // 手で押す同期は止めない
                // 更新の引き継ぎでは、錠を取るまで始めない（CompleteHandoff）
                if (!DataLocation.PausesBackgroundSync && _handoff is null) _background.Start();

                // 手で押した同期や、繋いだ直後の同期がうまくいったら、失敗で延びた間隔を戻す
                main.Sync.Succeeded += (_, _) => _background?.ReportSuccess();
            }

            StartupTrace.Mark("同期の準備後");

            // 起動したときに一度だけ、静かに確かめる（見つかっても小窓は出さず、上の帯に知らせるだけ）。
            // 更新した直後の起動では確かめない。手で押す確認は、この設定に関わらず動く
            var justUpdated = _handoff is not null
                              || e.Args.Contains(StartupArguments.AfterUpdate)
                              || e.Args.Contains(StartupArguments.UpdateFailed);
            if (justUpdated || ChecksUpdateAutomatically())
            {
                if (!justUpdated) _ = CheckForUpdateQuietlyAsync();
                _updateSchedule.MarkChecked(DateTime.Now);
            }

            // 常駐しているあいだも、1日1回、静かに確かめる（設定で切っていれば何もしない）
            StartUpdatePolling();

            if (_handoff is not null)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, CompleteHandoff);
            }

            StartupTrace.Measure("WatchForResume", () => WatchForResume(window));
            StartupTrace.Mark("OnStartup終了");
        }
        catch (Exception ex)
        {
            // 画面を組み立てる前に落ちると Dispatcher のハンドラまで届かない
            ReportFatal(ex);
            Shutdown(1);
        }
    }

    /// <summary>これを超えたら世代を1つずらす。無制限に育てない。</summary>
    private const long CrashLogMaxBytes = 1_000_000;

    /// <summary>異常終了を記録して見せる。ログに残さないと再現待ちになる。</summary>
    private static void ReportFatal(Exception ex)
    {
        // shell.log は別のスレッドがまとめて書くので、落ちる直前の行が行列に残っている。
        // 切り分けにいちばん要る行なので、先に書き切る
        Shell.ShellDiagnosticsLog.Flush();

        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(CrashLogPath)!);
            RotateCrashLogIfTooBig();
            File.AppendAllText(CrashLogPath, $"{DateTimeOffset.Now:O}\n{ex}\n\n");
        }
        catch (Exception logFailure) when (logFailure is IOException or UnauthorizedAccessException)
        {
            // 記録できなくても、この下の表示だけは出す
        }

        if (s_handoffPending) return;

        // 親の窓が無い（起動の途中・別のスレッド）ことも多い。裏に隠れて気づかれないまま
        // 終わらないよう、前に出す
        Shell.FrontMessageBox.Show(
            $"予期しないエラーで終了します。\n\n{ex.GetType().Name}: {ex.Message}\n\n記録先: {CrashLogPath}",
            Shell.FrontButtons.Ok, Shell.FrontIcon.Error);
    }

    /// <summary>
    /// crash.log が無制限に育たないようにする。
    /// <para>
    /// 上限を超えていたら <c>crash.log.1</c> へ退避して、新しく書き始める。世代は
    /// 1つだけ持てば十分――何世代も残しても、古いものまで読みに戻ることは無い。
    /// </para>
    /// </summary>
    private static void RotateCrashLogIfTooBig()
    {
        if (!File.Exists(CrashLogPath)) return;
        if (new FileInfo(CrashLogPath).Length < CrashLogMaxBytes) return;

        var previous = CrashLogPath + ".1";
        if (File.Exists(previous)) File.Delete(previous);
        File.Move(CrashLogPath, previous);
    }

    // ------------------------------------------------------------------
    // 更新（確認して知らせる。入れ替えは、利用者が「今すぐ更新」を選んだときだけ）
    // ------------------------------------------------------------------

    /// <summary>確認の時期が来ているかを見る間隔。確認そのものは <see cref="UpdateCheckSchedule"/> が決める。</summary>
    private static readonly TimeSpan UpdatePollInterval = TimeSpan.FromMinutes(30);

    /// <summary>自動で確かめてよいか。管理者の設定が、利用者の設定より優先。</summary>
    private bool ChecksUpdateAutomatically()
    {
        var policy = UpdateService.LoadPolicy();
        if (policy?.Disabled == true) return false;

        return policy?.CheckOnStartup ?? _settings is { CheckForUpdateOnStartup: true };
    }

    private void StartUpdatePolling()
    {
        _updatePoll = new DispatcherTimer(DispatcherPriority.Background) { Interval = UpdatePollInterval };
        _updatePoll.Tick += (_, _) => CheckForUpdateInBackgroundIfDue(afterResume: false);
        _updatePoll.Start();

        Exit += (_, _) => _updatePoll?.Stop();
    }

    private void CheckForUpdateInBackgroundIfDue(bool afterResume)
    {
        if (_leaving || _handingOff || !ChecksUpdateAutomatically()) return;

        if (_updateSchedule.IsDue(DateTime.Now, afterResume)) _ = CheckForUpdateQuietlyAsync();
    }

    /// <summary>静かな確認。小窓は出さない。失敗は記録だけする（<see cref="UpdateClient"/> が残す）。</summary>
    private async Task CheckForUpdateQuietlyAsync()
    {
        if (_updater is null || _settings is null) return;

        try
        {
            var check = await _updater.CheckAsync(_settings.UpdateSource).ConfigureAwait(true);

            if (check.Status == UpdateStatus.Error) _updateSchedule.MarkFailed(DateTime.Now);
            else _updateSchedule.MarkChecked(DateTime.Now);

            ShowUpdateBanner(check);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 常駐中に、確認の想定外の失敗で落とさない
            Shell.ShellDiagnosticsLog.Write($"更新の確認: 想定外の失敗。{Kado.Core.Net.NetworkDiagnostics.Summarize(ex)}");
            _updateSchedule.MarkFailed(DateTime.Now);
        }
    }

    /// <summary>画面の上の帯の「新しい版 x.y.z があります」を出し入れする。</summary>
    private void ShowUpdateBanner(UpdateCheck check)
    {
        // 確かめられなかったときは、前に分かったことを残す
        if (check.Status == UpdateStatus.Error) return;

        _availableUpdate = check.Status == UpdateStatus.Available ? check : null;

        if (MainWindow?.DataContext is MainViewModel main)
        {
            main.UpdateBanner = check.Release is { } release && _availableUpdate is not null
                ? $"新しい版 {release.Version} があります"
                : null;
        }
    }

    /// <summary>手で押した確認。結果を知らせ、新しい版があれば小窓で尋ねる。帯を押したときもここ。</summary>
    private async Task CheckForUpdateManuallyAsync()
    {
        if (_updater is null || _settings is null || _checkingUpdate || _handingOff) return;

        _checkingUpdate = true;
        try
        {
            var progress = Views.ToastWindow.ShowPersistent("Kado", "更新を確認しています…");

            UpdateCheck check;
            try
            {
                check = await _updater.CheckAsync(_settings.UpdateSource).ConfigureAwait(true);
            }
            finally
            {
                progress.Close();
            }

            ShowUpdateBanner(check);

            switch (check.Status)
            {
                case UpdateStatus.UpToDate:
                    Views.ToastWindow.Show("Kado", $"最新の版です（{UpdateService.CurrentVersion}）", withSound: false);
                    break;

                case UpdateStatus.Preparing:
                    Views.ToastWindow.Show("Kado", "新しい版の配布物を準備しているところです。少し待ってからお試しください。", withSound: false);
                    break;

                case UpdateStatus.Disabled:
                    Views.ToastWindow.Show("Kado", check.Message!, withSound: false);
                    break;

                case UpdateStatus.Error:
                    Views.ToastWindow.ShowPersistent("更新を確認できませんでした", check.Message!);
                    break;

                case UpdateStatus.Available:
                    await OfferUpdateAsync(check).ConfigureAwait(true);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Shell.ShellDiagnosticsLog.Write($"更新の確認: 想定外の失敗。{Kado.Core.Net.NetworkDiagnostics.Summarize(ex)}");
            Views.ToastWindow.ShowPersistent("更新を確認できませんでした", ex.Message);
        }
        finally
        {
            _checkingUpdate = false;
        }
    }

    private async Task OfferUpdateAsync(UpdateCheck check)
    {
        if (check.Release is not { } release) return;

        var owner = Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? MainWindow;
        var (canInstall, reason) = UpdateService.CanInstall();

        switch (Views.UpdateWindow.Ask(owner, UpdateService.CurrentVersion, release, canInstall ? null : reason))
        {
            case Views.UpdateChoice.OpenPage:
                OpenPage(release.PageUrl);
                break;

            case Views.UpdateChoice.Install:
                await InstallUpdateAsync(release).ConfigureAwait(true);
                break;
        }
    }

    /// <summary>配布元のページやフォルダを開く。自分で組み立てた https の URL か、設定されたフォルダだけ。</summary>
    private static void OpenPage(string target)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true };

            // フォルダは、中の同じ名前の実行ファイルが起動されないよう explorer で開く
            if (!target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(target)) throw new DirectoryNotFoundException(target);

                start = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                start.ArgumentList.Add(target);
            }

            using var process = System.Diagnostics.Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Views.ToastWindow.ShowPersistent("Kado", $"開けませんでした：{target}");
        }
    }

    /// <summary>いま入れ替えを始められない理由。始められれば null。</summary>
    private string? BlocksUpdate()
    {
        var main = MainWindow?.DataContext as MainViewModel;

        if (main?.Sync.IsBusy == true) return "同期の最中です。終わってからもう一度お試しください。";
        if (Views.DragActivity.IsDragging) return "ドラッグの最中です。終わってからもう一度お試しください。";

        return null;
    }

    /// <summary>再起動で消える入力の中身。何も無ければ空。</summary>
    private string UnsavedInput()
    {
        var main = MainWindow?.DataContext as MainViewModel;
        var draft = main?.HasQuickDraft == true ? main.QuickText : string.Empty;

        return draft + string.Concat(Views.EditorWindowGuard.DirtyTitles());
    }

    private async Task InstallUpdateAsync(UpdateRelease release)
    {
        if (_updater is null) return;

        if (BlocksUpdate() is { } blocked)
        {
            Views.ToastWindow.ShowPersistent("更新できませんでした", blocked);
            return;
        }

        var unsaved = UnsavedInput();
        if (unsaved.Length > 0 && !Views.ConfirmWindow.Ask(
                MainWindow, "保存していない入力があります",
                "クイック入力の打ちかけや、編集中の内容は、再起動すると消えます。", "保存しないで更新", "キャンセル"))
        {
            return;
        }

        var window = new Views.UpdateProgressWindow();
        string? failure = null;

        window.ContentRendered += async (_, _) =>
        {
            try
            {
                failure = await RunInstallAsync(release, unsaved).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Shell.ShellDiagnosticsLog.Write($"更新: 失敗。{Kado.Core.Net.NetworkDiagnostics.Summarize(ex)}");
                failure = ex.Message;
            }

            window.Finish();
        };

        window.ShowDialog();

        if (failure is null) return;

        // 常駐の後片付けを済ませたあとの失敗は、この画面では続けられないので立ち上げ直す
        if (_handingOff)
        {
            // 途中で何が起きても終わる。抜けると、窓の無いまま錠を持ったプロセスが残る
            try
            {
                RestoreDatabaseIfMigrated();

                if (!_updater.RelaunchPrevious())
                {
                    Shell.FrontMessageBox.Show(
                        $"更新できませんでした：{failure}\n\nKado を起動し直してください。",
                        Shell.FrontButtons.Ok, Shell.FrontIcon.Error);
                }
            }
            finally
            {
                Shutdown();
            }

            return;
        }

        Views.ToastWindow.ShowPersistent("Kado", $"更新できませんでした：{failure}");
    }

    /// <summary>失敗した新しい版がスキーマを上げていたら、起動する前の写しへ戻す。</summary>
    private void RestoreDatabaseIfMigrated()
    {
        try
        {
            _connection?.Dispose();
            _connection = null;
            _syncConnection?.Dispose();
            _syncConnection = null;

            if (UpdateSnapshot.RestoreIfMigrated(CalendarDatabase.DefaultPath))
            {
                Shell.ShellDiagnosticsLog.Write("更新: 新しい版が上げたデータベースを、起動する前の写しに戻した");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Shell.ShellDiagnosticsLog.Write($"更新: データベースを戻せなかった。{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <returns>失敗した理由。成功して引き継いだら null（このプロセスは終わる）。</returns>
    private async Task<string?> RunInstallAsync(UpdateRelease release, string unsaved)
    {
        var downloaded = await _updater!.DownloadAsync(release).ConfigureAwait(true);

        // ダウンロードのあいだに、入力が変わったら中止する（確かめたあとに増えた分は消せない）
        if (BlocksUpdate() is { } blocked) return blocked;
        if (UnsavedInput() != unsaved) return "ダウンロードのあいだに編集の内容が変わったため、中止しました。";

        // トレイに入っていた窓は、再起動のあとも前へ出さない
        var keepHidden = MainWindow is { IsVisible: false } &&
                         MainWindow.DataContext is MainViewModel { Shell.IsAtEdge: false };

        // 確かめてから手放すまで await を挟まない（そのあいだに打ち込まれた内容は失われる）
        ReleaseForHandoff();

        var result = await _updater.ApplyAsync(downloaded, keepHidden).ConfigureAwait(true);

        if (result.Succeeded)
        {
            // 新しい版は錠が空くのを待っている。終了の後片付けに時間がかかっても待たせない
            _leaving = true;
            _instance?.Dispose();
            _instance = null;
            Shutdown();
            return null;
        }

        if (result.Outcome == SwapOutcome.RollbackFailed)
        {
            Shell.FrontMessageBox.Show(result.Message, Shell.FrontButtons.Ok, Shell.FrontIcon.Error);
        }

        return result.Outcome == SwapOutcome.RolledBack
            ? "新しい版を起動できなかったため、元の版に戻しました。"
            : result.Message;
    }

    /// <summary>
    /// 新しい版を起動する直前の後片付け。画面の端の予約・トレイ・ホットキー・裏の同期を手放して、窓を隠す。
    /// 二重起動の錠とデータベースの接続は、終わるときまで持つ。
    /// </summary>
    private void ReleaseForHandoff()
    {
        // 新しい版がスキーマを上げてから落ちても戻せるように。取れなければ何も手放さずに中止する
        if (_connection is not null) UpdateSnapshot.Take(_connection, CalendarDatabase.DefaultPath);

        _handingOff = true;
        _updatePoll?.Stop();
        _background?.Dispose();
        _background = null;
        _shellController?.Save();
        ReleaseShell();
        _hotKeys?.Dispose();
        _hotKeys = null;
        _tray?.Dispose();
        _tray = null;

        foreach (var window in Windows.OfType<Window>().Where(w => w is not Views.UpdateProgressWindow).ToArray())
        {
            window.Hide();
        }
    }

    /// <summary>引き継ぎの起動で、起動できたことを旧版へ知らせ、旧版の錠が空くのを待って引き取る。</summary>
    private void CompleteHandoff()
    {
        if (_handoff is not { } handoff) return;

        _handoff = null;
        s_handoffPending = false;
        SignalStarted(handoff.Signal);

        // 合図を受けた旧版は終わる。ここで黙って終わると誰も残らないので、取れなければ尋ねる
        while ((_instance = SingleInstance.TryAcquire(StartupArguments.PreviousProcessWait)) is null)
        {
            var answer = Shell.FrontMessageBox.Show(
                "前の Kado がまだ終わっていません。\n\n「再試行」: もう一度待ちます。「キャンセル」: この画面を終了します。",
                Shell.FrontButtons.RetryCancel, Shell.FrontIcon.Warning);

            if (answer != Shell.FrontResult.Retry)
            {
                Shutdown();
                return;
            }
        }

        _instance.ListenForActivation(() => Dispatcher.InvokeAsync(BringToFront));
        if (!DataLocation.PausesBackgroundSync) _background?.Start();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _updater?.CleanupLeftovers());
    }

    private static void SignalStarted(string name)
    {
        if (System.Threading.EventWaitHandle.TryOpenExisting(name, out var started))
        {
            using (started) started.Set();
        }
    }

    /// <summary>更新した直後なら知らせる。失敗して元の版を起動し直したときも知らせる。</summary>
    private void AnnounceUpdateResult(string[] args)
    {
        // 1.3.x から来たときは、いままでの版は分からない（入れた版の控えだけが残っている）
        var legacy = _settings?.TakeLegacyUpdateRecord();

        if (args.Contains(StartupArguments.UpdateFailed))
        {
            Views.ToastWindow.ShowPersistent(
                "Kado",
                $"更新できませんでした：新しい版への入れ替えか起動に失敗したため、元の版に戻しました。記録：{DataLocation.Directory}");
            return;
        }

        var from = StartupArguments.Handoff(args)?.From;
        var updated = from is not null
                      || args.Contains(StartupArguments.AfterUpdate)
                      || (UpdateVersion.TryParse(legacy, out var applied) && applied == UpdateService.CurrentVersion);
        if (!updated) return;

        var message = from is null
            ? $"Kado を {UpdateService.CurrentVersion} に更新しました"
            : $"Kado を {from} から {UpdateService.CurrentVersion} に更新しました";

        if (MainWindow?.DataContext is MainViewModel main) main.AnnounceStatus(message);
        Views.ToastWindow.Show("Kado", message, withSound: false);
    }

    /// <summary>
    /// 隠れている窓を前に出す。
    /// <para>畳まれていたら開く。2本目を起動したときに、押した甲斐があるようにする。</para>
    /// </summary>
    /// <summary>Windows の終了の問い合わせを受けたか。更新中の小窓が、終了を妨げないように見る。</summary>
    internal bool IsSessionEnding => _sessionEndQueried;

    internal bool IsHandingOff => _handingOff;

    internal void BringToFront()
    {
        if (_handingOff)
        {
            Views.ToastWindow.Show("Kado", "更新の最中です。終わると起動し直します。", withSound: false);
            return;
        }

        if (MainWindow is not { } window) return;

        // 居かたに応じた出し方（スライドなら最前面へ入れ直す）は ShellController が持つ。
        // スライド・ピン留めはタスクバーにボタンが無いので、ここで前に出せないと
        // 押したのに何も起きないように見える
        if (_shellController is { } controller)
        {
            controller.Show();
            return;
        }

        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;

        window.Show();
        window.Activate();
    }

    /// <summary>
    /// バックアップで置き換えて、アプリを立ち上げ直す。
    /// <para>
    /// 置き換えは接続を閉じてから。開いたまま差し替えると、書き込み待ちの内容と
    /// 食い違って壊れる。読み直すには立ち上げ直すのが確実で、途中の状態も残らない。
    /// </para>
    /// <para>
    /// <b>半分止まった状態で動き続けない。</b>
    /// 選ばれたファイルが読めるかは、何かを閉じる前に確かめる（読めなければ例外のまま返り、
    /// 画面は何も閉じていないので、そのまま使える）。閉じたあとに置き換えが失敗したときは、
    /// 元のデータのまま立ち上げ直す（<see cref="DatabaseBackup.RestoreFrom"/> は、本体へ触れる前に
    /// 別名へ写してから置き換えるので、失敗しても元のデータは残っている）。
    /// </para>
    /// </summary>
    private void RestoreAndRestart(string backupPath)
    {
        // 何も壊す前に確かめる。違うファイルを選んでも、ここで例外になって画面に戻れる
        DatabaseBackup.EnsureReadableDatabase(backupPath);

        // 復元の直前にも世代バックアップを1本残す（項目4）。復元は「いまの内容を
        // すべて置き換える」破壊的操作で、選んだファイルを取り違えても後戻りできない。
        // 接続を閉じる前、まだ読める間に取る。失敗しても復元そのものは止めない
        if (_connection is { } current) AutoBackupService.TryRunSafety(current);

        // ここから先は、画面が使う接続を閉じる。終わるまでのわずかな間に画面のタイマーが
        // 読み込みを試みても、予期しないエラーとして見せない
        _leaving = true;

        _background?.Dispose();
        _background = null;
        _google?.Dispose();
        _google = null;
        _connection?.Dispose();
        _connection = null;
        _syncConnection?.Dispose();
        _syncConnection = null;

        try
        {
            DatabaseBackup.RestoreFrom(backupPath, CalendarDatabase.DefaultPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or FileNotFoundException or SqliteException)
        {
            // 接続を閉じたあとなので、このまま動き続けられない。元のデータのまま立ち上げ直す
            Shell.ShellDiagnosticsLog.Write($"復元: 失敗。元のデータのまま立ち上げ直します。{ex.GetType().Name}: {ex.Message}");

            Shell.FrontMessageBox.Show(
                "バックアップから復元できませんでした。元のデータのまま、Kado を立ち上げ直します。\n\n"
                + (ex is SqliteException sqlite ? SqliteFailure.DescribeReason(sqlite) : ex.Message),
                Shell.FrontButtons.Ok, Shell.FrontIcon.Warning);
        }

        RestartProcess();
    }

    /// <summary>
    /// 認可のページを既定のブラウザで開く。
    /// <para>
    /// アプリの中に埋め込まない。認可はパスワードを入れる場面なので、利用者が
    /// いつも使っているブラウザの画面で、URL を自分で確かめられるほうがよい。
    /// ブラウザを起動できないと <see cref="System.ComponentModel.Win32Exception"/> になる
    /// （呼び出し側が文言にする）。
    /// </para>
    /// </summary>
    private static void OpenInBrowser(string url)
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
        {
            UseShellExecute = true,
        });
    }

    /// <summary>
    /// いまの exe をもう一度起動して、自分は終わる。
    /// <para>
    /// <b>前のプロセスの終了を待つ引数を付ける。</b>付けないと、新しいほうの二重起動の判定が、
    /// まだミューテックスを持っている自分と競合し、「すでに起動しています」で即座に終わる。
    /// 起動できなかったときは理由を出す（黙って終わると、アプリが消えたように見える）。
    /// </para>
    /// </summary>
    private void RestartProcess()
    {
        _leaving = true;

        // 引き継ぎの起動の途中で立ち上げ直すのは、起動できたということ。旧版に戻させない
        if (_handoff is { } handoff)
        {
            s_handoffPending = false;
            SignalStarted(handoff.Signal);
        }

        if (!TryLaunchSelf())
        {
            Shell.FrontMessageBox.Show(
                "Kado を自動で立ち上げ直せませんでした（セキュリティ ソフトなどに止められた可能性があります）。"
                + "いったん終了します。もう一度、Kado を起動してください。",
                Shell.FrontButtons.Ok, Shell.FrontIcon.Warning);
        }

        Shutdown();
    }

    /// <summary>自分の exe を、前のプロセスの終了を待つ引数つきで起動する。起動できたか。</summary>
    private static bool TryLaunchSelf()
    {
        if (Environment.ProcessPath is not { Length: > 0 } exe) return false;

        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true };
            start.ArgumentList.Add(StartupArguments.AfterRestart);
            System.Diagnostics.Process.Start(start);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Shell.ShellDiagnosticsLog.Write($"立ち上げ直し: 失敗。{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    // ------------------------------------------------------------------
    // データベースを開けなかったとき（要件書 3章・安全装置）
    // ------------------------------------------------------------------

    /// <summary>
    /// データベースを開く。開けなければ、理由に合わせて案内する。
    /// <para>
    /// <b>「ロックされている」と「壊れている」を取り違えない。</b>ほかのプロセスが使っているだけなのに
    /// 「壊れている」扱いにして、健全なデータを退避させてはいけない。
    /// ロック・権限・ディスクの空きは、時間をおいてやり直すか終了を選ばせる（退避は勧めない）。
    /// 本当に壊れているとき（SQLITE_CORRUPT・NOTADB）と新しい版のデータのときだけ、
    /// 「どけて新しく始める」「バックアップから戻す」を選ばせる。
    /// </para>
    /// </summary>
    /// <returns>開けた接続。開けなかった（終了・立ち上げ直しにした）なら null。</returns>
    private SqliteConnection? OpenDatabaseOrAskUser()
    {
        var triedSnapshot = false;

        while (true)
        {
            try
            {
                return CalendarDatabase.OpenDefault().ConnectAndMigrate();
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException
                                           or IOException or UnauthorizedAccessException)
            {
                var kind = DatabaseOpenFailure.Classify(ex);

                Shell.ShellDiagnosticsLog.Write($"データベースを開けません（{kind}）。{ex.GetType().Name}: {ex.Message}");

                // 引き継ぎの起動では尋ねずに終わり、元の版へ戻してもらう
                if (s_handoffPending)
                {
                    Shutdown(1);
                    return null;
                }

                // 更新に失敗して戻したのに、データベースだけ新しい版のままになっている場合
                if (kind == DatabaseOpenFailureKind.NewerVersion && !triedSnapshot)
                {
                    triedSnapshot = true;
                    try
                    {
                        if (UpdateSnapshot.RestoreIfMigrated(CalendarDatabase.DefaultPath)) continue;
                    }
                    catch (Exception restore) when (restore is not OutOfMemoryException)
                    {
                        Shell.ShellDiagnosticsLog.Write($"更新前の写しから戻せなかった。{restore.GetType().Name}: {restore.Message}");
                    }
                }

                if (DatabaseOpenFailure.OffersSetAside(kind))
                {
                    HandleBrokenDatabase(kind, ex);
                    return null;
                }

                var answer = Shell.FrontMessageBox.Show(
                    DatabaseOpenFailure.Describe(kind, CalendarDatabase.DefaultPath)
                    + $"\n\n詳細: {ex.Message}\n\n「再試行」: もう一度開きます。「キャンセル」: 終了します。",
                    Shell.FrontButtons.RetryCancel, Shell.FrontIcon.Error);

                if (answer != Shell.FrontResult.Retry)
                {
                    Shutdown(1);
                    return null;
                }

                // 掴んだままのものを手放し、少し間をおいてから開き直す
                SqliteConnection.ClearAllPools();
                Thread.Sleep(1000);
            }
        }
    }

    /// <summary>
    /// 壊れている（または新しい版の）データベースの案内。
    /// <para>
    /// 黙って落とすと、利用者には何もできない。せめて「壊れたものをどけて
    /// 新しく始める」「バックアップから戻す」を選べるようにする。
    /// </para>
    /// </summary>
    private void HandleBrokenDatabase(DatabaseOpenFailureKind kind, Exception ex)
    {
        var choice = Shell.FrontMessageBox.Show(
            DatabaseOpenFailure.Describe(kind, CalendarDatabase.DefaultPath) + "\n\n"
            + "「はい」: データをどけて、新しく始めます（今までの予定・タスクは"
            + "戻せなくなりますが、ファイル自体は残るので後から取り出せます）。\n"
            + "「いいえ」: バックアップファイルから復元します。\n"
            + "「キャンセル」: 何もせず終了します。\n\n"
            + $"詳細: {ex.Message}\n保存先: {CalendarDatabase.DefaultPath}",
            Shell.FrontButtons.YesNoCancel, Shell.FrontIcon.Error);

        switch (choice)
        {
            case Shell.FrontResult.Yes:
                SetAsideBrokenDatabaseAndRestart();
                return;

            case Shell.FrontResult.No:
                RestoreFromPickedBackupAndRestart();
                return;

            default:
                Shutdown(1);
                return;
        }
    }

    /// <summary>
    /// 壊れたデータベースをどけて、立ち上げ直す。
    /// <para>
    /// 消すのではなく <c>.broken-日時</c> へ改名する。中身を諦めるのはこちらの判断
    /// だけでは決められないので、あとから利用者が手で取り出せるように残しておく。
    /// </para>
    /// </summary>
    private void SetAsideBrokenDatabaseAndRestart()
    {
        try
        {
            // 接続を使い終わってもプールに残る。どけようとしているファイルを
            // 掴んだままだと、改名も失敗する
            SqliteConnection.ClearAllPools();

            var target = CalendarDatabase.DefaultPath;

            // 同じ接尾辞でそろえて改名する。-wal / -shm は消さずに残す
            // （WAL に書き込み済みで本体に反映されていない内容が、取り出せるように）。
            // 本体が無くても、-wal / -shm だけが残っていると次の新しいデータベースと食い違うのでどける
            var stamp = $".broken-{DateTimeOffset.Now:yyyyMMdd-HHmmss}";

            foreach (var suffix in (string[])["", "-wal", "-shm"])
            {
                var file = target + suffix;
                if (File.Exists(file)) File.Move(file, file + stamp);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Shell.FrontMessageBox.Show(
                $"壊れたデータをどけられませんでした。\n\n{ex.Message}",
                Shell.FrontButtons.Ok, Shell.FrontIcon.Error);
            Shutdown(1);
            return;
        }

        RestartProcess();
    }

    /// <summary>選んだバックアップファイルで置き換えて、立ち上げ直す。</summary>
    private void RestoreFromPickedBackupAndRestart()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "復元するバックアップを選ぶ",
            Filter = "Kado のバックアップ (*.db)|*.db|すべてのファイル (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true)
        {
            Shutdown(1);
            return;
        }

        try
        {
            DatabaseBackup.RestoreFrom(dialog.FileName, CalendarDatabase.DefaultPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or FileNotFoundException or SqliteException)
        {
            Shell.FrontMessageBox.Show(
                "復元できませんでした。\n\n"
                + (ex is SqliteException sqlite ? SqliteFailure.DescribeReason(sqlite) : ex.Message),
                Shell.FrontButtons.Ok, Shell.FrontIcon.Error);
            Shutdown(1);
            return;
        }

        RestartProcess();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // いちばん先に外す。データベースを閉じたあとでは印を消せない
        ReleaseShell();

        _tray?.Dispose();
        _hotKeys?.Dispose();
        _background?.Dispose();
        _google?.Dispose();
        _connection?.Dispose();
        _syncConnection?.Dispose();
        _instance?.Dispose();

        // 終了の問い合わせを受けていたなら、結果（本当に終わるのか、取り消されたのか）が届くまで
        // 見張りを生かしておく。そうでなければ、ここで止める
        _sessionWatcher?.Dispose();

        // 終わりまでの行を書き切る（shell.log は別のスレッドがまとめて書いている）
        Shell.ShellDiagnosticsLog.Flush();

        base.OnExit(e);
    }

    // ------------------------------------------------------------------
    // シャットダウン・サインアウト
    // ------------------------------------------------------------------

    /// <summary>
    /// 終了の問い合わせ（<c>WM_QUERYENDSESSION</c>）。
    /// <para>
    /// <b>ここでは保存と後片付けの準備だけをする。</b>AppBar を外すのは、実際に終わるとき
    /// （<see cref="OnExit"/>、または見張りが <c>WM_ENDSESSION</c> の wParam=TRUE を受けたとき）。
    /// ここで外すと、他のアプリが取り消したときにワークエリアだけが戻って、常駐が中途半端になる。
    /// </para>
    /// <para>
    /// WPF はこの問い合わせを取り消さない限り、自分で <see cref="Application.Shutdown()"/> を呼ぶ。
    /// 取り消せば Windows のシャットダウンを妨げてしまうので、取り消さない。そのかわり、
    /// 他のアプリが取り消したときは <see cref="SessionEndWatcher"/> が立ち上げ直して常駐を続ける
    /// （<see cref="OnSessionResolved"/>）。
    /// </para>
    /// </summary>
    private void HandleSessionEnding(SessionEndingCancelEventArgs args)
    {
        _sessionEndQueried = true;

        try
        {
            // 居かたを控える（終わるときに DB へ書き出す準備）
            _shellController?.Save();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 保存できなくても、終了の邪魔はしない
        }
    }

    /// <summary>
    /// 終了の結果が届いた（見張りのスレッドから呼ばれる）。
    /// </summary>
    /// <param name="ending">本当に終わるか（<c>WM_ENDSESSION</c> の wParam）。</param>
    private void OnSessionResolved(bool ending)
    {
        if (ending)
        {
            // 本当に終わる。この関数が返ると Windows がプロセスを終わらせるので、
            // AppBar を外すのはここで済ませる（すでに外れていれば何もしない）
            ReleaseShellFromAnyThread();

            // この関数が返ると Windows がプロセスを終わらせる。行列に残った行をここで書き切る
            Shell.ShellDiagnosticsLog.Flush();
            return;
        }

        // 他のアプリが取り消した。WPF は問い合わせの時点で終わりにかかっているので、
        // 立ち上げ直して常駐を続ける。問い合わせを受けていなければ（まだ動いているなら）何もしない
        if (_sessionEndQueried && !_reallyExiting)
        {
            Shell.ShellDiagnosticsLog.Write("シャットダウンが取り消されたので、立ち上げ直します");
            TryLaunchSelf();
        }
    }

    // ------------------------------------------------------------------
    // シェル統合（要件書 2章・7章）
    // ------------------------------------------------------------------

    /// <summary>トレイ・ホットキー・居かたの制御を組み立てる。</summary>
    private void SetUpShell(MainWindow window)
    {
        if (window.DataContext is not MainViewModel main || _dockStore is null) return;

        // メニュー・ポップアップの開閉をまとめて数え始める（項目3）。
        // ShellController より前でよい。ContextMenu/Popup がまだ1つも開いて
        // いない起動直後に呼ぶので、順序そのものは問わない
        Shell.PopupActivityHooks.Install();

        _shellController = new Shell.ShellController(window, main.Shell, _dockStore);

        // スライドの引っ込め方と、いちばん細くできる幅は設定から。
        // 変えたらその場で効かせる
        if (_settings is { } settings)
        {
            _shellController.SlideOutOnLeave = settings.SlideOutOnLeave;
            main.Shell.MinWidth = settings.MinWidth;

            settings.Changed += (_, _) =>
            {
                main.Shell.MinWidth = settings.MinWidth;

                if (_shellController is { } controller)
                {
                    controller.SlideOutOnLeave = settings.SlideOutOnLeave;
                }
            };
        }

        // 削れなかったときは理由を出す。黙って諦めると、押しても何も起きないとしか
        // 見えない。同じ理由を何度も出さないよう、1回だけにする
        var dockComplaint = (string?)null;
        _shellController.DockFailed += (_, reason) =>
        {
            if (string.Equals(dockComplaint, reason, StringComparison.Ordinal)) return;

            dockComplaint = reason;

            MessageBox.Show(
                window,
                $"{reason}\n\n画面端には寄せましたが、他のウィンドウを最大化すると重なります。",
                "Kado", MessageBoxButton.OK, MessageBoxImage.Warning);
        };

        _shellController.Restore();

        // DB 版の印だけでなく、DB を介さない印も合わせておく。Restore() は直接
        // Apply() を呼ぶので ModeChanged は上がらず、ここで一度明示的に合わせる
        Shell.WorkAreaGuard.MarkReserved(main.Shell.Mode == ShellMode.Dock);

        // メニューの「Kado を終了」。閉じるボタンと違い、トレイに入らず本当に終わる
        main.QuitRequested += (_, _) => { _reallyExiting = true; Shutdown(); };

        _tray = new Shell.TrayIcon("Kado", BuildTrayMenu(main));
        _tray.Activated += (_, _) => Dispatcher.Invoke(BringToFront);

        // 他のアプリを使っているあいだでも効かせる。取られていれば黙って諦める
        _hotKeys = Shell.GlobalHotKeys.Attach(window);
        if (_hotKeys is not null) _hotKeys.Pressed += (_, kind) => Dispatcher.Invoke(() => OnHotKey(main, kind));

        // 居かたが変わるたびに控える。終了時だけだと、落ちたときに戻せない
        main.Shell.ModeChanged += (_, _) => _shellController?.Save();
        main.Shell.EdgeChanged += (_, _) => _shellController?.Save();
        // 幅は「決まったとき」に1回だけ。つまんでいるあいだは動かすたびに DockWidthChanged が
        // 来るが、そのたびに DB へ書かない（離したときに DockWidthCommitted が1回来る）
        main.Shell.DockWidthCommitted += (_, _) => _shellController?.Save();

        // ワークエリアを削っている／いないの、DB を介さない印も同じタイミングで
        // 合わせる。データベースが壊れて開けなくなったときの最後の砦になる
        // （WorkAreaGuard.RecoverIfNeeded()、App.OnStartup 側）
        main.Shell.ModeChanged += (_, _) =>
            Shell.WorkAreaGuard.MarkReserved(main.Shell.Mode == ShellMode.Dock);
    }

    /// <summary>
    /// Windows の明暗の切り替えに、配色「自動」で追随する。
    /// <para>
    /// 起動時に1回読んで当てるだけだと、Windows 側で明暗を切り替えても、アプリを開き直すまで
    /// 前のままになる。システムの設定変更の通知（General・Color）を受けて、自動のときだけ、
    /// 明暗が変わっていれば当て直す（<see cref="ThemeManager.ReapplyIfSystemChanged"/>）。
    /// </para>
    /// <para>
    /// この知らせは UI のスレッドには来ないので、渡し直してから触る。
    /// <b>static イベントで、購読したままだとアプリより長く生きて漏れる。</b>終了時に必ず外す。
    /// </para>
    /// </summary>
    private void WatchSystemTheme()
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Exit += (_, _) => Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;

        void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs args)
        {
            if (args.Category is not (Microsoft.Win32.UserPreferenceCategory.General
                or Microsoft.Win32.UserPreferenceCategory.Color)) return;

            Dispatcher.BeginInvoke(() => ThemeManager.ReapplyIfSystemChanged());
        }
    }

    /// <summary>
    /// スリープから戻ったとき・時計を変えられたときに、すぐ追いつく（要件書 7.5）。
    /// <para>
    /// 眠っているあいだタイマーは止まっている。起きたあと次の1分を待つと、その間に
    /// 知らせるはずだった予定が遅れる。<see cref="ReminderService"/> は「知らせる時刻を
    /// 過ぎていて、まだ始まっていないもの」を出す作りなので、起こしてやれば取り戻せる。
    /// 日をまたいで眠っていた場合も、「今日」と選択日をすぐ新しい日へ移せる。
    /// </para>
    /// <para>
    /// この知らせは UI のスレッドには来ないので、渡し直してから触る。
    /// <b>どちらも static イベントで、購読したままだとアプリより長く生きて漏れる。</b>
    /// 終了時に必ず外す。
    /// </para>
    /// </summary>
    private void WatchForResume(MainWindow window)
    {
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.TimeChanged += OnTimeChanged;
        Exit += (_, _) =>
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            Microsoft.Win32.SystemEvents.TimeChanged -= OnTimeChanged;
        };

        void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs args) =>
            Recheck(args.Mode switch
            {
                Microsoft.Win32.PowerModes.Resume => ClockChange.Resume,
                Microsoft.Win32.PowerModes.Suspend => ClockChange.Suspend,
                _ => ClockChange.PowerStatus,
            });

        void OnTimeChanged(object? sender, EventArgs args) => Recheck(ClockChange.TimeChanged);

        void Recheck(ClockChange change)
        {
            // 復帰したら、少し待ってから裏の同期を1回起こす。戻った直後はネットワークがまだ無いので、
            // すぐ叩かない（BackgroundSync.ResumeDelay）。この知らせは UI のスレッドには来ないが、
            // SyncSoon はどのスレッドから呼んでもよい
            if (ClockChangeRules.ShouldSyncAfter(change)) _background?.SyncSoon();

            if (!ClockChangeRules.ShouldRecheck(change)) return;

            Dispatcher.BeginInvoke(() =>
            {
                if (window.DataContext is not MainViewModel main) return;

                // タイムゾーンや書式のキャッシュは、最初に読んだ値のまま残る。時計を変えられたら
                // 捨てる（先に捨てないと、次の UpdateNow も古いゾーンの「いま」で動く）。
                // カルチャは呼んだスレッドのものに効くので、通知が来るスレッドではなく画面のスレッドで
                if (ClockChangeRules.ShouldRefreshCaches(change))
                {
                    ClockCaches.Refresh();
                    main.OnClockChanged(DateTime.Now);
                }
                else
                {
                    main.UpdateNow(DateTime.Now);
                }
            });

            // 日をまたいで眠っていたら、24時間を待たずに新しい版を確かめる。ネットワークが戻るのを待ってから
            if (ClockChangeRules.ShouldSyncAfter(change))
            {
                _ = Task.Delay(BackgroundSync.ResumeDelay).ContinueWith(
                    _ => Dispatcher.BeginInvoke(() => CheckForUpdateInBackgroundIfDue(afterResume: true)),
                    TaskScheduler.Default);
            }
        }
    }

    /// <summary>トレイのメニュー（要件書 7.4）。
    /// <para>
    /// 作りは WPF の <c>ContextMenu</c>（Win32 のメニューではない）。チェックは項目の <c>IsChecked</c> を、
    /// 開くたびに（<c>Opened</c>）いまの状態に合わせ直す。出しかた（ウィンドウ／スライド／固定）は3択で、
    /// 今のものにチェックが付く。寄せる辺（左端／右端）も同じ。
    /// </para>
    /// <para>ショートカットはここには出さない。</para>
    /// </summary>
    private System.Windows.Controls.ContextMenu BuildTrayMenu(MainViewModel main)
    {
        var menu = new System.Windows.Controls.ContextMenu();

        System.Windows.Controls.MenuItem Add(string header, Action action)
        {
            var item = new System.Windows.Controls.MenuItem { Header = header };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            return item;
        }

        void Separator() => menu.Items.Add(new System.Windows.Controls.Separator());

        Add("Kado を開く", BringToFront);
        Add("予定を追加…", () =>
        {
            BringToFront();
            main.AddEventCommand.Execute(null);
        });
        Separator();

        // 出しかたと、出す位置を分ける。ツールバーのボタンと同じ考え方で、
        // 上の3つが「どう出すか」、下の2つが「どちらの端から出すか」
        var window = Add("ウィンドウ", () => main.Shell.ToWindowCommand.Execute(null));
        var slide = Add("スライド", () => main.Shell.ToOverlayCommand.Execute(null));
        var dock = Add("固定", () => main.Shell.ToDockCommand.Execute(null));
        Separator();

        var left = Add("左端", () => main.Shell.EdgeLeftCommand.Execute(null));
        var right = Add("右端", () => main.Shell.EdgeRightCommand.Execute(null));
        Separator();

        // 繋いでいなければ同期できない。そのときは設定の「Google」を開く（ツールバーの同期のボタンと同じ）
        var sync = Add("今すぐ同期", () => main.SyncButtonCommand.Execute(null));
        Add("設定…", () =>
        {
            BringToFront();
            main.OpenSettingsCommand.Execute(null);
        });
        Separator();

        // ここでだけ本当に終わる。閉じるボタンはトレイに入るだけ
        Add("Kado を終了", () => { _reallyExiting = true; Shutdown(); });

        // 開くたびに、いまの状態に合わせる
        menu.Opened += (_, _) =>
        {
            window.IsChecked = main.Shell.Mode == ShellMode.Window;
            slide.IsChecked = main.Shell.Mode == ShellMode.Overlay;
            dock.IsChecked = main.Shell.Mode == ShellMode.Dock;
            left.IsChecked = main.Shell.IsAtLeft;
            right.IsChecked = main.Shell.IsAtRight;
            sync.Header = main.Sync.MenuLabel;
        };

        return menu;
    }

    private void OnHotKey(MainViewModel main, Shell.HotKeyKind kind)
    {
        switch (kind)
        {
            // 画面端に留めると枠が消える。ここが最後の戻り口になるので、
            // 前に出すより先に外す
            case Shell.HotKeyKind.Pin:
                main.Shell.TogglePinCommand.Execute(null);
                return;

            case Shell.HotKeyKind.Slide:
                main.Shell.ToggleSlideCommand.Execute(null);
                return;
        }

        BringToFront();

        // クイック入力の欄へ飛ばす。呼び出してから手で探させない
        if (kind == Shell.HotKeyKind.QuickEntry) (MainWindow as MainWindow)?.FocusQuickInput();
    }

    /// <summary>
    /// 閉じるボタンではトレイに入るだけにする（要件書 7.4）。
    /// <para>終了はトレイのメニューから。更新のための終了はここを通らない。</para>
    /// </summary>
    private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // トレイにアイコンが出ていないあいだは隠さない。隠すと、窓を呼び戻す入口がどこにも無い。
        // （Explorer の再起動やログオン直後の失敗で出ていないときは、そのまま閉じる＝終了する。
        // 見えない常駐を残すよりよい）
        var closeToTray = _settings is not { CloseToTray: false };

        if (!Shell.TrayPolicy.HidesOnClose(_reallyExiting, _tray?.IsShown == true, closeToTray)) return;

        e.Cancel = true;
        MainWindow?.Hide();
    }

    /// <summary>
    /// ワークエリアを元に戻す。
    /// <para>
    /// <b>何度呼んでも安全。</b>落ち方がいくつもあるので、それぞれの口から呼べるように
    /// してある。ここを通らずに落ちた場合は、次の起動で <c>WorkAreaGuard</c> が戻す。
    /// </para>
    /// </summary>
    /// <summary>
    /// どのスレッドからでも、ワークエリアを元に戻す。
    /// <para>
    /// <see cref="AppDomain.UnhandledException"/> は、落ちたスレッド（多くは画面以外）で来る。
    /// <c>ReleaseShell</c> は画面のスレッドのもの（AppBar と窓）を触るので、画面のスレッドへ渡して
    /// <b>同期的に</b>行う。終わるのを待たないと、渡した処理が走る前にプロセスが終わる。
    /// ただし画面のスレッドも止まっている（デッドロックなど）ことがあるので、<b>待つのは3秒まで</b>。
    /// 間に合わなかったときは、次の起動で <c>WorkAreaGuard</c> が戻す（終了印が残っている）。
    /// </para>
    /// </summary>
    private void ReleaseShellFromAnyThread()
    {
        try
        {
            if (Dispatcher.CheckAccess())
            {
                ReleaseShell();
                return;
            }

            Dispatcher.Invoke(
                ReleaseShell, DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(3));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 画面のスレッドがもう無い（終わった）、渡せなかった。ここでの失敗は、元の落ちた理由を隠さない
        }
    }

    private void ReleaseShell()
    {
        try
        {
            _shellController?.Dispose();
            _shellController = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // ここで例外を出すと、元の落ちた理由が見えなくなる
        }
    }
}
