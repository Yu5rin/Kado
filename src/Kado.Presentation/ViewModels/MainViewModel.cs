using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Kado.Core.Import;
using Kado.Core.Input;
using Kado.Data.Models;
using Kado.Data.Repositories;
using Kado.Google.Mapping;
using Kado.Google.OAuth;
using Kado.Presentation.Editing;
using Kado.Presentation.Infrastructure;
using Kado.Presentation.Links;
using Kado.Presentation.Menus;
using Kado.Presentation.Net;
using Kado.Presentation.Notifications;
using Kado.Presentation.Settings;
using Microsoft.Data.Sqlite;

namespace Kado.Presentation.ViewModels;

/// <summary>本体に出すビューの種類。</summary>
public enum CalendarView
{
    Month,
    Week,
    Day,

    /// <summary>年（ストリップ／カレンダー）。年度単位（4月〜翌3月）。</summary>
    Year,

    /// <summary>一覧（アジェンダ）。予定のない日は畳んで流す。</summary>
    Agenda,
}

/// <summary>
/// ウィンドウモードの本体。
/// <para>
/// 左のミニ月暦・中央の本体ビュー・右の選択日という3ペイン構成（要件書 5.2）。
/// 左パネルは折りたたむことができ、閉じても情報が欠けないよう実働日のサマリーは
/// ツールバー側に置く。
/// </para>
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IStatusSource
{
    private readonly CalendarWorkspace _workspace;
    private readonly IEditorPresenter _editors;
    private readonly IFileDialogs _files;
    private readonly Editing.IAttachmentUploader _attachmentUploader;

    /// <summary>
    /// リンクと添付を開く。右クリックメニューも、予定・タスクの編集画面も、これを通る
    /// （確認の決まりを1か所に置くため）。
    /// </summary>
    private readonly LinkLauncher _links;
    private readonly GoogleClientSecretsStore? _googleClient;

    private readonly AppSettings? _settings;
    private readonly IStartupRegistration _startup;
    private readonly WorkdayFeedClient _feed;

    /// <summary>予定の前と朝のまとめを知らせる。設定を渡されていなければ持たない。</summary>
    private readonly ReminderService? _reminders;

    /// <summary>知らせる口。設定画面の「試しに知らせる」でも使う。</summary>
    private readonly INotifier _notifier;

    private CalendarView _currentView = CalendarView.Month;
    private DayOfWeek _weekStart;
    private bool _isSidePanelOpen = true;
    private bool _isMainViewOpen = true;
    private bool _isDetailPaneOpen = true;
    private readonly TimeProvider _clock;
    private DateOnly _today;
    private string? _statusMessage;
    private string _searchText = string.Empty;
    private IReadOnlyList<SearchResultViewModel> _searchResults = [];
    private string? _searchMessage;
    private string _quickText = string.Empty;
    private double _sidePanelWidth;
    private double _detailPaneWidth;
    private bool _isBusy;

    /// <summary>
    /// ミニ月暦が中央に追従しているか（項目9）。
    /// <para>
    /// 既定は追従。ミニ月暦自身の「前の月／次の月」で送ったときだけ離れ、
    /// 中央が動いたら（<see cref="SyncMiniToCenter"/>）また追従に戻す。
    /// </para>
    /// </summary>
    private bool _miniFollowsCenter = true;

    /// <summary>
    /// <see cref="RebuildViews"/> が実際に読む設定の、前回の値。
    /// <para>
    /// <see cref="AppSettings.Changed"/> はどの項目が変わったかを教えてくれないので、
    /// ここで控えて比べる。これらが変わっていないのに設定が変わるたびにビュー一式を
    /// 作り直すと、通知音のON/OFFのような無関係な設定でも月・週・日・年が総入れ替えになる。
    /// </para>
    /// </summary>
    private TimeOnly _lastDayStart;

    /// <inheritdoc cref="_lastDayStart"/>
    private TimeOnly _lastDayEnd;

    /// <inheritdoc cref="_lastDayStart"/>
    private int _lastHourHeight;

    /// <inheritdoc cref="_lastDayStart"/>
    private YearLayout _lastYearLayout;

    /// <summary>初回起動だけ出す案内（項目7）を、もう読んだか。</summary>
    private const string OnboardingSeenKey = "ui.onboarding_seen";

    private bool _showsOnboarding;

    private StatusKind _statusKind;

    public MainViewModel(CalendarWorkspace workspace, DateOnly today, DayOfWeek weekStart = DayOfWeek.Sunday,
        IEditorPresenter? editors = null, IFileDialogs? files = null,
        GoogleClientSecretsStore? googleClient = null,
        Sync.IGoogleSync? google = null,
        TimeProvider? clock = null,
        AppSettings? settings = null,
        IStartupRegistration? startup = null,
        INotifier? notifier = null,
        DockPlacement? shell = null,
        WorkdayFeedClient? feed = null,
        Editing.IAttachmentUploader? attachmentUploader = null,
        ILinkOpener? linkOpener = null,
        IClipboard? clipboard = null)
    {
        _clock = clock ?? TimeProvider.System;
        _feed = feed ?? new WorkdayFeedClient();
        _googleClient = googleClient;
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _editors = editors ?? NullEditorPresenter.Instance;
        _files = files ?? NullFileDialogs.Instance;
        _attachmentUploader = attachmentUploader ?? Editing.NullAttachmentUploader.Instance;
        _links = new LinkLauncher(linkOpener ?? NullLinkOpener.Instance);
        _clipboard = clipboard ?? NullClipboard.Instance;
        _today = today;

        _sidePanelWidth = ReadWidth(SidePanelWidthKey, DefaultSidePanelWidth, MinSidePanelWidth, MaxSidePanelWidth);
        _detailPaneWidth = ReadWidth(DetailPaneWidthKey, DefaultDetailPaneWidth, MinDetailPaneWidth, MaxDetailPaneWidth);

        // 設定を渡されていれば、そちらが週の始まりを決める。渡されないのはテストと、
        // 設定を持たない画面。その場合は引数のままにする
        _settings = settings;
        _startup = startup ?? NullStartupRegistration.Instance;
        _notifier = notifier ?? NullNotifier.Instance;
        _weekStart = settings?.WeekStart ?? weekStart;

        Shell = new ShellViewModel(shell ?? DockPlacement.Unknown);

        // 起動の記録（StartupTrace）。100ms を超えた組み立ては shell.log に1行ずつ残る
        SourceLists = StartupTrace.Measure(
            "SourceListsViewModel", () => new SourceListsViewModel(workspace));
        SelectedDay = StartupTrace.Measure(
            "SelectedDayViewModel", () => new SelectedDayViewModel(workspace, today, today, SourceLists));
        BuildViews(today, today);

        // 初回起動だけの案内（項目7）。AppSettings ではなく、既に幅の記憶などで
        // 使っている workspace.Settings（DB の汎用キーと値）に乗せる。AppSettings.cs は
        // 別担当の範囲のため触れない
        _showsOnboarding = StartupTrace.Measure(
            "設定の読み込み(初回案内)", () => _workspace.Settings.Get(OnboardingSeenKey) != "1");

        if (settings is not null)
        {
            // 設定を書けなかった（ディスクいっぱい・ロック）。この実行のあいだは効くが、次には残らない
            settings.SaveFailed += (_, ex) => OnSettingsSaveFailed(ex);

            workspace.CountInCalendarDays = settings.CountInCalendarDays;

            SourceLists.DefaultCalendarId = settings.DefaultCalendarId;
            SourceLists.DefaultCalendarChanged += (_, id) => settings.DefaultCalendarId = id;

            SourceLists.DefaultTaskListId = settings.DefaultTaskListId;
            SourceLists.DefaultTaskListChanged += (_, id) => settings.DefaultTaskListId = id;
            _reminders = StartupTrace.Measure(
                "ReminderService", () => new ReminderService(workspace, settings, _notifier));

            // BuildViews(today, today) がすでにこれらの値で組んである。以後の比較の
            // 基準にする
            _lastDayStart = settings.DayStart;
            _lastDayEnd = settings.DayEnd;
            _lastHourHeight = settings.HourHeight;
            _lastYearLayout = settings.YearLayout;

            // 週の始まりや表示時間帯など、ビューの組み立てに効く設定が変わったときだけ
            // 組み直す。通知音や既定カレンダーのような無関係な設定まで来るたびに
            // 月・週・日・年の一式を作り直していたので、実際に読んでいる項目だけ比べる
            settings.Changed += (_, _) =>
            {
                // 年の出し方は年ビューだけの話。全ビューを作り直さず、作ってある年ビューに
                // 切り替えを伝えるだけにする（年ビューの中のボタンで切り替えたときも、
                // 持ち主である年ビューは新しい出し方になっている）。まだ作っていなければ、
                // 作るときに設定から読む
                if (_lastYearLayout != settings.YearLayout)
                {
                    _lastYearLayout = settings.YearLayout;
                    if (_year is not null && _year.Layout != settings.YearLayout) _year.Layout = settings.YearLayout;
                }

                var layoutChanged =
                    _weekStart != settings.WeekStart ||
                    _lastDayStart != settings.DayStart ||
                    _lastDayEnd != settings.DayEnd ||
                    _lastHourHeight != settings.HourHeight;

                var countChanged = workspace.CountInCalendarDays != settings.CountInCalendarDays;

                _weekStart = settings.WeekStart;

                // 数え方を渡すとワークスペースが DataChanged を上げる。引き直しは
                // 下で1回にまとめるので、ここでは受けない（組み直しの中でも引き直す）
                _holdingDataRefresh = true;
                try
                {
                    workspace.CountInCalendarDays = settings.CountInCalendarDays;
                }
                finally
                {
                    _holdingDataRefresh = false;
                }

                if (layoutChanged)
                {
                    _lastDayStart = settings.DayStart;
                    _lastDayEnd = settings.DayEnd;
                    _lastHourHeight = settings.HourHeight;
                    RebuildViews();
                }
                else if (countChanged)
                {
                    // 暦日／実働日の数え方だけが変わった。ビューを作り直さなくても、
                    // 出している中身を引き直せば期限の表記に反映できる
                    RefreshViews();
                }

                // 配信元が決まる・消えると、「配信元から取り込む」が押せるかどうかが変わる。
                // RelayCommand は CommandManager に乗っていないので、自分で知らせる
                FetchWorkingDayFeedCommand?.RaiseCanExecuteChanged();

                // 右パネルの月カレンダーの畳み・開きは設定に持つ。設定側から開かれた
                // ときも、溜めてあった引き直しを済ませる
                CatchUpPaneMonth();
            };

            CurrentView = settings.StartupView;

            // 配信元が決まっていれば、1日1回だけ取りに行く。日付をまたいだあとも
            // 同じことをするので、判断は1か所（FetchFeedIfDue）に寄せてある。
            // 通信は別スレッドで始まるので、ここで画面のスレッドは止まらない
            StartupTrace.Measure("実働日の配信の取得(開始)", () => FetchFeedIfDue());
        }

        PreviousCommand = new RelayCommand(GoToPrevious);
        NextCommand = new RelayCommand(GoToNext);
        TodayCommand = new RelayCommand(GoToToday);
        ToggleSidePanelCommand = new RelayCommand(() => IsSidePanelOpen = !IsSidePanelOpen);
        ToggleMainViewCommand = new RelayCommand(() => IsMainViewOpen = !IsMainViewOpen);
        ToggleDetailPaneCommand = new RelayCommand(() => IsDetailPaneOpen = !IsDetailPaneOpen);
        PaneMonthPreviousCommand = new RelayCommand(() => PaneMonthGoTo(PaneMonth.Month.AddMonths(-1)));
        PaneMonthNextCommand = new RelayCommand(() => PaneMonthGoTo(PaneMonth.Month.AddMonths(1)));
        ShowShortcutsCommand = new RelayCommand(() => _editors.ShowShortcuts());
        QuitCommand = new RelayCommand(() => QuitRequested?.Invoke(this, EventArgs.Empty));
        DismissStatusCommand = new RelayCommand(ClearStatusMessage);

        // 初回案内（項目7）。見せるのは2行の案内と「閉じる」だけ。
        // 「試す」でいきなり画面の出しかたを変えることはしない（勝手に窓が端へ寄るのは驚く）
        DismissOnboardingCommand = new RelayCommand(DismissOnboarding);
        Shell.Announced += (_, message) => StatusMessage = message;
        Shell.PropertyChanged += (_, args) =>
        {
            // ウィンドウ側から FitTo を呼んでいるが、取りこぼすと詰め方が
            // 古いまま残る。幅が変わったことはここでも受けておく
            if (args.PropertyName == nameof(ShellViewModel.LayoutWidth)) FitTo(Shell.LayoutWidth);
        };

        // 居かたが変わったら、そのときに出していたパネルの組へ入れ替える
        Shell.ModeChanged += (_, mode) =>
        {
            var atEdge = mode != ShellMode.Window;

            if (atEdge == _atEdge) return;

            SavePanes();
            _atEdge = atEdge;
            LoadPanes();
        };

        _atEdge = Shell.Mode != ShellMode.Window;
        StartupTrace.Measure("LoadPanes", LoadPanes);

        OpenSearchCommand = new RelayCommand(() =>
        {
            _searchOpen = true;
            Raise(nameof(ShowsSearchBox), nameof(UsesCompactSearch));
        });
        UndoCommand = new RelayCommand(Undo, () => _workspace.Undo.CanUndo);
        RedoCommand = new RelayCommand(Redo, () => _workspace.Undo.CanRedo);
        SelectDateCommand = new RelayCommand<DateOnly?>(date => { if (date is { } d) SelectedDate = d; });
        SwitchViewCommand = new RelayCommand<object?>(view =>
        {
            // XAML からは名前（文字列）で渡ってくる
            if (view is CalendarView chosen) CurrentView = chosen;
            else if (view is string name && Enum.TryParse<CalendarView>(name, out var parsed)) CurrentView = parsed;
        });
        ShowMonthOfCommand = new RelayCommand<DateOnly?>(date => ShowOn(date, CalendarView.Month));
        ShowDayOfCommand = new RelayCommand<DateOnly?>(date => ShowOn(date, CalendarView.Day));
        ZoomInCommand = new RelayCommand(() => Zoom(1));
        ZoomOutCommand = new RelayCommand(() => Zoom(-1));

        // ミニ月暦は既定で中央に追従する（項目9）。ここから自分で送ったときだけ離す
        MiniPreviousCommand = new RelayCommand(() =>
        {
            _miniFollowsCenter = false;
            MiniCalendar.GoToPreviousMonth();
        });
        MiniNextCommand = new RelayCommand(() =>
        {
            _miniFollowsCenter = false;
            MiniCalendar.GoToNextMonth();
        });

        AddEventCommand = new RelayCommand(AddEvent);
        AddEventOnCommand = new RelayCommand<DateOnly?>(date =>
        {
            // その日をダブルクリックして足すので、選択も移す
            if (date is { } d) SelectedDate = d;
            AddEvent();
        });
        AddTaskCommand = new RelayCommand(AddTask);
        EditEventCommand = new RelayCommand<DayEventViewModel?>(EditEvent);
        EditChipCommand = new RelayCommand<EventChipViewModel?>(chip => EditEventBy(chip?.Id));
        DeleteChipCommand = new RelayCommand<EventChipViewModel?>(chip => DeleteEventBy(chip?.Id));
        EditTaskChipCommand = new RelayCommand<ScheduledTask?>(task => EditTaskBy(task?.Id));
        DeleteTaskChipCommand = new RelayCommand<ScheduledTask?>(task => DeleteTaskBy(task?.Id));
        ToggleTaskChipDoneCommand = new RelayCommand<ScheduledTask?>(ToggleTaskChipDone);
        OpenEventLinkCommand = new RelayCommand<string?>(OpenLink);
        OpenEventAttachmentCommand = new RelayCommand<EventAttachment?>(OpenEventAttachment);
        OpenTaskLinkCommand = new RelayCommand<string?>(OpenLink);
        OpenTaskAttachmentCommand = new RelayCommand<TaskAttachment?>(attachment => _ = OpenTaskAttachmentSafelyAsync(attachment));
        EditBlockCommand = new RelayCommand<TimeBlockViewModel?>(block => EditEventBy(block?.Id));
        EditMilestoneCommand = new RelayCommand<MilestoneViewModel?>(m => EditEventBy(m?.Id));
        DeleteMilestoneCommand = new RelayCommand<MilestoneViewModel?>(m => DeleteEventBy(m?.Id));
        DeleteBlockCommand = new RelayCommand<TimeBlockViewModel?>(block => DeleteEventBy(block?.Id));
        DeleteEventCommand = new RelayCommand<DayEventViewModel?>(DeleteEvent);
        EditTaskCommand = new RelayCommand<TaskListItemViewModel?>(EditTask);
        DeleteTaskCommand = new RelayCommand<TaskListItemViewModel?>(DeleteTask);
        ToggleTaskDoneCommand = new RelayCommand<TaskListItemViewModel?>(ToggleTaskDone);
        MoveTaskUpCommand = new RelayCommand<TaskListItemViewModel?>(
            t => MoveTaskInGroup(t, up: true), t => CanMoveTaskInGroup(t, up: true));
        MoveTaskDownCommand = new RelayCommand<TaskListItemViewModel?>(
            t => MoveTaskInGroup(t, up: false), t => CanMoveTaskInGroup(t, up: false));

        // 右クリックメニューの項目（複製・移す・コピー・期限・日付のメニュー）
        InitializeMenuCommands();

        // 実働日計算の画面はこのあとのフェーズで作る。それまでは押せないことで示す
        OpenWorkingDayCalculatorCommand = new RelayCommand(ShowWorkdayCalculator);

        // 設定を持たない組み立て方（テストなど）では開けない。
        //
        // sync 以降は、⚙メニューから設定画面へ移した項目の配線。このコマンド自体は
        // ここで一度だけ作るが、中のラムダはボタンを押した時点（＝コンストラクタを
        // 抜けたあと）に評価されるので、まだ代入していないプロパティ（Sync や
        // 下の各コマンド）を先に参照しても構わない
        OpenSettingsCommand = new RelayCommand(
            () => OpenSettings(_lastSettingsCategory),
            () => _settings is not null);

        AddCalendarCommand = new RelayCommand(() => AddSource(isTaskList: false));
        AddTaskListCommand = new RelayCommand(() => AddSource(isTaskList: true));
        EditSourceCommand = new RelayCommand<SourceListItemViewModel?>(EditSource);
        DeleteSourceCommand = new RelayCommand<SourceListItemViewModel?>(DeleteSource, CanDeleteSource);

        QuickCommand = new RelayCommand(CommitQuick, () => CanCommitQuick);

        // 読み取り専用と「Google から外れた」ものは入れ先にできない（メニューも押せなくする）
        SetDefaultCalendarCommand = new RelayCommand<SourceListItemViewModel?>(item =>
        {
            SourceLists.SetDefaultCalendar(item);
            if (item is not null) StatusMessage = $"新しい予定は「{item.Name}」に入ります";
        }, item => item is { CanReceive: true });

        SetDefaultTaskListCommand = new RelayCommand<SourceListItemViewModel?>(item =>
        {
            SourceLists.SetDefaultTaskList(item);
            if (item is not null) StatusMessage = $"新しいタスクは「{item.Name}」に入ります";
        }, item => item is { CanReceive: true });

        RemoveDuplicatesCommand = new RelayCommand(RemoveDuplicates);

        FetchWorkingDayFeedCommand = new AsyncRelayCommand(
            () => FetchFeedAsync(quiet: false),
            () => _settings is { FeedUrl.Length: > 0 },
            ex => ReportFailure($"配信元から取り込めませんでした（{(ex is SqliteException ? FailureReason(ex) : FeedFetchPolicy.Describe(ex))}）"));

        ExportWorkingDayFeedCommand = new RelayCommand(ExportFeed);

        BackupCommand = new RelayCommand(Backup);
        RestoreCommand = new RelayCommand(Restore, () => RestoreBackup is not null);

        ImportWorkingDaysCommand = new RelayCommand(ImportWorkingDays);
        ImportLegacyBackupCommand = new RelayCommand(ImportLegacyBackup);
        ImportGoogleClientCommand = new RelayCommand(ImportGoogleClient, () => _googleClient is not null);

        CheckForUpdateCommand = new AsyncRelayCommand(
            () => CheckForUpdate?.Invoke() ?? Task.CompletedTask,
            () => CheckForUpdate is not null,
            ex => ReportFailure($"更新を確かめられませんでした（{ex.Message}）"));

        Sync = StartupTrace.Measure("SyncViewModel", () => new SyncViewModel(google));

        // 同期の状態に追従する。RelayCommand は CommandManager に乗っていないので自分で知らせる
        SyncButtonCommand = new RelayCommand(OnSyncButton, CanSyncButton);
        Sync.SyncNowCommand.CanExecuteChanged += (_, _) => SyncButtonCommand.RaiseCanExecuteChanged();

        // 同期で中身が変わる。所属カレンダーも増えるので一覧ごと引き直す。
        //
        // ただし取り込み・送信・削除・作成・移動・カレンダー一覧の変化がすべて0
        // （SyncReport.HasChanges が false）なら、この重い作り直しを省く。
        // LastReport が無いとき（切断時など、データを触っていない呼び出し）は
        // これまでどおり必ず走らせる。判断に自信が持てない経路は省かない側に倒す
        Sync.Synced += (_, _) =>
        {
            // 同期で起きたことの知らせ（繰り返しの次の回を作った、など）は、警告にせず、ステータスで一度だけ伝える
            AnnounceSyncNotes(Sync.LastReport);

            if (Sync.LastReport is { HasChanges: false, MayHaveWritten: false }) return;

            ReloadAfterSync();
        };

        // 中止・失敗で止まったときも、止まるまでに書き込んでいたかもしれない（同期は別の
        // 接続で書くので、画面は自分では気づけない）。書いた可能性があれば読み直す
        Sync.InterruptedAfterWrites += (_, _) => ReloadAfterSync();

        // 右上の表示は Sync が持つ。こちらは伝えるだけ
        Sync.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(SyncViewModel.StatusText) or nameof(SyncViewModel.State)
                or nameof(SyncViewModel.DetailText))
            {
                Raise(nameof(SyncStatusText), nameof(IsSynced));
                SyncButtonCommand.RaiseCanExecuteChanged();
            }
        };

        // 中止ボタンで止めたときだけ、下のステータス行に断りを出す（項目8）。
        // 失敗ではないので、Sync 側の赤い表示（StatusText）は使わない
        Sync.Cancelled += (_, _) => StatusMessage = "同期を中止しました";
        Sync.ConnectCancelled += (_, _) => StatusMessage = "Google への接続を中止しました";

        SourceLists.SaveFailed += (_, ex) => ReportSaveFailure(ex);

        // 切ったが、Google 側の許可の取り消しは届かなかった。向こうに許可が残るので、
        // 手で外す場所を案内する（切断そのものは成功している）
        Sync.RevocationNotDelivered += (_, _) =>
        {
            StatusMessage = "Google との接続を切りました（Google 側の許可は残っています）";
            _files.ShowReport("Google との接続を切りました", SyncViewModel.RevocationNotDeliveredMessage);
        };

        _workspace.Undo.Changed += (_, _) => RaiseUndoState();
        _workspace.DataChanged += (_, _) =>
        {
            if (!_holdingDataRefresh) RefreshAfterDataChanged();
        };

        // 左パネルのチェックを外したら、月ビューと右ペインからも消す
        //
        // 右パネルの月カレンダーも同じ絞り込みを見る。年・一覧も見るので、出していない
        // ときは印だけ付けて、切り替えたときに引き直す
        SourceLists.VisibilityChanged += (_, _) =>
        {
            SelectedDay.Refresh();
            RefreshPaneMonth();
            MarkCenterViewsStale();
            RefreshVisibleCenterView();
        };
    }

    // ------------------------------------------------------------------
    // 子のビュー
    // ------------------------------------------------------------------

    /// <summary>月ビュー。</summary>
    public MonthViewModel Month { get; private set; }

    /// <summary>
    /// 右パネルの月カレンダー（折りたためる。旧スリムパネルのひと月）。
    /// <para>中央とは別に持つ。中央が週や日を出していても、こちらは月のまま。</para>
    /// </summary>
    public MonthViewModel PaneMonth { get; private set; }

    /// <summary>右パネルの月カレンダーの見出し。「2026」。</summary>
    public string PaneTitleYear =>
        PaneMonth.Month.ToString("yyyy", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>右パネルの月カレンダーの見出し。「9月」。</summary>
    public string PaneTitleMonth =>
        PaneMonth.Month.ToString("M月", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>右ペイン（選択日）。</summary>
    public SelectedDayViewModel SelectedDay { get; }

    /// <summary>週ビュー。</summary>
    public WeekViewModel Week { get; private set; }

    /// <summary>日ビュー。</summary>
    public DayViewModel Day { get; private set; }

    /// <summary>
    /// 画面での居かた（ウィンドウ／オーバーレイ／ドック）。
    /// <para>実際に画面へ効かせるのはアプリ側。ここが持つのは「どうしたいか」だけ。</para>
    /// </summary>
    public ShellViewModel Shell { get; }

    /// <summary>
    /// 年ビュー（ストリップ／カレンダー）。年度単位。
    /// <para>
    /// 年は12か月ぶんを組み立てる重いビューなので、起動時には作らない。初めて
    /// <see cref="CurrentView"/> を <see cref="CalendarView.Year"/> にしたとき、
    /// このプロパティを初めて読んだ時点で組み立てる（項目B-4）。以後は使い回す。
    /// </para>
    /// </summary>
    public YearViewModel Year => _year ??= CreateYear();

    private YearViewModel? _year;

    /// <summary>
    /// 画面（<c>YearView</c>）へ渡す年ビュー。<b>表示するまで null</b>。
    /// <para>
    /// 画面の <c>DataContext</c> を <see cref="Year"/> に結ぶと、<c>Visibility</c> が
    /// Collapsed でもバインディングが起動時に評価され、遅延にしたはずの年ビュー
    /// （12か月ぶんを組み立てる）がその場で作られてしまう。こちらは、年ビューを出している
    /// ときか、一度作ったあとだけ実体を返す。切り替えで出す番になったとき
    /// （<see cref="CurrentView"/>）に作られ、通知される。
    /// </para>
    /// </summary>
    public YearViewModel? YearForView => _year is not null || _currentView == CalendarView.Year ? Year : null;

    /// <summary>
    /// 一覧ビュー。予定のない日は畳んで流す。
    /// <para><see cref="Year"/> と同じ理由で、初めて表示されたときに組み立てる。</para>
    /// </summary>
    public AgendaViewModel Agenda => _agenda ??= CreateAgenda();

    private AgendaViewModel? _agenda;

    /// <summary>
    /// 画面（<c>AgendaView</c>）へ渡す一覧ビュー。<b>表示するまで null</b>。
    /// <para><see cref="YearForView"/> と同じ理由。一覧は数年ぶんを組み立てる。</para>
    /// </summary>
    public AgendaViewModel? AgendaForView => _agenda is not null || _currentView == CalendarView.Agenda ? Agenda : null;

    /// <summary>左パネルのミニ月暦。中央とは独立して月を送れる。</summary>
    public MiniCalendarViewModel MiniCalendar { get; private set; }

    /// <summary>左パネルのカレンダー一覧とタスクリスト一覧。</summary>
    public SourceListsViewModel SourceLists { get; }

    /// <summary>右上の同期表示と、その操作。</summary>
    public SyncViewModel Sync { get; }

    /// <summary>
    /// 新しい版を確かめる。
    /// <para>
    /// 中身は Windows 側の仕事（実行ファイルの入れ替え）なので、ここでは呼び口だけ持つ。
    /// 入っていなければメニューを押せなくする。
    /// </para>
    /// </summary>
    public Func<Task>? CheckForUpdate
    {
        get => _checkForUpdate;
        set
        {
            _checkForUpdate = value;

            // 後から入る（アプリ側が配線する）ので、メニューの押せる状態を知らせ直す
            CheckForUpdateCommand?.RaiseCanExecuteChanged();
        }
    }

    private Func<Task>? _checkForUpdate;

/// <summary>管理者の更新の設定を読む。App が入れる。</summary>
    public Func<Update.UpdatePolicy?>? LoadUpdatePolicy { get; set; }

    /// <summary>ログのあるフォルダを開く。App が入れる。</summary>
    public Action? OpenLogFolder { get; set; }

    private string? _updateBanner;

    /// <summary>画面の上の帯に出す「新しい版 x.y.z があります」。無ければ null。</summary>
    public string? UpdateBanner
    {
        get => _updateBanner;
        set
        {
            if (_updateBanner == value) return;

            _updateBanner = value;
            Raise(nameof(UpdateBanner));
        }
    }

    /// <summary>クイック入力に打ちかけがあるか。更新の再起動で消えるので、先に確かめる。</summary>
    public bool HasQuickDraft => !string.IsNullOrWhiteSpace(_quickText);

    // ------------------------------------------------------------------
    // 状態
    // ------------------------------------------------------------------

    /// <summary>
    /// 本体に出しているビュー。
    /// <para>
    /// 月・週・日・年・一覧の5つ（要件書 5.1）。<b>半期ビューは設けない。</b>
    /// 上期・下期は年ビューのストリップで行のグルーピングとして示す。
    /// </para>
    /// </summary>
    public CalendarView CurrentView
    {
        get => _currentView;
        set
        {
            if (!Set(ref _currentView, value)) return;

            // 先に日を合わせる。年ビューは年度が変われば自分で組み直すので、
            // 順序を逆にすると同じ組み立てを2回やることになる
            FocusOn(SelectedDate);

            // 出す番になった。まだ溜まっていれば、ここで済ませる
            RefreshVisibleCenterView();

            Raise(nameof(IsMonthView), nameof(IsWeekView), nameof(IsDayView),
                nameof(IsYearView), nameof(IsAgendaView), nameof(ShowsMonthHeader),
                nameof(PreviousToolTip), nameof(NextToolTip));

            // 出す番になった年・一覧の実体を画面へ渡す（それまでは null を渡している）
            Raise(nameof(YearForView), nameof(AgendaForView));
            RaiseHeader();
        }
    }

    /// <summary>中央に出すビューの出し分け。</summary>
    public bool IsMonthView => _currentView == CalendarView.Month;

    public bool IsWeekView => _currentView == CalendarView.Week;

    public bool IsDayView => _currentView == CalendarView.Day;

    public bool IsYearView => _currentView == CalendarView.Year;

    public bool IsAgendaView => _currentView == CalendarView.Agenda;

    /// <summary>
    /// ツールバーの「◀ ▶」で年月を送るビューか。
    /// <para>一覧は期間を流すので、見出しの年月と食い違わないよう別に扱う。</para>
    /// </summary>
    public bool ShowsMonthHeader => _currentView is not CalendarView.Year;

    /// <summary>左サイドパネルを開いているか。終了時に保存して次回復元する。</summary>
    public bool IsSidePanelOpen
    {
        get => _isSidePanelOpen;
        set
        {
            if (!Set(ref _isSidePanelOpen, value)) return;

            EnsureSomethingShows(nameof(IsSidePanelOpen));
            SavePanes();
            Raise(nameof(ShowsCalendarTools), nameof(ShowsViewSwitcher),
                nameof(ShowsDayNav), nameof(ShowsToolbarDate), nameof(ShowsToolbarNav),
                nameof(PreviousToolTip), nameof(NextToolTip));
        }
    }

    // ------------------------------------------------------------------
    // 初回だけの案内（項目7）
    // ------------------------------------------------------------------

    /// <summary>
    /// 初回起動の案内を出すか。
    /// <para>
    /// ステータス行の帯（項目1）を流用して出す。既読になったら二度と出さない。
    /// </para>
    /// </summary>
    public bool ShowsOnboarding => _showsOnboarding;

    /// <summary>
    /// ステータス行の帯そのものを出すか。
    /// <para>通常の操作結果（<see cref="StatusMessage"/>）と、初回案内のどちらかがあれば出す。</para>
    /// </summary>
    public bool ShowsStatusPill => StatusMessage is not null || _showsOnboarding;

    /// <summary>案内の「閉じる」。</summary>
    public RelayCommand DismissOnboardingCommand { get; private set; } = null!;

    private void DismissOnboarding()
    {
        if (!_showsOnboarding) return;

        _showsOnboarding = false;

        // 既読の印を書けなくても、案内は閉じる（次の起動でもう一度出るだけ）
        RememberQuietly(() => _workspace.Settings.Set(OnboardingSeenKey, "1"));
        Raise(nameof(ShowsOnboarding), nameof(ShowsStatusPill));
    }

    /// <summary>右パネルの月カレンダーの月を前へ。中央とは別に送る。</summary>
    public RelayCommand PaneMonthPreviousCommand { get; private set; } = null!;

    /// <summary>右パネルの月カレンダーの月を次へ。</summary>
    public RelayCommand PaneMonthNextCommand { get; private set; } = null!;

    private void PaneMonthGoTo(DateOnly month)
    {
        PaneMonth.GoTo(month);
        Raise(nameof(PaneTitleYear), nameof(PaneTitleMonth));
    }

    /// <summary>
    /// 中央のカレンダーを出しているか。
    /// <para>
    /// 画面端に細く留めているときは、カレンダー本体を畳んで予定だけを見たいことがある。
    /// </para>
    /// </summary>
    public bool IsMainViewOpen
    {
        get => _isMainViewOpen;
        set
        {
            if (!Set(ref _isMainViewOpen, value)) return;

            EnsureSomethingShows(nameof(IsMainViewOpen));
            SavePanes();
            Raise(nameof(ShowsCalendarTools), nameof(ShowsViewSwitcher),
                nameof(ShowsDayNav), nameof(ShowsToolbarDate), nameof(ShowsToolbarNav),
                nameof(PreviousToolTip), nameof(NextToolTip));
            RaiseHeader();
        }
    }

    /// <summary>◀ のツールチップ。いま出しているビューの単位に合わせる（「前の月」「前の週」…）。</summary>
    public string PreviousToolTip => NavigationLabel("前の", _currentView, _isMainViewOpen);

    /// <summary>▶ のツールチップ。いま出しているビューの単位に合わせる（「次の月」「次の週」…）。</summary>
    public string NextToolTip => NavigationLabel("次の", _currentView, _isMainViewOpen);

    /// <summary>
    /// ◀ ▶ が何を送るか。<see cref="GoToPrevious"/> と同じ決まりで、中央を畳んでいれば日、
    /// 週・日・年はその単位、月と一覧（一覧は月ごとに送る）は月。
    /// </summary>
    /// <param name="prefix">「前の」「次の」。</param>
    /// <param name="view">出しているビュー。</param>
    /// <param name="mainViewOpen">中央のカレンダーを出しているか。</param>
    public static string NavigationLabel(string prefix, CalendarView view, bool mainViewOpen)
    {
        if (!mainViewOpen) return prefix + "日";

        return prefix + view switch
        {
            CalendarView.Week => "週",
            CalendarView.Day => "日",
            CalendarView.Year => "年度",
            _ => "月",
        };
    }

    /// <summary>
    /// 右パネルを出しているか。
    /// <para>
    /// 選んだ日の予定・タスクに加え、ひと月の並び（折りたためる月カレンダー）も
    /// 持つ（旧スリムパネルを統合）。中央を畳んでいるときは、この右パネルが
    /// 唯一のカレンダー表示になる。
    /// </para>
    /// </summary>
    public bool IsDetailPaneOpen
    {
        get => _isDetailPaneOpen;
        set
        {
            if (!Set(ref _isDetailPaneOpen, value)) return;

            EnsureSomethingShows(nameof(IsDetailPaneOpen));
            CatchUpPaneMonth();
            SavePanes();
            Raise(nameof(ShowsCalendarTools), nameof(ShowsViewSwitcher),
                nameof(ShowsDayNav), nameof(ShowsToolbarDate), nameof(ShowsToolbarNav),
                nameof(PreviousToolTip), nameof(NextToolTip));
        }
    }

    /// <summary>
    /// ツールバーにカレンダーの操作を出すか。
    /// <para>
    /// 中央を畳んでいるとき、ビューの切り替えや「◀ ▶」は効かせどころが無い。
    /// 出したままだと、押しても何も起きないボタンが並ぶ。
    /// </para>
    /// </summary>
    public bool ShowsCalendarTools => _isMainViewOpen;

    /// <summary>
    /// ツールバーに年月の見出しを出すか。
    /// <para>
    /// <b>決めるのは中央を出しているかどうか。</b>中央を畳んでいるなら、見ているのは
    /// 選んだ1日で、年月の見出しは右ペインの日付欄やミニ月暦と同じことを二度言う。
    /// </para>
    /// </summary>
    public bool ShowsToolbarDate => _isMainViewOpen;

    /// <summary>
    /// 日送りを右パネルの日付欄に置くか。
    /// <para>
    /// 送りは日付のすぐ隣にあるほうが近い。ただし置けるのは日付欄があるとき、
    /// つまり右パネルを出しているときだけ。
    /// </para>
    /// <para>
    /// <see cref="PreviousCommand"/>／<see cref="NextCommand"/> は、中央のカレンダーを
    /// 出しているとき（<c>_isMainViewOpen</c>）はそのビューの単位（月・週など）を送る
    /// （<see cref="GoToPrevious"/>）。中央を畳んでいるときだけ選んだ日を1日ずつ動かすので、
    /// ここも中央が畳まれているときだけ出す。中央も出ている状態でここに矢印があると、
    /// 押したときに「日が進む」のではなく中央のビューが送られてしまい、日送りとして
    /// 機能しない。
    /// </para>
    /// <para>
    /// 右パネルは1つだけ（旧スリムパネルを統合済み）なので、条件も1つで足りる。
    /// </para>
    /// </summary>
    public bool ShowsDayNav => !_isMainViewOpen && _isDetailPaneOpen;

    /// <summary>
    /// ツールバーに「◀ ▶」を置くか。
    /// <para>
    /// 日付欄へ移したとき（<see cref="ShowsDayNav"/>）は置かない。同じものが
    /// 2か所にあると、どちらが効くのか迷う。
    /// </para>
    /// </summary>
    public bool ShowsToolbarNav => !ShowsDayNav;

    // ------------------------------------------------------------------
    // 幅に合わせた詰め方
    //
    // 細い帯として使うので、入りきらないものは順に落とす。何を残すかは
    // 使う人に決めてもらった。残すのは、年月の見出し・「◀ ▶」・今日・
    // 検索（虫めがねに畳む）・≡、そして戻り口になるピンと▥と設定。
    // ------------------------------------------------------------------

    /// <summary>実働・残りのバッジを出す下限。同じ数字は右ペインの日付欄にも出る。</summary>
    /// <remarks>
    /// 下限はどれも「ちょうど収まる幅」ではなく、<b>少し余らせた幅</b>にしてある。
    /// 以前はぴったりに置いていたので、下限のすぐ上では左の列（年月・◀▶・今日・
    /// ビュー切替・バッジ）が右の列（検索・同期・📌・出しかた・パネル・⚙）に
    /// 突き当たり、「日」や検索の枠が切れた姿で止まっていた。実機で 1011px の
    /// ときにバッジと検索欄が隙間なく接していたのがその状態。
    /// </remarks>
    public const double WorkdayBadgeFloor = 1040;

    /// <summary>同期の状態（●同期済み）を出す下限。</summary>
    public const double SyncStatusFloor = 920;

    /// <summary>検索の入力欄をそのまま出す下限。これを切ると虫めがねのボタンに畳む。</summary>
    public const double SearchBoxFloor = 860;

    /// <summary>ビュー切り替え（一覧・年・月・週・日）を出す下限。</summary>
    public const double ViewSwitcherFloor = 740;

    /// <summary>「今日」を出す下限。ここまで細いと、置く場所が無い。</summary>
    public const double TodayButtonFloor = 380;

    /// <summary>
    /// 右列（🔍・▥・⚙）を「…」1個に畳む下限（項目5）。
    /// <para>
    /// 右列は常に約124px を確保する作りで、これを切ると「◀ ▶」や「今日」が
    /// 真っ先に押し出されて消える。畳んで戻り口を1つに集約する。
    /// </para>
    /// <para>
    /// 📌（ピン留め）と、出しかた（ウィンドウ⇔スライドの切り替え）は畳み込みの
    /// 対象から外し、常に残す（項目4）。帯として細く使っているときこそ
    /// 「ウィンドウに戻したい」のに、その手段が「…」の中に隠れていたため。
    /// これで、いちばん狭い状態でも右側に常駐するボタンが1つ（📌のみ、28px）
    /// から2つ（📌＋出しかた、約56px）に増える。ボタン1つぶん（28px＋
    /// 余白2px）押し出される計算になるので、その差し引きだけ下限を上げて
    /// 「◀ ▶」「今日」が押し出される余裕を元どおりに保つ。
    /// </para>
    /// <para>
    /// 項目6で📌と出しかたを沈んだ面（SunkenBrush）の枠に囲んでひとまとめにした
    /// ぶん、内側の余白と間隔で数px分だけさらに幅を取る（Padding 2px×2＋
    /// ボタン間 1px）。ボタンそのものの大きさは変わらないので、実機での
    /// 見え方の差は小さいはずだが、余裕を持たせて10px引き上げてある
    /// </para>
    /// </summary>
    public const double OverflowFloor = 360;

    /// <summary>
    /// 右パネルで、月カレンダーに割く高さの割合（旧スリムパネルのもの）。
    /// <para>仕切りをつまんで変えたぶんを覚える。</para>
    /// </summary>
    public double PaneCalendarShare
    {
        get => _settings?.PaneCalendarShare ?? AppSettings.DefaultPaneShare;
        set
        {
            if (_settings is not { } settings) return;

            settings.PaneCalendarShare = value;
        }
    }

    /// <summary>
    /// <see cref="PaneCalendarShare"/> をつまんで変え、控えたことがあるか（項目5）。
    /// <para>
    /// まだ無いなら（初回起動など）<c>SidebarLayout</c> はこの固定割合を使わず、
    /// 月カレンダーの中身が要る高さ（<c>Height="Auto"</c>）に任せる。つまんで
    /// 変えた時点で以後はここに載る割合を使う。
    /// </para>
    /// </summary>
    public bool HasPaneCalendarShare => _settings?.HasPaneCalendarShare ?? false;

    /// <summary>
    /// 右パネルの月カレンダーを畳んでいるか（項目2、統合後は右パネルのもの）。
    /// <para>
    /// 設定を持たない組み立て方（テストなど）では常に false（畳んでいない）。
    /// 畳み・開きは <c>SidebarLayout.xaml.cs</c> の <c>OnMonthHeaderClicked</c> から
    /// 呼ばれ、ここで <c>AppSettings</c> へ控えて次回も引き継ぐ。実際の既定
    /// （畳んだ状態）は <see cref="AppSettings.IsPaneCalendarCollapsed"/> 側が持つ。
    /// </para>
    /// </summary>
    public bool IsPaneCalendarCollapsed
    {
        get => _settings?.IsPaneCalendarCollapsed ?? false;
        set
        {
            if (_settings is not { } settings) return;
            if (settings.IsPaneCalendarCollapsed == value) return;

            settings.IsPaneCalendarCollapsed = value;
            CatchUpPaneMonth();
            Raise(nameof(IsPaneCalendarCollapsed));
        }
    }

    /// <summary>
    /// 中央のカレンダーの下げ止まり。
    /// <para>帯として使うときはここまで詰める。月ビューの7列がぎりぎり読める幅。</para>
    /// </summary>
    public const double MinMainViewWidth = 260;

    /// <summary>ツールバーの詰め方を決める幅。ウィンドウの見た目の幅。</summary>
    private double Room => Shell.LayoutWidth;

    /// <summary>まだ幅が分からない（起動直後など）。そのときは出したままにする。</summary>
    private bool RoomUnknown => double.IsNaN(Room) || Room <= 0;

    public bool ShowsWorkdayBadges => RoomUnknown || Room >= WorkdayBadgeFloor;

    public bool ShowsSyncStatus => RoomUnknown || Room >= SyncStatusFloor;

    /// <summary>検索を虫めがねのボタンに畳むか。押すと入力欄が開く。</summary>
    public bool UsesCompactSearch => !RoomUnknown && Room < SearchBoxFloor;

    /// <summary>
    /// 検索の入力欄を出すか。
    /// <para>
    /// 畳んでいるあいだは虫めがねのボタンだけを置き、押されたら入力欄を開く。
    /// 細い帯では他のものを押しのけて出るが、探しているあいだだけのこと。
    /// </para>
    /// </summary>
    public bool ShowsSearchBox => !UsesCompactSearch || _searchOpen;

    private bool _searchOpen;

    /// <summary>虫めがねを押したとき。入力欄を開く。</summary>
    public RelayCommand OpenSearchCommand { get; private set; } = null!;

    /// <summary>
    /// 畳んだ虫めがねのボタンを出すか（項目5）。
    /// <para>さらに狭く「…」に畳むときは、検索もそちらへ集約するのでここには出さない。</para>
    /// </summary>
    public bool ShowsCompactSearchIcon => UsesCompactSearch && !UsesOverflowMenu;

    public bool ShowsViewSwitcher => ShowsCalendarTools && (RoomUnknown || Room >= ViewSwitcherFloor);

    /// <summary>
    /// 右列を「…」1個に畳むか（項目5）。
    /// <para>畳んだときも 📌 だけは戻り口として別に出し続ける。</para>
    /// </summary>
    public bool UsesOverflowMenu => !RoomUnknown && Room < OverflowFloor;

    /// <summary>
    /// 「今日」をアイコンだけに畳むか。
    /// <para>
    /// 帯として細く使う場面ほど「今日へ戻る」が要るので、幅が無くても消さない
    /// （項目10）。消す代わりに、380px を切ったらアイコンだけの姿にする。
    /// </para>
    /// </summary>
    public bool UsesCompactTodayButton => !RoomUnknown && Room < TodayButtonFloor;

    /// <summary>年月の見出しに取っておく幅。細いときは詰める。</summary>
    public double TitleRoom => UsesCompactTodayButton ? 44 : 118;

    /// <summary>
    /// 幅に合わせてツールバーの中身を詰める。
    /// <para>
    /// <b>パネルは勝手に畳まない。</b>狭いからと消していたが、出しておきたくて
    /// 出しているものが幅の都合で消えるのは筋が悪い。入りきらないぶんは切れる
    /// だけにして、何を出すかは手で決めてもらう。
    /// </para>
    /// </summary>
    public void FitTo(double width)
    {
        Raise(nameof(ShowsWorkdayBadges), nameof(ShowsSyncStatus), nameof(UsesCompactSearch),
            nameof(ShowsSearchBox), nameof(ShowsViewSwitcher), nameof(UsesCompactTodayButton),
            nameof(TitleRoom), nameof(UsesOverflowMenu), nameof(ShowsCompactSearchIcon));
    }

    // ------------------------------------------------------------------
    // 出しているパネルの組み合わせ
    //
    // ウィンドウのときと、画面端に寄せているときとで別に覚える。広い
    // ウィンドウでは3つとも出し、細い帯では予定だけ、という使い分けが
    // ふつうなので、行き来のたびに直すのは手間になる
    // ------------------------------------------------------------------

    /// <summary>どのパネルを出しているか。左・中央・右の3つ（旧スリムパネルは右に統合済み）。</summary>
    private readonly record struct PaneSet(bool Side, bool Main, bool Detail)
    {
        /// <summary>ウィンドウのときの既定。3ペインを開く。</summary>
        public static PaneSet Windowed { get; } = new(true, true, true);

        /// <summary>画面端に寄せたときの既定。細いので、選んだ日の予定だけ。</summary>
        public static PaneSet AtEdge { get; } = new(false, false, true);

        public override string ToString() => $"{Bit(Side)}{Bit(Main)}{Bit(Detail)}";

        private static char Bit(bool on) => on ? '1' : '0';

        /// <summary>
        /// 保存されている組を読む。
        /// <para>
        /// いまは3文字（左・中央・右）。<b>旧い4文字（左・中央・右・スリム）も
        /// 受け取れる。</b>4文字目（スリム）が <c>'1'</c>（旧スリムパネルを
        /// 出していた）なら、右パネルを開いた状態に畳み込む
        /// （<paramref name="migratedFromSlim"/> で呼び出し側へ伝える。呼び出し側は
        /// これを見て、月カレンダーの「畳んだ」既定も上書きし開いた状態にする。
        /// 旧スリム利用者から見て、出ていたものが消えないようにするため）。
        /// </para>
        /// </summary>
        public static PaneSet Parse(string? text, PaneSet fallback, out bool migratedFromSlim)
        {
            migratedFromSlim = false;

            if (text is { Length: 3 })
            {
                return new(text[0] == '1', text[1] == '1', text[2] == '1');
            }

            if (text is { Length: 4 })
            {
                migratedFromSlim = text[3] == '1';
                return new(text[0] == '1', text[1] == '1', text[2] == '1' || migratedFromSlim);
            }

            return fallback;
        }
    }

    /// <summary>いま画面端に寄せている（スライド・固定）か。組の切り替えに使う。</summary>
    private bool _atEdge;

    /// <summary>組を読み書きしている最中。そのあいだは控え直さない。</summary>
    private bool _swappingPanes;

    private PaneSet CurrentPanes() =>
        new(_isSidePanelOpen, _isMainViewOpen, _isDetailPaneOpen);

    /// <summary>いまの組を控える。</summary>
    private void SavePanes()
    {
        if (_settings is not { } settings || _swappingPanes) return;

        var text = CurrentPanes().ToString();

        if (_atEdge) settings.EdgePanes = text;
        else settings.WindowPanes = text;
    }

    /// <summary>
    /// 控えてある組に戻す。
    /// <para>
    /// 旧い4文字（スリムパネルを含む）が保存されていた場合、右パネルへ畳み込んだ
    /// うえで（<see cref="PaneSet.Parse"/>）、月カレンダーの畳んだ既定も上書きして
    /// 開いた状態にする。ウィンドウ用・端用のどちらの組が読み込まれたときも同じ
    /// 扱いにする（ここ1か所で両方をまかなう）。移行後は3文字で保存し直し、
    /// 次回からはもう移行を通らない。
    /// </para>
    /// </summary>
    private void LoadPanes()
    {
        var raw = _atEdge ? _settings?.EdgePanes : _settings?.WindowPanes;
        var fallback = _atEdge ? PaneSet.AtEdge : PaneSet.Windowed;
        var set = PaneSet.Parse(raw, fallback, out var migratedFromSlim);

        _swappingPanes = true;

        try
        {
            IsSidePanelOpen = set.Side;
            IsMainViewOpen = set.Main;
            IsDetailPaneOpen = set.Detail;
        }
        finally
        {
            _swappingPanes = false;
        }

        // 読み込んだ組が空っぽだったときだけ、ここで1つ戻す
        EnsureSomethingShows(nameof(IsMainViewOpen));

        if (migratedFromSlim)
        {
            // 旧スリム利用者は月カレンダーを出して使っていたはず。畳んだ既定
            // （AppSettings.IsPaneCalendarCollapsed の既定 true）を上書きする
            IsPaneCalendarCollapsed = false;

            // 3文字の新しい形へ保存し直す。次回からはここを通らない
            SavePanes();
        }
    }

    /// <summary>
    /// 3つとも畳もうとしたら、最後の1つは残す。
    /// <para>全部消すと、窓だけがそこにあって何もできなくなる。</para>
    /// </summary>
    private void EnsureSomethingShows(string justChanged)
    {
        // 組を入れ替えている最中は見ない。閉じてから開くので、途中で
        // 「3つとも畳んだ」状態を通る。そこで中央を戻すと、読み込んだ組に
        // 余計なパネルが混ざる
        if (_swappingPanes) return;

        if (_isSidePanelOpen || _isMainViewOpen || _isDetailPaneOpen) return;

        // いま閉じたものではなく、中央を戻す。何を見る画面なのかが分かる
        if (justChanged == nameof(IsMainViewOpen))
        {
            Set(ref _isDetailPaneOpen, true, nameof(IsDetailPaneOpen));
            CatchUpPaneMonth();
        }
        else
        {
            Set(ref _isMainViewOpen, true, nameof(IsMainViewOpen));

            // 見出しの年月は、中央を畳んでいるあいだ選んだ日の書式になっている。
            // セッターを通さずに戻すので、ここで知らせないと畳んだ書式のまま残る
            RaiseHeader();
        }
    }

    // ------------------------------------------------------------------
    // 3ペインの幅
    //
    // 両端は手で決めた幅のまま置く。ウィンドウを広げたぶんは中央が受け取る。
    // 左パネルの一覧も右ペインの予定も、幅が増えて嬉しいのは中央のほう
    // ------------------------------------------------------------------

    private const string SidePanelWidthKey = "ui.side_panel_width";
    private const string DetailPaneWidthKey = "ui.detail_pane_width";

    /// <summary>左パネルの幅の既定値。モックの .side と同じ。</summary>
    public const double DefaultSidePanelWidth = 216;

    /// <summary>右ペインの幅の既定値。モックの .detail と同じ。</summary>
    public const double DefaultDetailPaneWidth = 296;

    /// <summary>左パネルの幅の下限。これより狭いとカレンダー名が読めない。</summary>
    public const double MinSidePanelWidth = 160;

    /// <summary>左パネルの幅の上限。</summary>
    public const double MaxSidePanelWidth = 480;

    /// <summary>右ペインの幅の下限。</summary>
    public const double MinDetailPaneWidth = 200;

    /// <summary>右ペインの幅の上限。</summary>
    public const double MaxDetailPaneWidth = 640;

    /// <summary>左パネルの幅。手で変えた値をそのまま次回に持ち越す。</summary>
    public double SidePanelWidth
    {
        get => _sidePanelWidth;
        set => SetWidth(ref _sidePanelWidth, value, MinSidePanelWidth, MaxSidePanelWidth,
            SidePanelWidthKey, nameof(SidePanelWidth));
    }

    /// <summary>右ペインの幅。手で変えた値をそのまま次回に持ち越す。</summary>
    public double DetailPaneWidth
    {
        get => _detailPaneWidth;
        set => SetWidth(ref _detailPaneWidth, value, MinDetailPaneWidth, MaxDetailPaneWidth,
            DetailPaneWidthKey, nameof(DetailPaneWidth));
    }

    /// <summary>幅を収まる範囲に丸めてから覚える。範囲外の値が保存に残らないようにする。</summary>
    private void SetWidth(
        ref double field, double value, double min, double max, string key, string name)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return;

        var rounded = Math.Clamp(Math.Round(value), min, max);
        if (Math.Abs(rounded - field) < 0.5) return;

        field = rounded;

        // 幅の控えは見た目の記憶だけ。書けなくても、いまの幅のまま使える
        RememberQuietly(() => _workspace.Settings.Set(key, rounded.ToString(CultureInfo.InvariantCulture)));
        Raise(name);
    }

    // ------------------------------------------------------------------
    // 書き込みの失敗（ディスクがいっぱい・ほかのアプリが使っている）を、落ちずに伝える
    // ------------------------------------------------------------------

    /// <summary>
    /// 編集の入口を囲む。<see cref="SqliteException"/>（5秒待っても取れないロック、ディスクいっぱい）で
    /// アプリごと終わらせず、「保存できませんでした」を出して続ける。
    /// <para>
    /// <b>元に戻す履歴との整合</b>：履歴に積むのは <c>edit.Apply()</c> が成功したあと
    /// （<see cref="Kado.Presentation.Editing.UndoStack.Execute"/>）なので、失敗した編集は積まれない。
    /// 入口の先頭で受けるので、呼び出し側の「そのあと」の処理（入力欄を空にする、
    /// 選択日を動かす）も走らず、書けなかった入力は残る。
    /// </para>
    /// </summary>
    private void Guard(Action write)
    {
        try
        {
            write();
        }
        catch (SqliteException ex)
        {
            ReportSaveFailure(ex);
        }
    }

    /// <summary><see cref="Guard(Action)"/> の、結果を返す版。失敗したら <paramref name="failed"/> を返す。</summary>
    private T Guard<T>(Func<T> write, T failed)
    {
        try
        {
            return write();
        }
        catch (SqliteException ex)
        {
            ReportSaveFailure(ex);
            return failed;
        }
    }

    /// <summary>
    /// 見た目の記憶（幅・既読の印）を書く。失敗しても利用者に断りを出さない。
    /// <para>ドラッグで幅を変えるあいだ何度も呼ばれる。そのたびに割り込むほどの失敗ではない。</para>
    /// </summary>
    private static void RememberQuietly(Action write)
    {
        try
        {
            write();
        }
        catch (SqliteException)
        {
        }
    }

    /// <summary>設定を書けなかったことが、すでに断り書きで伝わっているか。1回の起動で1度だけ割り込む。</summary>
    private bool _settingsSaveFailureShown;

    private void OnSettingsSaveFailed(SqliteException exception)
    {
        var message = Kado.Data.SqliteFailure.DescribeSaveFailure(exception);

        ReportFailure(message);

        // 設定の変更は連続して起きる（スライダーなど）。何度も止めない
        if (_settingsSaveFailureShown) return;

        _settingsSaveFailureShown = true;
        _files.ShowReport("設定を保存できませんでした", message + "\n\n今の起動のあいだは変更が効きますが、次の起動には残りません。");
    }

    /// <summary>
    /// 失敗の理由を、利用者に出す文にする。<see cref="SqliteException"/> は型の分かる言い方にして、
    /// それ以外は例外が持っている文（こちらで書いた日本語や OS の説明）を使う。
    /// </summary>
    private static string FailureReason(Exception exception) =>
        exception is SqliteException sqlite ? Kado.Data.SqliteFailure.DescribeReason(sqlite) : exception.Message;

    /// <summary>
    /// 編集画面を出して、保存まで進める。書き込みに失敗したら、同じ入力のまま画面を出し直す。
    /// <para>
    /// 失敗のたびに画面を閉じると、打った内容が全部消える。書けない理由（ロック・ディスクいっぱい）は
    /// 少し待てば直ることが多いので、入力を残して保存し直せるようにする。画面で取り消せば抜ける。
    /// </para>
    /// </summary>
    /// <returns>保存したら true。画面を取り消したら false。</returns>
    private bool ShowUntilSaved(Func<bool> show, Action write)
    {
        while (true)
        {
            if (!show()) return false;

            try
            {
                write();
                return true;
            }
            catch (SqliteException ex)
            {
                ReportSaveFailure(ex);
            }
        }
    }

    private void ReportSaveFailure(SqliteException exception)
    {
        var message = Kado.Data.SqliteFailure.DescribeSaveFailure(exception);

        ReportFailure(message);
        _files.ShowReport("保存できませんでした", message);
    }

    /// <summary>保存されている幅を読む。読めなければ既定値。</summary>
    private double ReadWidth(string key, double fallback, double min, double max) =>
        double.TryParse(_workspace.Settings.Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var saved)
            ? Math.Clamp(saved, min, max)
            : fallback;

    /// <summary>今日。日付が変わったら差し替える。</summary>
    public DateOnly Today
    {
        get => _today;
        set
        {
            if (!Set(ref _today, value)) return;

            Month.Today = value;
            SelectedDay.Today = value;
            MiniCalendar.Today = value;
            Week.Today = value;
            Day.Today = value;

            // 右パネルの月カレンダーの「今日」の印。ここに入れ忘れると、日をまたいだあとも
            // 前日に印が付いたままになる
            PaneMonth.Today = value;

            // 年と一覧は「今日」を作るときに受け取ったきり持つので、もう作っているなら
            // 作り直す。まだなら、初めて出すときに新しい今日で組む
            if (_year is not null)
            {
                _year = CreateYear();
                Raise(nameof(Year), nameof(YearForView));
            }

            if (_agenda is not null)
            {
                _agenda = CreateAgenda();
                Raise(nameof(Agenda), nameof(AgendaForView));
            }

            // 「実働 n ／ 残り n 日」は今日から数える。月をまたいだときは、見ている月に
            // 今日が入るかどうかも変わる。通知しないと、前日の数字のまま残る
            RaiseHeader();
        }
    }

    /// <summary>選択している日。</summary>
    public DateOnly SelectedDate
    {
        get => Month.SelectedDate ?? _today;
        set
        {
            if (Month.SelectedDate == value) return;

            Month.SelectedDate = value;
            SelectedDay.Date = value;
            MiniCalendar.SelectedDate = value;

            // ミニ月暦が追従しているあいだは、選んだ日の月へページも合わせる（項目9）。
            // 離れているとき（自分で送ったとき）は触らない
            if (_miniFollowsCenter &&
                (value.Year != MiniCalendar.Month.Year || value.Month != MiniCalendar.Month.Month))
            {
                MiniCalendar.GoTo(value);
            }

            // 中央に出しているビューだけ、その場で日付を合わせる。週・日・年・一覧は
            // 1つしか表に出ないので、出ていないほうを組み直しても誰も見ない。
            // ビューを切り替えたときは FocusOn がまとめて追いつかせる
            switch (_currentView)
            {
                case CalendarView.Week:
                    Week.GoTo(value);
                    Week.SelectedDate = value;
                    break;

                case CalendarView.Day:
                    Day.Date = value;
                    break;

                case CalendarView.Year:
                    Year.SelectedDate = value;
                    break;

                case CalendarView.Agenda:
                    Agenda.SelectedDate = value;
                    break;
            }

            // 前後の月のマスを押したら、右パネルの月カレンダーもその月へ移る。
            // 選んだ日が見えない月を出したままでは、どこを選んだのか分からない
            PaneMonth.SelectedDate = value;

            if (value.Year != PaneMonth.Month.Year || value.Month != PaneMonth.Month.Month)
            {
                PaneMonth.GoTo(value);
                Raise(nameof(PaneTitleYear), nameof(PaneTitleMonth));
            }

            // 中央を畳んでいるときは、見出しが選んだ日そのものになっている
            if (!_isMainViewOpen) RaiseHeader();

            Raise();
        }
    }

    /// <summary>
    /// 直近の操作の結果。元に戻したときなどに出す。
    /// <para>
    /// 出しっぱなしにはしない。画面側（<c>MainWindow</c>）が数秒後に
    /// <see cref="ClearStatusMessage"/> を呼んで消す。ここ自身はタイマーを持たない
    /// （WPF に依存しない作りを保つため。<c>DispatcherTimer</c> は App 側の役目）。
    /// </para>
    /// </summary>
    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetStatus(value, StatusKind.Success);
    }

    /// <summary>
    /// 出している知らせの種類。成功は数秒で消え、失敗は×を押すか次の知らせが出るまで残る
    /// （<see cref="IsStatusFailure"/>）。
    /// </summary>
    public StatusKind StatusKind => _statusKind;

    /// <summary>
    /// 出している知らせが失敗か。画面側（<c>MainWindow</c>）はこれが true のあいだ、自動で消さない。
    /// 数秒で消えると、席を外していた間の失敗を見逃す。
    /// </summary>
    public bool IsStatusFailure => _statusMessage is not null && _statusKind == StatusKind.Failure;

    /// <summary>知らせを×で消す。失敗の知らせは自動では消えないので、ここで閉じる。</summary>
    public RelayCommand DismissStatusCommand { get; private set; } = null!;

    private IUndoableEdit? _statusEdit;
    private long _seenPushed;

    /// <summary>知らせの横に「元に戻す」を出すか。出すのは、その知らせの操作がいまも直前のときだけ。</summary>
    public bool ShowsStatusUndo => _statusEdit is not null && ReferenceEquals(_workspace.Undo.Latest, _statusEdit);

    private void SetStatus(string? message, StatusKind kind)
    {
        // 種類を先に入れる。画面は StatusMessage の変更を見て、そのとき種類を読む
        var kindChanged = _statusKind != kind;
        _statusKind = kind;

        // この知らせが「取り消せる操作」のものかを覚える。前の知らせから履歴が増えていなければ、
        // 「元に戻す」は出さない（無関係な過去の操作が戻ってしまう）
        var pushed = _workspace.Undo.Pushed;
        _statusEdit = message is not null && kind == StatusKind.Success && pushed != _seenPushed
            ? _workspace.Undo.Latest
            : null;
        if (message is not null) _seenPushed = pushed;
        Raise(nameof(ShowsStatusUndo));

        var messageChanged = Set(ref _statusMessage, message, nameof(StatusMessage));

        if (!messageChanged && !kindChanged) return;

        Raise(nameof(ShowsStatusPill), nameof(StatusKind), nameof(IsStatusFailure));
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 失敗の知らせを出す。<b>自動では消えない</b>（×を押すか、次の知らせが出るまで残る）。
    /// </summary>
    private void ReportFailure(string message) => SetStatus(message, StatusKind.Failure);

    /// <summary>うまくいったかどうかで、知らせの種類を分けて出す。</summary>
    private void ReportResult(bool succeeded, string successText, string failureText)
    {
        if (succeeded) SetStatus(successText, StatusKind.Success);
        else ReportFailure(failureText);
    }

    /// <summary>知らせの中身か種類が変わった。設定画面も、操作の結果をここから受けて出す。</summary>
    public event EventHandler? StatusChanged;

    /// <summary>
    /// 出しているステータスを消す。
    /// <para>画面側が一定時間後に呼ぶ。すでに次の内容に差し替わっていれば、何もしない。</para>
    /// </summary>
    public void ClearStatusMessage() => SetStatus(null, StatusKind.Success);

    /// <summary>
    /// 画面の外（App）から、ステータスに知らせを出す。常駐中の更新の確認が、新しい版を見つけたときなど。
    /// <para>他の知らせと同じく、数秒後に <see cref="ClearStatusMessage"/> で消える。</para>
    /// </summary>
    public void AnnounceStatus(string message) => StatusMessage = message;

    /// <summary>画面の外（App）から、失敗の知らせを出す。×を押すまで残る。</summary>
    public void AnnounceFailure(string message) => ReportFailure(message);

    /// <summary>
    /// 取り込み・復元など、重い処理が走っている間。
    /// <para>
    /// 画面側（<c>MainWindow</c>）はこれを見て待機カーソルに変える（項目5）。
    /// このクラスは WPF に依存しない作りを保つので、カーソルそのものはここでは持たない。
    /// </para>
    /// </summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set => Set(ref _isBusy, value);
    }

    // ------------------------------------------------------------------
    // ツールバーの表示
    // ------------------------------------------------------------------

    /// <summary>「2026年9月」。</summary>
    public string Title => Month.Title;

    /// <summary>
    /// ツールバーの年。月より一段小さく、薄く出す。
    /// <para>年ビューでは年度を出す。「◀ ▶」が年度を送るのに、見出しが月のままだと食い違う。</para>
    /// </summary>
    public string TitleYear => this switch
    {
        // 中央を畳んでいるときは、出ている日そのものを見出しにする
        { _isMainViewOpen: false } => SelectedDate.Year.ToString(CultureInfo.InvariantCulture),
        { _currentView: CalendarView.Year } => Year.FiscalYear.ToString(CultureInfo.InvariantCulture),
        _ => Month.Month.Year.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>ツールバーの月。「9月」。年ビューでは「年度」。中央を畳んでいれば「9月21日」。</summary>
    public string TitleMonth => this switch
    {
        { _isMainViewOpen: false } => SelectedDate.ToString("M月d日", CultureInfo.InvariantCulture),
        { _currentView: CalendarView.Year } => "年度",
        _ => Month.Month.ToString("M月", CultureInfo.InvariantCulture),
    };

    /// <summary>実働日バッジを出せるか。データが無い月では数字を出さない。</summary>
    public bool HasWorkingDayData => Month.HasFullWorkingDayData;

    /// <summary>実働日バッジの実働日数。</summary>
    public string WorkingDayCountText =>
        Month.WorkingDayCount.ToString(CultureInfo.InvariantCulture);

    /// <summary>実働日バッジの残り日数。今日を含まない月では空。</summary>
    public string RemainingWorkingDaysText =>
        Month.RemainingWorkingDays?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>
    /// 実働日バッジに残りを出すか。実働日データがあり、かつ今日を含む月だけ。
    /// <para>データが無いのに「残り 0 日」と出ると、実数だと思われる。</para>
    /// </summary>
    public bool HasRemainingWorkingDays => HasWorkingDayData && Month.RemainingWorkingDays is not null;

    /// <summary>検索語。</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!Set(ref _searchText, value ?? string.Empty)) return;

            RunSearch();
        }
    }

    // ------------------------------------------------------------------
    // クイック入力
    //
    // 「明日15時 打合せ @会議室A」と1行打てば入る。編集画面を開いて欄を
    // 埋めるより速い。読めない言い回しは黙って一部だけ入れず、断って止める
    // ------------------------------------------------------------------

    /// <summary>
    /// クイック入力の1行。
    /// <para>
    /// 日付を書かなければ<b>選んでいる日（<see cref="SelectedDate"/>）</b>に入る。
    /// ただし「明日」「来週の火曜」「3日後」のような相対語は<b>今日から見た日</b>のまま
    /// で、選んでいる日は見ない。月を送って眺めている最中に「明日」と打って、思っていた
    /// のと違う日に入るのを防ぐため。
    /// </para>
    /// </summary>
    public string QuickText
    {
        get => _quickText;
        set
        {
            if (!Set(ref _quickText, value ?? string.Empty)) return;

            Raise(nameof(QuickPreview), nameof(CanCommitQuick));
            QuickCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 打った1行をどう読んだか。入れる前に見せる。
    /// <para>読めなければ、なぜ入れられないのかを出す。</para>
    /// </summary>
    public string? QuickPreview
    {
        get
        {
            if (_quickText.Trim().Length == 0) return null;

            var entry = QuickParser.Parse(_quickText, _today, SelectedDate);

            if (entry.UnsupportedWord is { } word) return $"「{word}」はここでは読めません。予定の画面から入れてください";
            if (entry.HasDateError) return "その日は暦にありません";
            if (entry.HasTimeError) return "その時刻はありません";
            if (entry.Title.Length == 0) return "予定の名前がありません";

            var when = entry.Start is { } start
                ? $"{entry.Date:M/d}（{Weekday(entry.Date)}） {start:HH\\:mm}"
                    + (entry.End is { } end ? $"–{end:HH\\:mm}" : string.Empty)
                : $"{entry.Date:M/d}（{Weekday(entry.Date)}） 終日";

            if (entry.IsTask) return $"タスクとして追加 ・ 期限 {when} ・ {entry.Title}";

            return entry.Location is { Length: > 0 } place
                ? $"{when} ・ {entry.Title} ・ {place}"
                : $"{when} ・ {entry.Title}";
        }
    }

    /// <summary>そのまま入れられるか。</summary>
    public bool CanCommitQuick => QuickParser.Parse(_quickText, _today, SelectedDate).CanCommit;

    /// <summary>1行から予定を入れる。</summary>
    public RelayCommand QuickCommand { get; }

    private void CommitQuick() => Guard(CommitQuickCore);

    private void CommitQuickCore()
    {
        var entry = QuickParser.Parse(_quickText, _today, SelectedDate);
        if (!entry.CanCommit) return;

        // 先頭に「□」「- 」「todo」「タスク」の印があればタスクとして入れる
        if (entry.IsTask)
        {
            _workspace.AddTask(new TaskItem
            {
                Id = Guid.NewGuid().ToString("N")[..15],
                Title = entry.Title,
                Due = entry.Date,
                TaskListId = SourceLists.DefaultTaskList?.Id,
                UpdatedAt = DateTimeOffset.Now,
            });
        }
        else
        {
            // 入れられるカレンダーが1つも無い（読み取り専用と、Google から外れたものしか無い）。
            // 所属の無い予定として入れると、送れずに手元へ溜まる
            if (QuickCalendarId is not { Length: > 0 } quickCalendar)
            {
                ReportFailure("予定を入れられるカレンダーがありません（読み取り専用のものしかありません）");
                return;
            }

            _workspace.AddEvent(new CalendarEvent
            {
                Id = Guid.NewGuid().ToString("N")[..15],
                Title = entry.Title,
                Date = entry.Date,
                StartTime = entry.Start,

                // 終わりを書いていなければ1時間。時刻を書いていなければ終日のまま
                EndTime = entry.End ?? (entry.Start is { } start ? start.AddHours(1) : null),
                Location = entry.Location,
                CalendarId = quickCalendar,
                UpdatedAt = DateTimeOffset.Now,
            });
        }

        SelectedDate = entry.Date;
        QuickText = string.Empty;
        StatusMessage = entry.IsTask
            ? $"「{entry.Title}」をタスクとして追加しました"
            : $"「{entry.Title}」を追加しました";
    }

    private static string Weekday(DateOnly date) => "日月火水木金土"[(int)date.DayOfWeek].ToString();

    /// <summary>
    /// 新しい予定を入れる先のカレンダー。
    /// <para>
    /// 左の一覧で選ばれているもの。選んでいなければ一覧の先頭で、「Kado」は
    /// 避ける。入れてしまうと、次の取り込みで消える場所に置くことになる。
    /// </para>
    /// </summary>
    private string? QuickCalendarId => SourceLists.DefaultCalendar?.Id;

    /// <summary>検索で見つかったもの。多くても50件までにする。</summary>
    public IReadOnlyList<SearchResultViewModel> SearchResults
    {
        get => _searchResults;
        private set => Set(ref _searchResults, value);
    }

    /// <summary>検索の結果を出しているか。</summary>
    public bool IsSearching => _searchText.Trim().Length > 0;

    /// <summary>見つからなかったときなどの断り書き。見つかっていれば null。</summary>
    public string? SearchMessage
    {
        get => _searchMessage;
        private set => Set(ref _searchMessage, value);
    }

    /// <summary>探すのをやめる。欄を空にして結果も消す。</summary>
    public void ClearSearch()
    {
        SearchText = string.Empty;

        // 虫めがねに畳んでいたぶんは、探し終えたら元の1つのボタンに戻す
        if (!_searchOpen) return;

        _searchOpen = false;
        Raise(nameof(ShowsSearchBox), nameof(UsesCompactSearch));
    }

    /// <summary>
    /// 見つかったものを開く。その日へ移って、検索は閉じる。
    /// </summary>
    public void OpenSearchResult(SearchResultViewModel? found)
    {
        if (found is null) return;

        SelectedDate = found.Date;
        ClearSearch();

        if (found.IsTask) EditTaskBy(found.Id);
        else EditEventBy(found.Id);
    }

    /// <summary>
    /// 題・場所・メモから探す。
    /// <para>
    /// 並びは<b>今日に近い順</b>。単純な日付順だと、件数を絞ったときに古いものだけが
    /// 残る。出すときは日付の昇順に並べ直す（一覧として読みやすいため）。
    /// </para>
    /// </summary>
    private void RunSearch()
    {
        Raise(nameof(IsSearching));

        var text = _searchText.Trim();
        if (text.Length == 0)
        {
            SearchResults = [];
            SearchMessage = null;
            return;
        }

        // 全件を読んで絞らず、SQL の LIKE で絞ってから読む（題・場所・メモの列だけ。google_raw は読まない）。
        // キー入力が落ち着くたびと、データが変わるたびに走る。大文字小文字・全角半角の扱いは
        // 今までと同じ（TextSearch）。ここの Hits は、その最終確認
        var events = _workspace.Events.SearchText(text)
            .Where(e => !CalendarWorkspace.IsMilestoneMark(e))
            .Where(e => Hits(text, e.Title, e.Location, e.Note))
            .Select(SearchResultViewModel.Of);

        // 期限の無いタスクも対象にする（項目1）。期限が無ければ選んでいる日で代用して並べる
        var tasks = _workspace.Tasks.SearchText(text)
            .Where(t => Hits(text, t.Title, null, t.Note))
            .Select(t => SearchResultViewModel.Of(t, t.Due ?? SelectedDate));

        var found = events.Concat(tasks)
            .OrderBy(r => Math.Abs(r.Date.DayNumber - _today.DayNumber))
            .ThenBy(r => r.Date)
            .Take(SearchLimit)
            .OrderBy(r => r.Date)
            .ThenBy(r => r.Title, StringComparer.Ordinal)
            .ToArray();

        SearchResults = found;
        SearchMessage = found.Length == 0 ? "見つかりませんでした" : null;
    }

    /// <summary>題・場所・メモのどれかに含まれるか。大文字小文字は区別しない。</summary>
    private static bool Hits(string text, string? title, string? location, string? note) =>
        Contains(title, text) || Contains(location, text) || Contains(note, text);

    private static bool Contains(string? value, string text) =>
        value is { Length: > 0 } && value.Contains(text, StringComparison.OrdinalIgnoreCase);

    /// <summary>出す件数の上限。これ以上出しても目で追えない。</summary>
    private const int SearchLimit = 50;

    /// <summary>
    /// 同期の状態。
    /// <para>
    /// ここに出すのは同期の状態だけ。操作の結果や未実装の断り書きを混ぜると、
    /// 同期できているのかどうかが読み取れなくなる。
    /// </para>
    /// </summary>
    public string SyncStatusText => Sync.DetailText;

    /// <summary>同期できているか。丸印の色を変える。</summary>
    public bool IsSynced => Sync.IsConnected;

    /// <summary>
    /// 「実働 20 ／ 残り 6」のサマリー。
    /// <para>
    /// 左パネルを閉じても情報が欠けないよう、ツールバー側に置く（要件書 5.2）。
    /// 実働日の通し番号を出す4か所のひとつでもある（要件書 4.3）。
    /// </para>
    /// </summary>
    public string WorkingDaySummary
    {
        get
        {
            if (!Month.HasFullWorkingDayData)
            {
                // 数字だけ出すと、登録範囲外なのに実数だと思われる
                return "実働日データ未登録";
            }

            return Month.RemainingWorkingDays is { } remaining
                ? $"今月の実働日 {Month.WorkingDayCount}日 ／ 残り {remaining}日"
                : $"今月の実働日 {Month.WorkingDayCount}日";
        }
    }

    /// <summary>元に戻せるか。</summary>
    public bool CanUndo => _workspace.Undo.CanUndo;

    /// <summary>やり直せるか。</summary>
    public bool CanRedo => _workspace.Undo.CanRedo;

    /// <summary>「予定の追加を元に戻す」のような説明。</summary>
    public string? UndoLabel =>
        _workspace.Undo.UndoDescription is { } d ? $"{d}を元に戻す" : "元に戻す";

    /// <summary>やり直しの説明。</summary>
    public string? RedoLabel =>
        _workspace.Undo.RedoDescription is { } d ? $"{d}をやり直す" : "やり直す";

    // ------------------------------------------------------------------
    // コマンド
    // ------------------------------------------------------------------

    public RelayCommand PreviousCommand { get; }
    public RelayCommand NextCommand { get; }
    public RelayCommand TodayCommand { get; }
    public RelayCommand ToggleSidePanelCommand { get; }
    public RelayCommand UndoCommand { get; }
    public RelayCommand RedoCommand { get; }
    public RelayCommand<DateOnly?> SelectDateCommand { get; }
    /// <summary>
    /// ビューを切り替える。
    /// <para>
    /// 名前（文字列）でも受ける。ツールバーのボタンは <c>IsChecked</c> の双方向
    /// バインドをやめてこのコマンドで切り替えている。RadioButton は仲間が選ばれた
    /// ときに <c>IsChecked</c> を直に書き換えるので、<b>そこで双方向のバインドが
    /// 外れてしまい、以後どれだけ切り替えてもボタンが光らなくなる</b>（WPF の癖）。
    /// </para>
    /// </summary>
    public RelayCommand<object?> SwitchViewCommand { get; }
    public RelayCommand MiniPreviousCommand { get; }
    public RelayCommand MiniNextCommand { get; }
    public RelayCommand AddEventCommand { get; }

    /// <summary>日を指定して予定を足す。月ビューのマスをダブルクリックしたとき。</summary>
    public RelayCommand<DateOnly?> AddEventOnCommand { get; }
    public RelayCommand AddTaskCommand { get; }
    public RelayCommand<DayEventViewModel?> EditEventCommand { get; }

    /// <summary>月ビューのマスに並ぶ予定を開く。右ペインの行とは別の型なので分けてある。</summary>
    public RelayCommand<EventChipViewModel?> EditChipCommand { get; }

    /// <summary>月ビューのマスに並ぶ予定を消す。</summary>
    public RelayCommand<EventChipViewModel?> DeleteChipCommand { get; }

    /// <summary>月ビューのマスに並ぶタスクを開く。</summary>
    public RelayCommand<ScheduledTask?> EditTaskChipCommand { get; }

    /// <summary>月ビューのマスに並ぶタスクを消す。</summary>
    public RelayCommand<ScheduledTask?> DeleteTaskChipCommand { get; }

    /// <summary>
    /// 月・週・日ビューのタスクチップの完了を切り替える。
    /// <para>
    /// これらのチップは <see cref="ScheduledTask"/>（その日にどう出すかの決め）を持つので、
    /// 右ペイン・スリムパネル用の <see cref="ToggleTaskDoneCommand"/>
    /// （<see cref="TaskListItemViewModel"/> 用）とは型が違う。
    /// </para>
    /// </summary>
    public RelayCommand<ScheduledTask?> ToggleTaskChipDoneCommand { get; }

    /// <summary>日付の行のラベルを開く。実働日データから起こした予定も直せる。</summary>
    public RelayCommand<MilestoneViewModel?> EditMilestoneCommand { get; }

    /// <summary>日付の行のラベルを消す。</summary>
    public RelayCommand<MilestoneViewModel?> DeleteMilestoneCommand { get; }

    /// <summary>
    /// 予定の URL を既定のブラウザで開く。右クリックメニューの「リンクを開く」。
    /// <para>引数は URL そのもの。http/https でなければ開かず、理由を <see cref="StatusMessage"/> に出す。</para>
    /// </summary>
    public RelayCommand<string?> OpenEventLinkCommand { get; }

    /// <summary>
    /// 予定の添付（Google ドライブのファイル）を既定のブラウザで開く。右クリックメニューの「添付を開く」。
    /// <para>https のものだけ開く。</para>
    /// </summary>
    public RelayCommand<EventAttachment?> OpenEventAttachmentCommand { get; }

    /// <summary>タスクの URL を既定のブラウザで開く。<see cref="OpenEventLinkCommand"/> と同じ決まり。</summary>
    public RelayCommand<string?> OpenTaskLinkCommand { get; }

    /// <summary>
    /// タスクに添えたファイル・フォルダを開く。右クリックメニューの「添付を開く」。
    /// <para>
    /// 見つからなければ開かず、「見つかりません：パス」を <see cref="StatusMessage"/> に出す。
    /// 実行形式は実行せず、入っているフォルダを開く（<see cref="PathLaunchPlanner"/>）。
    /// </para>
    /// </summary>
    public RelayCommand<TaskAttachment?> OpenTaskAttachmentCommand { get; }

    /// <summary>週ビュー・日ビューの時間軸に置かれた予定を開く。</summary>
    public RelayCommand<TimeBlockViewModel?> EditBlockCommand { get; }

    /// <summary>週ビュー・日ビューの時間軸に置かれた予定を消す。</summary>
    public RelayCommand<TimeBlockViewModel?> DeleteBlockCommand { get; }
    public RelayCommand<DayEventViewModel?> DeleteEventCommand { get; }
    public RelayCommand<TaskListItemViewModel?> EditTaskCommand { get; }
    public RelayCommand<TaskListItemViewModel?> DeleteTaskCommand { get; }
    public RelayCommand<TaskListItemViewModel?> ToggleTaskDoneCommand { get; }

    /// <summary>
    /// タスクを1つ上（同じ期限日の中で）へ動かす。右クリックメニューから。
    /// <para>グループの先頭にいるときは実行できない（<see cref="RelayCommand{T}.CanExecute"/>）。</para>
    /// </summary>
    public RelayCommand<TaskListItemViewModel?> MoveTaskUpCommand { get; }

    /// <summary>タスクを1つ下へ動かす。グループの末尾では実行できない。</summary>
    public RelayCommand<TaskListItemViewModel?> MoveTaskDownCommand { get; }
    /// <summary>その日を選んで月ビューへ。</summary>
    public RelayCommand<DateOnly?> ShowMonthOfCommand { get; }

    /// <summary>その日を選んで日ビューへ。</summary>
    public RelayCommand<DateOnly?> ShowDayOfCommand { get; }

    /// <summary>ひとつ細かいビューへ（一覧 → 年 → 月 → 週 → 日）。</summary>
    public RelayCommand ZoomInCommand { get; }

    /// <summary>ひとつ粗いビューへ。</summary>
    public RelayCommand ZoomOutCommand { get; }

    /// <summary>実働日計算パネルを開く。常設はしない（要件書 4.5）。</summary>
    public RelayCommand OpenWorkingDayCalculatorCommand { get; }

    /// <summary>
    /// 設定画面を開く。最後に開いていた分類から開く（この起動のあいだだけ覚える）。
    /// </summary>
    public RelayCommand OpenSettingsCommand { get; }

    /// <summary>設定画面で最後に開いていた分類。次に開くときに、ここから始める。</summary>
    private SettingsCategory _lastSettingsCategory = SettingsCategory.Startup;

    /// <summary>
    /// 設定画面を、分類を指定して開く。
    /// <para>同期の状態を押したら「Google」を開く、など。設定を持たない組み立て方では何もしない。</para>
    /// </summary>
    public void OpenSettings(SettingsCategory category)
    {
        if (_settings is null) return;

        _lastSettingsCategory = category;

        var settings = new SettingsViewModel(
            _settings, _startup, _notifier, SourceLists.Calendars, Sync,
            ImportWorkingDaysCommand, ImportLegacyBackupCommand, FetchWorkingDayFeedCommand,
            ExportWorkingDayFeedCommand, RemoveDuplicatesCommand, BackupCommand, RestoreCommand,
            ImportGoogleClientCommand, CheckForUpdateCommand,
            LoadUpdatePolicy?.Invoke(),
            OpenLogFolder is { } openLog ? new RelayCommand(openLog) : null,
            category: category, status: this);

        // 画面を閉じるまで、開いていた分類を覚えておく。次に開くときはそこから始める
        settings.CategoryChanged += (_, chosen) => _lastSettingsCategory = chosen;

        _editors.ShowSettings(settings);
    }

    /// <summary>
    /// ツールバーの同期のボタン。
    /// <para>
    /// 繋いでいない・繋ぎ直しが要るときは同期できないので、設定の「Google」を開く。そこに接続のボタンがある。
    /// それ以外は今すぐ同期する。走っているあいだは、画面側が中止（<see cref="SyncViewModel.CancelSyncCommand"/>）に差し替える。
    /// </para>
    /// </summary>
    public RelayCommand SyncButtonCommand { get; private set; } = null!;

    private void OnSyncButton()
    {
        if (Sync.NeedsSettings) OpenSettings(SettingsCategory.Google);
        else Sync.SyncNowCommand.Execute(null);
    }

    private bool CanSyncButton() =>
        Sync.NeedsSettings ? _settings is not null : Sync.SyncNowCommand.CanExecute(null);

    /// <summary>ショートカットの一覧を開く。押せることを知らないと使われない。</summary>
    public RelayCommand ShowShortcutsCommand { get; }

    /// <summary>
    /// アプリを終わらせる（メニューの「Kado を終了」）。閉じるボタンはトレイに入るだけなので、
    /// 本当に終わる道をメニューにも置く。終わらせるのは App 側（<see cref="QuitRequested"/>）。
    /// </summary>
    public RelayCommand QuitCommand { get; private set; } = null!;

    /// <summary>終了が求められた。App が受けて、トレイに入らず本当に終わらせる。</summary>
    public event EventHandler? QuitRequested;

    /// <summary>中央のカレンダーを出す・畳む。</summary>
    public RelayCommand ToggleMainViewCommand { get; }

    /// <summary>右の選択日パネルを出す・畳む。</summary>
    public RelayCommand ToggleDetailPaneCommand { get; }

    /// <summary>新しい予定の入れ先にする。</summary>
    public RelayCommand<SourceListItemViewModel?> SetDefaultCalendarCommand { get; }

    /// <summary>新しいタスクの入れ先にする（項目2）。</summary>
    public RelayCommand<SourceListItemViewModel?> SetDefaultTaskListCommand { get; }

    /// <summary>同じ内容の予定を1つにまとめる。</summary>
    public RelayCommand RemoveDuplicatesCommand { get; }

    /// <summary>配信元から実働日データを取りに行く。</summary>
    public AsyncRelayCommand FetchWorkingDayFeedCommand { get; }

    /// <summary>いまの実働日データを配信用に書き出す。</summary>
    public RelayCommand ExportWorkingDayFeedCommand { get; }

    /// <summary>いまの内容をファイルに書き出す。</summary>
    public RelayCommand BackupCommand { get; }

    /// <summary>書き出したファイルで置き換える。</summary>
    public RelayCommand RestoreCommand { get; }

    /// <summary>
    /// いまの内容をファイルに書き出す口。App 側が入れる。
    /// <para>データベースそのものを扱うので、接続を持っている側でないと書けない。</para>
    /// </summary>
    public Action<string>? SaveBackup { get; set; }

    /// <summary>
    /// ファイルで置き換える口。App 側が入れる。
    /// <para>
    /// 置き換えは接続を閉じてから行い、そのあとアプリを立ち上げ直す。
    /// 開いたまま差し替えると壊れる。
    /// </para>
    /// </summary>
    public Action<string>? RestoreBackup
    {
        get => _restoreBackup;
        set
        {
            _restoreBackup = value;
            RestoreCommand?.RaiseCanExecuteChanged();
        }
    }

    private Action<string>? _restoreBackup;

    /// <summary>
    /// 取り込みの直前に、世代バックアップを1本取ってほしいときの窓口。App 側が入れる。
    /// <para>
    /// 取り込みは Undo に積まない（戻したいときはバックアップから復元する）作りなので、
    /// その前提のバックアップを自動で取っておく。
    /// </para>
    /// </summary>
    public Action? AutoBackupBeforeImport { get; set; }

    /// <summary>カレンダーを作る。</summary>
    public RelayCommand AddCalendarCommand { get; }

    /// <summary>タスクリストを作る。</summary>
    public RelayCommand AddTaskListCommand { get; }

    /// <summary>カレンダーまたはタスクリストの名前と色を変える。</summary>
    public RelayCommand<SourceListItemViewModel?> EditSourceCommand { get; }

    /// <summary>カレンダーまたはタスクリストを消す。</summary>
    public RelayCommand<SourceListItemViewModel?> DeleteSourceCommand { get; }

    /// <summary>新しい版があるか確かめる。</summary>
    public AsyncRelayCommand CheckForUpdateCommand { get; }

    /// <summary>配布の実働日ファイル（Excel）を取り込む。</summary>
    public RelayCommand ImportWorkingDaysCommand { get; }

    /// <summary>旧 inaCalendar のバックアップ（JSON）を取り込む。</summary>
    public RelayCommand ImportLegacyBackupCommand { get; }

    /// <summary>Google Cloud Console から落としたクライアント設定を取り込む。</summary>
    public RelayCommand ImportGoogleClientCommand { get; }

    /// <summary>Google 連携の下ごしらえが済んでいるか。</summary>
    public bool HasGoogleClient => _googleClient?.Exists ?? false;

    /// <summary>
    /// 前へ。動く幅は出しているビューで変わる（月・週・日）。
    /// <para>年と一覧はまだ無いので、月と同じ扱いにしておく。</para>
    /// </summary>
    private void GoToPrevious()
    {
        // 中央を畳んでいると、出ているのは選んだ日の予定だけ。月を送っても
        // 手応えが無いので、日を送る
        if (!_isMainViewOpen)
        {
            SelectedDate = SelectedDate.AddDays(-1);
            return;
        }

        switch (_currentView)
        {
            case CalendarView.Week:
                Week.GoToPreviousWeek();
                SyncHeaderTo(Week.WeekStart);
                break;

            case CalendarView.Day:
                Day.GoToPreviousDay();
                SyncHeaderTo(Day.Date);
                break;

            case CalendarView.Year:
                Year.GoToPreviousYear();
                FollowInto(SameDayInFiscalYear());
                RaiseHeader();
                break;

            // 一覧は全部出しているので、送るのは選んでいる日のほう。
            // そこまで画面が動く
            case CalendarView.Agenda:
                SelectedDate = SelectedDate.AddMonths(-1);
                Agenda.GoTo(SelectedDate);
                break;

            default:
                Month.GoToPreviousMonth();
                SyncHeaderTo(Month.Month);
                break;
        }
    }

    private void GoToNext()
    {
        if (!_isMainViewOpen)
        {
            SelectedDate = SelectedDate.AddDays(1);
            return;
        }

        switch (_currentView)
        {
            case CalendarView.Week:
                Week.GoToNextWeek();
                SyncHeaderTo(Week.WeekStart);
                break;

            case CalendarView.Day:
                Day.GoToNextDay();
                SyncHeaderTo(Day.Date);
                break;

            case CalendarView.Year:
                Year.GoToNextYear();
                FollowInto(SameDayInFiscalYear());
                RaiseHeader();
                break;

            case CalendarView.Agenda:
                SelectedDate = SelectedDate.AddMonths(1);
                Agenda.GoTo(SelectedDate);
                break;

            default:
                Month.GoToNextMonth();
                SyncHeaderTo(Month.Month);
                break;
        }
    }

    /// <summary>
    /// 矢印キーで選択日を動かす（項目8）。
    /// <para>
    /// どのビューを出していても、選んでいる日をそのまま前後に動かす。ビューは
    /// <see cref="FocusOn"/> と同じ経路で選んだ日を追いかけ、月をまたげば
    /// 月ビューやミニ月暦も送られる（ミニ月暦は項目9の追従に乗る）。
    /// </para>
    /// </summary>
    public void MoveSelection(int days)
    {
        var next = SelectedDate.AddDays(days);

        SelectedDate = next;
        FocusOn(next);
    }

    private void GoToToday()
    {
        Month.GoToToday();
        SelectedDay.Date = _today;
        Week.GoToToday();
        Day.GoToToday();

        // まだ作っていなければ触らない。作っていなければ「今日」はそもそも見えていない
        // 年は選択日の印も合わせる。GoToToday は年度を移すだけで、選んだ日の印は
        // 前のまま残る
        if (_year is not null)
        {
            Year.SelectedDate = _today;
            Year.GoToToday();
        }

        if (_agenda is not null) Agenda.GoToToday();

        SyncMiniToCenter(_today);
        MiniCalendar.SelectedDate = _today;
        PaneMonth.GoTo(_today);
        PaneMonth.SelectedDate = _today;
        RaiseHeader();
        Raise(nameof(SelectedDate), nameof(PaneTitleYear), nameof(PaneTitleMonth));
    }

    /// <summary>
    /// ツールバーの年月とミニ月暦を、いま見ている日に合わせる。
    /// <para>週や日を送って月をまたいだとき、見出しだけ前の月に残るのを防ぐ。</para>
    /// </summary>
    private void SyncHeaderTo(DateOnly anchor)
    {
        // 送った先へ、選んでいる日も連れていく。置いていくと、中央は 9/18 を
        // 出しているのに右ペインは 9/22 のまま、ということになる
        FollowInto(anchor);

        Month.GoTo(anchor);
        SyncMiniToCenter(anchor);
        RaiseHeader();
    }

    /// <summary>
    /// ミニ月暦を中央に合わせ、追従へ戻す（項目9）。
    /// <para>
    /// 中央を動かす操作（前へ・次へ・今日・ビュー切替など）はすべてここを通す。
    /// ミニ月暦自身の「前の月／次の月」で離れていても、中央が動いたら追従に戻る。
    /// </para>
    /// </summary>
    private void SyncMiniToCenter(DateOnly anchor)
    {
        _miniFollowsCenter = true;
        MiniCalendar.GoTo(anchor);
    }

    /// <summary>
    /// 送った先に、選んでいる日を置き直す。
    /// <para>
    /// 日にちや曜日はなるべく保つ。月を送って 9/18 から 10/18 へ、週を送って
    /// 金曜から翌週の金曜へ、という動き方のほうが、行き先を見失わない。
    /// </para>
    /// </summary>
    private void FollowInto(DateOnly anchor)
    {
        var selected = SelectedDate;

        SelectedDate = _currentView switch
        {
            // 日ビューはその日そのもの
            CalendarView.Day => anchor,

            // 週は曜日を保つ。anchor は週の頭
            CalendarView.Week => anchor.AddDays(
                (((int)selected.DayOfWeek - (int)anchor.DayOfWeek) + 7) % 7),

            // 年は呼ぶ側が日を決めてから渡す
            CalendarView.Year => anchor,

            // 月は日にちを保つ。月末が短ければそこで止める
            _ => new DateOnly(anchor.Year, anchor.Month,
                Math.Min(selected.Day, DateTime.DaysInMonth(anchor.Year, anchor.Month))),
        };
    }

    /// <summary>送った先の年度で、同じ月日にあたる日。</summary>
    private DateOnly SameDayInFiscalYear()
    {
        var selected = SelectedDate;

        // 年度は4月始まり。1〜3月は翌の暦年にあたる
        var year = selected.Month >= 4 ? Year.FiscalYear : Year.FiscalYear + 1;

        return new DateOnly(year, selected.Month,
            Math.Min(selected.Day, DateTime.DaysInMonth(year, selected.Month)));
    }

    // ------------------------------------------------------------------
    // カレンダーとタスクリスト
    //
    // Google に繋がなくても、このアプリだけで分類を作れる
    // ------------------------------------------------------------------

    private void AddSource(bool isTaskList) => Guard(() => AddSourceCore(isTaskList));

    private void AddSourceCore(bool isTaskList)
    {
        var used = isTaskList ? [] : SourceLists.Calendars.Select(c => (string?)c.SwatchColor);
        var editor = new CalendarEditorViewModel(isTaskList, used);

        if (!_editors.ShowCalendarEditor(editor)) return;

        if (isTaskList)
        {
            _workspace.CreateTaskList(editor.TrimmedName);
            StatusMessage = $"タスクリスト「{editor.TrimmedName}」を作りました";
        }
        else
        {
            _workspace.CreateCalendar(editor.TrimmedName, editor.Color);
            StatusMessage = $"カレンダー「{editor.TrimmedName}」を作りました";
        }
    }

    private void EditSource(SourceListItemViewModel? target) => Guard(() => EditSourceCore(target));

    private void EditSourceCore(SourceListItemViewModel? target)
    {
        if (target is null) return;

        var isTaskList = IsTaskList(target);

        // 実働日の入れ先は名前を変えさせない。日付の行に出すかどうかがこれで決まる。
        // 見分けるのは名前ではなく ID。Google の Web 側で改名されても見失わない
        var locked = !isTaskList && _workspace.IsWorkingDayCalendarId(target.Id);

        var editor = new CalendarEditorViewModel(
            target.Id, target.Name, target.SwatchColor, isTaskList, locked);

        if (!_editors.ShowCalendarEditor(editor)) return;

        // 画面で止めていても、名前は元のものを使う。入口が増えても崩れないようにする
        var name = locked ? target.Name : editor.TrimmedName;

        var changed = isTaskList
            ? _workspace.UpdateTaskList(target.Id, name)
            : _workspace.UpdateCalendar(target.Id, name, editor.Color);

        ReportResult(changed, $"「{name}」に変更しました", "見つかりませんでした");
    }

    /// <summary>
    /// 消せるのはこのアプリのものだけ。
    /// <para>
    /// Google のものを手元から消しても、次の同期で一覧から戻ってくる。そのうえ中の予定は
    /// 別のカレンダーへ移されたまま取り残される（相手が変わっていなければ取り込みが
    /// 素通りするため）。消えたように見えて消えていない、いちばん分かりにくい形になる。
    /// </para>
    /// <para>見せたくないだけなら、左パネルのチェックを外せばよい。</para>
    /// <para>
    /// 例外は「Google から外れた」もの（<see cref="SourceListItemViewModel.IsDetached"/>）。
    /// 一覧から消えているので、手元から消しても戻ってこない。送っていない中身を確かめたあとで、
    /// 中の予定・タスクごと手元から消せる（Google には何も送らない）。
    /// </para>
    /// </summary>
    private static bool CanDeleteSource(SourceListItemViewModel? target) =>
        target is not null && target.CanDelete;

    private void DeleteSource(SourceListItemViewModel? target) => Guard(() => DeleteSourceCore(target));

    private void DeleteSourceCore(SourceListItemViewModel? target)
    {
        if (target is null) return;

        if (target.IsDetached)
        {
            DiscardDetachedSource(target);
            return;
        }

        var isTaskList = IsTaskList(target);
        var count = isTaskList
            ? _workspace.Sources.TaskCountIn(target.Id)
            : _workspace.Sources.EventCountIn(target.Id);

        var kind = isTaskList ? "タスクリスト" : "カレンダー";
        var contents = isTaskList ? "タスク" : "予定";

        // 移った先を名前で言う。「別のカレンダーへ移ります」だけだと、
        // 消したあとどこを見ればよいのか分からない
        var destination = isTaskList
            ? _workspace.TaskMoveTargetFor(target.Id)?.DisplayName
            : _workspace.MoveTargetFor(target.Id)?.DisplayName;

        // 中身ごと消さない。分類を消したかっただけなのに中身まで消えるのは行き過ぎ
        var message = count > 0 && destination is not null
            ? $"{kind}「{target.Name}」を削除します。{Environment.NewLine}{Environment.NewLine}"
              + $"入っている{contents} {count} 件は「{destination}」へ移ります。削除はされません。"
            : $"{kind}「{target.Name}」を削除します。";

        if (!_editors.Confirm($"{kind}の削除", message)) return;

        var moved = isTaskList ? _workspace.DeleteTaskList(target.Id) : _workspace.DeleteCalendar(target.Id);

        if (moved is null)
        {
            ReportFailure($"最後の{kind}は削除できません");
            return;
        }

        StatusMessage = moved switch
        {
            0 => $"{kind}「{target.Name}」を削除しました",
            var n => $"{kind}「{target.Name}」を削除し、{contents} {n} 件を「{destination}」へ移しました",
        };
    }

    /// <summary>
    /// 「Google から外れた」カレンダー・タスクリストを、中身ごと手元から削除する。
    /// <para>
    /// 通常の削除（中身を別のカレンダーへ移す）とは違う。向こうにはもう無いので、移す先が無い。
    /// 残しておいた中身を捨てることになるので、件数を出して確かめる。Google には何も送らない。
    /// </para>
    /// </summary>
    private void DiscardDetachedSource(SourceListItemViewModel target) => Guard(() => DiscardDetachedSourceCore(target));

    private void DiscardDetachedSourceCore(SourceListItemViewModel target)
    {
        var isTaskList = IsTaskList(target);
        var kind = isTaskList ? "タスクリスト" : "カレンダー";
        var contents = isTaskList ? "タスク" : "予定";

        var count = isTaskList
            ? _workspace.Sources.TaskCountIn(target.Id)
            : _workspace.Sources.EventCountIn(target.Id);

        var message =
            $"{kind}「{target.Name}」は Google の一覧から外れています。{Environment.NewLine}{Environment.NewLine}" +
            $"手元に残してある{contents} {count} 件ごと削除します。Google には何も送りません。" +
            "削除すると元に戻せません。";

        if (!_editors.Confirm($"{kind}の削除", message)) return;

        var removed = isTaskList
            ? _workspace.DiscardDetachedTaskList(target.Id)
            : _workspace.DiscardDetachedCalendar(target.Id);

        if (removed is null) ReportFailure("見つかりませんでした");
        else StatusMessage = $"{kind}「{target.Name}」を{contents} {removed} 件ごと手元から削除しました";
    }

    /// <summary>
    /// 左パネルの並べ替え。<paramref name="moved"/> を <paramref name="target"/> の位置へ移す。
    /// <para>
    /// 並び順は時刻を持たない予定の並びにも効く（要件どおり、旧 inaCalendar と同じ）ので、
    /// 見た目だけの話ではない。
    /// </para>
    /// <para>
    /// カレンダーとタスクリストの間では動かさない。別の一覧なので、混ぜる意味がない。
    /// </para>
    /// </summary>
    /// <param name="above">true なら target の上、false なら下に入れる。</param>
    /// <returns>実際に動いたら true。</returns>
    public bool MoveSource(
        SourceListItemViewModel? moved, SourceListItemViewModel? target, bool above = true)
    {
        ShowDropHint(null, above: false);

        if (!CanMoveSource(moved, target)) return false;

        var isTaskList = IsTaskList(moved!);

        var items = isTaskList ? SourceLists.TaskLists : SourceLists.Calendars;

        var ids = items.Select(i => i.Id).ToList();
        if (!ids.Remove(moved!.Id)) return false;

        // 抜いたあとに数え直す。先に位置を控えると、上へ動かすときに1つずれる
        var to = ids.IndexOf(target!.Id);
        if (to < 0) return false;

        ids.Insert(above ? to : to + 1, moved.Id);

        if (isTaskList) _workspace.Sources.SetTaskListOrder(ids);
        else _workspace.Sources.SetCalendarOrder(ids);

        // 並び順は予定の並びにも効くので、画面をまるごと引き直す
        RefreshViews();

        StatusMessage = $"「{moved.Name}」の位置を変えました";
        return true;
    }

    /// <summary>
    /// 並べ替えの最中に、落ちる位置を示す。
    /// <para>掴んだまま動かすたびに呼ぶ。<paramref name="target"/> が null なら消す。</para>
    /// </summary>
    public void ShowDropHint(SourceListItemViewModel? target, bool above)
    {
        foreach (var item in SourceLists.Calendars.Concat(SourceLists.TaskLists))
        {
            item.DropHint = ReferenceEquals(item, target)
                ? above ? DropHint.Above : DropHint.Below
                : DropHint.None;
        }
    }

    /// <summary>並べ替えとして成り立つ組み合わせか。落とせる先かどうかの判断に使う。</summary>
    public bool CanMoveSource(SourceListItemViewModel? moved, SourceListItemViewModel? target) =>
        moved is not null && target is not null &&
        !ReferenceEquals(moved, target) &&
        IsTaskList(moved) == IsTaskList(target);

    /// <summary>タスクリスト側の項目か。一覧に含まれているかで見分ける。</summary>
    private bool IsTaskList(SourceListItemViewModel target) =>
        SourceLists.TaskLists.Any(t => ReferenceEquals(t, target));

    // ------------------------------------------------------------------
    // 取り込み
    // ------------------------------------------------------------------

    /// <summary>
    /// 実働日ファイルを取り込む。
    /// <para>
    /// この口が無いと、配布の Excel を読み込む手段が無く、実働日の表示も計算も
    /// 動かないままになる（要件書 4.1）。
    /// </para>
    /// </summary>
    /// <summary>
    /// いまの内容をファイルに書き出す。
    /// <para>予定・タスク・設定・実働日データが1つのファイルに入る。</para>
    /// </summary>
    /// <summary>
    /// 同じ内容の予定を1つにまとめる。
    /// <para>
    /// 消す前に件数を出して尋ねる。Google に繋いでいれば、次の同期で向こうからも消える。
    /// </para>
    /// </summary>
    private void RemoveDuplicates() => Guard(RemoveDuplicatesCore);

    private void RemoveDuplicatesCore()
    {
        var extra = _workspace.FindDuplicateEvents();
        if (extra.Count == 0)
        {
            StatusMessage = "同じ内容の予定は見つかりませんでした";
            return;
        }

        var sample = string.Join("\n", extra
            .Take(5)
            .Select(e => $"・{e.Date:M/d} {e.Title}"));

        var more = extra.Count > 5 ? $"\n…ほか {extra.Count - 5} 件" : string.Empty;

        if (!_files.Confirm(
                $"同じ内容の予定が {extra.Count} 件あります",
                $"次のものを削除します。中身の多いほうを1件ずつ残します。\n\n{sample}{more}"
                + "\n\nCtrl＋Z でまとめて戻せます。"
                + "\nGoogle に繋いでいれば、次の同期で向こうからも消えます。"))
        {
            return;
        }

        var removed = _workspace.RemoveDuplicateEvents();
        StatusMessage = $"重複していた予定 {removed} 件を削除しました";
    }

    /// <summary>
    /// 配信元から実働日データを取りに行く。
    /// <para>
    /// <paramref name="quiet"/> のときは自動の取得。取れなくても黙って見送る。
    /// 繋がらない場所に置かれていることもあり、そのたびに断りを出しても仕方がない。
    /// </para>
    /// <para>
    /// <b>見送り方は失敗の種類で変える</b>（<see cref="FeedFetchPolicy"/>）。接続できない・時間切れ・5xx
    /// のような一時的な失敗は、「今日は取りに行った」印を書かず、間隔を延ばしながらその日のうちに
    /// やり直す（スリープから戻った直後はネットワークが無い）。404 や中身が読めない失敗は、待っても
    /// 直らないので印を書いて翌日に回す。
    /// </para>
    /// </summary>
    private async Task FetchFeedAsync(bool quiet, DateTime? startedAt = null)
    {
        if (_settings is not { FeedUrl.Length: > 0 } settings) return;

        try
        {
            // 最初の要求では、経路（プロキシ）の自動検出が呼んだスレッドのまま数秒止まる
            // ことがある（会社の回線）。画面のスレッドで始めないよう、別スレッドから呼ぶ。
            // 結果を受けて画面に触るところは、これまでどおり画面のスレッドへ戻ってから
            var url = settings.FeedUrl;
            var result = await Task.Run(() => _feed.FetchAsync(url)).ConfigureAwait(true);

            _workspace.ApplyWorkingDays(result);
            settings.FeedCheckedOn = _today;

            // うまくいった。失敗の数え直し
            _feedFailures = 0;
            _feedRetryAt = null;

            StatusMessage = $"配信元から実働日を取り込みました（実働日 {result.WorkingDays.Count} 件）";
        }
        catch (Exception ex) when (quiet && ex is not OutOfMemoryException)
        {
            // 自動の取得はここで止める。この画面には断りを出さない（理由は shell.log に残っている）。
            // 呼び出し側は取り消しを渡していないので、OperationCanceledException はすべて時間切れ
            if (FeedFetchPolicy.IsTransient(ex))
            {
                // 印は書かない。間隔を延ばしながら、その日のうちにやり直す
                _feedFailures++;
                _feedFailureDay = _today;

                var delay = FeedFetchPolicy.RetryDelay(_feedFailures);
                _feedRetryAt = (startedAt ?? _clock.GetLocalNow().DateTime) + delay;

                _feed.Log.Write("実働日の配信",
                    $"一時的な失敗のため、取得済みの印は付けない。{(int)delay.TotalMinutes}分後にやり直す（連続{_feedFailures}回目）");
            }
            else
            {
                // 待っても直らない。印を書いて、翌日に回す
                settings.FeedCheckedOn = _today;
                _feedFailures = 0;
                _feedRetryAt = null;

                _feed.Log.Write("実働日の配信", "恒久的な失敗のため、今日はやり直さない（取得済みの印を付けた）");
            }
        }
    }

    /// <summary>いまの実働日データを配信用のファイルに書き出す。</summary>
    private void ExportFeed()
    {
        if (_workspace.WorkingDays.Days.Count == 0)
        {
            ReportFailure("書き出せる実働日データがありません");
            return;
        }

        if (_files.PickSaveFile(
                "配信用ファイルの保存先",
                "実働日データ (*.json)|*.json|すべてのファイル (*.*)|*.*",
                "feed.json") is not { } path)
        {
            return;
        }

        try
        {
            // 直書きせず、一時ファイルへ書いてから置き換える（DpapiTokenStore.Save と同じ流儀）。
            // 途中で失敗しても、配信中の feed.json を壊さない
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, WorkdayFeed.Write(_workspace.WorkingDays, _today));
            File.Move(temporary, path, overwrite: true);

            StatusMessage = $"実働日データを書き出しました（{Path.GetFileName(path)}）";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or SqliteException)
        {
            ReportFailure($"書き出せませんでした（{FailureReason(ex)}）");
        }
    }

    private void Backup()
    {
        if (SaveBackup is null)
        {
            ReportFailure("この画面からは書き出せません");
            return;
        }

        var name = $"Kado-{DateTime.Now:yyyyMMdd-HHmm}.db";
        if (_files.PickSaveFile("バックアップの保存先", BackupFilter, name) is not { } path) return;

        try
        {
            SaveBackup(path);
            StatusMessage = $"バックアップを書き出しました（{Path.GetFileName(path)}）";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            // 書き込めない保存先（読み取り専用・権限なし・ディスクいっぱい）は SqliteException で来る。
            // 受けないとアプリごと終わる
            ReportFailure($"バックアップを書き出せませんでした（{FailureReason(ex)}）");
        }
    }

    /// <summary>
    /// 書き出したファイルで置き換える。
    /// <para>
    /// <b>いまの内容はすべて置き換わる。</b>元に戻せないので必ず尋ねる。
    /// 置き換えたあとはアプリを立ち上げ直す。
    /// </para>
    /// </summary>
    private void Restore()
    {
        if (RestoreBackup is null)
        {
            ReportFailure("この画面からは復元できません");
            return;
        }

        if (_files.PickOpenFile("復元するバックアップを選ぶ", BackupFilter) is not { } path) return;

        if (!_files.Confirm(
                "バックアップから復元します",
                "いまの予定・タスク・設定・実働日データは、すべてファイルの内容に置き換わります。"
                + "元に戻すことはできません。\n\n"
                + RestoreSyncNotice
                + "\n\n復元したあとアプリを立ち上げ直します。"))
        {
            return;
        }

        // DB の入れ替えが絡むので Run() と同じ理由で別スレッドへは逃がさない。
        // 待機カーソルだけ出す（項目5）
        IsBusy = true;
        StatusMessage = "復元しています…";

        try
        {
            RestoreBackup(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException
                                       or SqliteException)
        {
            ReportFailure($"復元できませんでした（{FailureReason(ex)}）");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 復元の確認に添える、Google との関わりの注意。
    /// <para>
    /// 復元しても Google の側は戻らない。バックアップのあとに Google 側で消した予定・タスクは、
    /// 復元した内容に載っていても、次の同期で Google の今の状態に合わせ直される（戻ってはこない）。
    /// 知らずに押すと、戻したつもりの内容が静かに食い違う。
    /// </para>
    /// </summary>
    internal const string RestoreSyncNotice =
        "Google と結び付いた予定・タスクは、次の同期で Google の今の状態に合わせ直されます。"
        + "Google 側で消したものは戻りません。";

    private const string BackupFilter = "Kado のバックアップ (*.db)|*.db|すべてのファイル (*.*)|*.*";

    private void ImportWorkingDays()
    {
        if (_files.PickOpenFile("実働日ファイルを選ぶ", "Excel ブック (*.xlsx)|*.xlsx|すべてのファイル (*.*)|*.*")
            is not { } path) return;

        Run(path, "実働日の取り込み", stream =>
        {
            var result = _workspace.ImportWorkingDays(stream);

            var lines = new List<string>
            {
                $"バージョン: {result.Version}",
                $"実働日: {result.WorkingDays.Count} 件"
                    + $"（{result.WorkingDayRangeStart:yyyy/M/d} 〜 {result.WorkingDayRangeEnd:yyyy/M/d}）",
                $"マイルストーン: {result.Milestones.Count} 件",
            };

            if (result.Warnings.Count > 0)
            {
                lines.Add(string.Empty);
                lines.Add($"警告 {result.Warnings.Count} 件");
                lines.AddRange(result.Warnings);
            }

            return (string.Join(Environment.NewLine, lines),
                    $"実働日を取り込みました（実働日 {result.WorkingDays.Count} 件）");
        });
    }

    /// <summary>
    /// クライアント設定を取り込む。
    /// <para>
    /// クライアント ID とシークレットを手で写させない。長い文字列の写し間違いは
    /// 認可が通らない形でしか現れず、原因が分かりにくい。
    /// </para>
    /// </summary>
    private void ImportGoogleClient()
    {
        if (_googleClient is null) return;

        if (_files.PickOpenFile(
                "クライアント設定を選ぶ（client_secret_….json）",
                "Google のクライアント設定 (*.json)|*.json|すべてのファイル (*.*)|*.*")
            is not { } path) return;

        try
        {
            var options = _googleClient.Import(path);

            StatusMessage = "Google のクライアント設定を取り込みました";
            Raise(nameof(HasGoogleClient));

            // これを呼ばないと「Google に接続…」が押せないままになる
            Sync.RefreshAvailability();

            // 読み込めただけでは同期は始まらない。次に何を押すかまで書く。
            // ここで手が止まると、設定したのに使えない状態に見える
            _files.ShowReport(
                "Google の設定を取り込みました",
                $"""
                 次に、メニュー（右上の歯車）の「Google に接続…」を押してください。
                 ブラウザが開いて許可を求められます。許可すると、そのまま
                 1回目の同期が走ります。

                 クライアント ID: {options.ClientId}
                 保存先: {_googleClient.Path}

                 なお、OAuth 同意画面の公開ステータスが「テスト」のままだと、
                 更新トークンが7日で失効します。毎週つなぎ直すことになるので、
                 ご自身専用でも「本番」に切り替えてください。
                 """);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            _files.ShowReport(
                "Google 連携の準備",
                $"読み込めませんでした。{Environment.NewLine}{Environment.NewLine}{e.Message}");
        }
    }

    /// <summary>旧データを取り込む。まとめて書き込むので、先に断りを入れる。</summary>
    private void ImportLegacyBackup()
    {
        if (!_files.Confirm(
                "旧データの取り込み",
                "旧 inaCalendar のバックアップを取り込みます。\n\n" +
                "同じ識別子の予定とタスクは上書きされます。この操作は元に戻せません。"))
        {
            return;
        }

        if (_files.PickOpenFile("バックアップを選ぶ", "JSON ファイル (*.json)|*.json|すべてのファイル (*.*)|*.*")
            is not { } path) return;

        Run(path, "旧データの取り込み", stream =>
        {
            var result = _workspace.ImportLegacyBackup(stream);

            var summary = $"予定 {result.Events.Count} 件、タスク {result.Tasks.Count} 件"
                + $"（うち ToDo から変換 {result.ConvertedTaskCount} 件）";

            return ($"{result.SourceApp} v{result.SourceVersion}{Environment.NewLine}"
                    + $"{summary}{Environment.NewLine}{Environment.NewLine}{result.FormatLog()}",
                    $"旧データを取り込みました（{summary}）");
        });
    }

    /// <summary>
    /// ファイルを開いて取り込み、結果を見せる。
    /// <para>読めないファイルを選んでも落とさない。何が起きたかを出して続ける。</para>
    /// <para>
    /// 大きめのファイルだと結果が出るまで固まって見える（項目5）。ここで実際に行う
    /// 解析・反映（<c>CalendarWorkspace</c> 側）は <c>ObservableCollection</c> を
    /// UI スレッドの外から更新することになりかねず、別スレッドへ逃がすのは見送った。
    /// <see cref="IsBusy"/> を立てて画面側（<c>MainWindow</c>）に待機カーソルを
    /// 出させるだけに留める。
    /// </para>
    /// </summary>
    private void Run(string path, string title, Func<Stream, (string Report, string Status)> import)
    {
        // 取り込みは Undo に積まないので、戻れるように先に1本控える
        AutoBackupBeforeImport?.Invoke();

        IsBusy = true;
        StatusMessage = $"{title}を実行しています…";

        _workspace.Log?.Invoke($"{title}: 開始（{Path.GetFileName(path)}）");

        try
        {
            using var stream = File.OpenRead(path);
            var (report, status) = import(stream);

            RefreshViews();
            StatusMessage = status;
            _files.ShowReport(title, report);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
                                  or FormatException or InvalidDataException
                                  or InvalidOperationException or JsonException
                                  or SqliteException)
        {
            // 「実行しています…」を出しっぱなしにしない。
            // 書き込み先のデータベースが書けない（ディスクいっぱい・ロック）ときは SqliteException
            var reason = FailureReason(e);

            _workspace.Log?.Invoke($"{title}: 失敗。{e.GetType().Name}: {e.Message}（{Path.GetFileName(path)}）");
            ReportFailure($"{title}に失敗しました（{reason}）");
            _files.ShowReport(title, $"取り込めませんでした。{Environment.NewLine}{Environment.NewLine}{reason}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ------------------------------------------------------------------
    // 予定とタスクの編集。どれも CalendarWorkspace を通すので Undo が効く
    // ------------------------------------------------------------------

    /// <summary>いまの時刻。新しい予定の既定の開始時刻を決めるのに使う。</summary>
    private TimeOnly NowTime => TimeOnly.FromDateTime(_clock.GetLocalNow().DateTime);

    /// <summary>選択している日に予定を足す。</summary>
    // ------------------------------------------------------------------
    // ドラッグで動かす
    //
    // 掴んで落とすのと、編集画面で日付を打ち直すのとでは手数が違う。
    // Ctrl を押しながらなら複製。どちらも Undo を通る
    // ------------------------------------------------------------------

    /// <summary>
    /// 予定を別の日へ移す。時刻はそのまま。<paramref name="copy"/> なら複製する。
    /// <para>月ビューのように、何日の予定かだけを変えるときに使う。</para>
    /// </summary>
    /// <returns>動かしたら true。</returns>
    public bool MoveEventTo(string? id, DateOnly date, bool copy = false) =>
        MoveEvent(id, date, TimeChange.Keep, null, copy);

    /// <summary>予定を別の日時へ移す。長さは保つ。終日だったものは1時間ぶんになる。</summary>
    /// <returns>動かしたら true。</returns>
    public bool MoveEventToTime(string? id, DateOnly date, TimeOnly start, bool copy = false) =>
        MoveEvent(id, date, TimeChange.SetTo, start, copy);

    /// <summary>予定を終日に変えて別の日へ移す。</summary>
    /// <returns>動かしたら true。</returns>
    public bool MoveEventToAllDay(string? id, DateOnly date, bool copy = false) =>
        MoveEvent(id, date, TimeChange.Clear, null, copy);

    /// <summary>移動のときに時刻をどう扱うか。</summary>
    private enum TimeChange
    {
        /// <summary>そのまま。</summary>
        Keep,

        /// <summary>指定した時刻に置く。</summary>
        SetTo,

        /// <summary>時刻を外して終日にする。</summary>
        Clear,
    }

    /// <summary>
    /// 予定を動かす。
    /// <para>
    /// 期間のある予定は長さ（日数）を保つ。時刻を置くときは、その予定の長さ（時間）も保つ。
    /// </para>
    /// <para>
    /// 休業日と特別出勤は動かせない。識別子にその日付が入っていて、取り込んだ実働日
    /// データが決めるものだから。仕様期限などのラベルは動かせる。
    /// </para>
    /// <para>
    /// 繰り返しを持つ予定も動かせない。<see cref="CalendarEvent.Recurrence"/> が
    /// 空でないもの（展開されたどの回でも、開始日は同じ予定を指す）を対象にする。
    /// 開始日だけを動かすと <c>BYDAY</c> 等の規則がそのまま残り、条件に合わない日へ
    /// 落とすとその回が出ず、それ以前の回まで消えたように見えるため。
    /// </para>
    /// </summary>
    /// <returns>動かしたら true。</returns>
    private bool MoveEvent(string? id, DateOnly date, TimeChange change, TimeOnly? start, bool copy) => Guard(() => MoveEventCore(id, date, change, start, copy), false);

    private bool MoveEventCore(string? id, DateOnly date, TimeChange change, TimeOnly? start, bool copy)
    {
        if (id is not { Length: > 0 } || _workspace.Events.Find(id) is not { } found) return false;

        // 休業日と特別出勤はマスの色を決める印で、識別子にその日付が入っている。
        // 動かすと取り込んだ実働日データと食い違う。仕様期限などのラベルは動かせる
        if (CalendarWorkspace.IsClosedDayId(found.Id) || CalendarWorkspace.IsOpenDayId(found.Id))
        {
            ReportFailure("休業日と特別出勤は実働日データが決めるので、動かせません");
            return false;
        }

        // 読み取り専用のカレンダーには送れない。複製で入れても、その複製先が
        // 書けないままなので、複製かどうかに関わらず止める
        if (UnsendableMessage(found) is { } unsendable)
        {
            ReportFailure(unsendable);
            return false;
        }

        // 向こうで変えられない予定は動かさない。ここで動かしても伝わらず、
        // 画面と Google とで日付が食い違うだけ。複製は元を触らないので通す
        if (!copy && IsLocked(found))
        {
            ReportFailure(LockedMessage);
            return false;
        }

        // 繰り返し予定はドラッグでは動かせない。開始日だけを動かすと BYDAY 等の
        // 規則がそのまま残り、条件に合わない日へ落とすとその回が出ず、それ以前の
        // 回まで消えたように見える（要件が固まるまでの最小限の安全策）。
        // 複製でも規則をそのまま引き継ぐと複製先で同じことが起きるので、
        // copy かどうかに関わらず止める。「この回だけ／以降／すべて」を選ばせる
        // 仕組みは次の版で用意する
        //
        // Kado では表せない繰り返し（RDATE など）の予定も同じ。こちらでは Recurrence が空だが、
        // 向こうでは繰り返しの予定で、開始日だけを動かすと系列の開始がずれる
        if (found.IsRecurring || EventMapper.HoldsUnrepresentableRecurrence(found))
        {
            ReportFailure("繰り返しの予定は編集画面から変えてください");
            return false;
        }

        var length = found.EndDate is { } end ? end.DayNumber - found.Date.DayNumber : 0;
        var moved = found with
        {
            Date = date,
            EndDate = found.EndDate is null ? null : date.AddDays(length),
        };

        moved = change switch
        {
            TimeChange.SetTo when start is { } at => PlaceAt(found, moved, date, at),
            TimeChange.Clear => moved with { StartTime = null, EndTime = null },
            _ => moved,
        };

        // 時刻だけを動かしたときは、日付が同じでも動かしたことになる
        if (moved.Date == found.Date && moved.StartTime == found.StartTime
            && moved.EndTime == found.EndTime && !copy)
        {
            return false;
        }

        if (!copy)
        {
            if (!_workspace.UpdateEvent(moved)) return false;

            StatusMessage = "予定を移しました";
            return true;
        }

        // 複製は向こうにまだ無いものとして作る。相手側の識別子を引き継ぐと、
        // 次の同期で元の予定のほうが書き換わる
        _workspace.AddEvent(moved with
        {
            Id = Guid.NewGuid().ToString("N")[..15],
            GoogleEventId = null,
            GoogleRaw = null,
            GoogleUpdated = null,
            GoogleCalendarId = null,
            GoogleMissing = false,
        });

        StatusMessage = "予定を複製しました";
        return true;
    }

    /// <summary>
    /// 時刻を置き直した予定を組み立てる。
    /// <para>
    /// 長さを<b>日付込み</b>（開始日時〜終了日時）で保ち、動かしたあとの終了日と終了時刻を計算し直す。
    /// 2時間の予定を 23:00 に落としたときは、終了を翌日の 01:00 にする。その日の終わりで止めると、
    /// 長さが黙って縮む。日をまたぐ時刻つきの予定は、週・日の時間軸にそのまま出せる。
    /// </para>
    /// <para>
    /// 時刻を持たない予定（終日）を時間軸へ落としたときは、長さを1時間として扱う
    /// （<see cref="LengthOf"/>）。
    /// </para>
    /// </summary>
    private static CalendarEvent PlaceAt(CalendarEvent found, CalendarEvent moved, DateOnly date, TimeOnly at)
    {
        var length = LengthOf(found);

        // 日をまたぐ予定は、終了日を含めて測る。時刻だけで測ると終わりが始まりより前になる
        if (found.StartTime is { } from && found.EndTime is { } to &&
            found.EndDate is { } lastDate && lastDate > found.Date)
        {
            var spanned = lastDate.ToDateTime(to) - found.Date.ToDateTime(from);

            if (spanned > TimeSpan.Zero) length = spanned;
        }

        var end = date.ToDateTime(at) + length;
        var endDate = DateOnly.FromDateTime(end);

        return moved with
        {
            StartTime = at,
            EndDate = endDate > date ? endDate : null,
            EndTime = TimeOnly.FromDateTime(end),
        };
    }

    /// <summary>予定の長さ。時刻を持たない予定は1時間として扱う。</summary>
    private static TimeSpan LengthOf(CalendarEvent value) =>
        value.StartTime is { } from && value.EndTime is { } to && to > from
            ? to.ToTimeSpan() - from.ToTimeSpan()
            : TimeSpan.FromHours(1);

    /// <summary>タスクの期限を別の日へ移す。<paramref name="copy"/> なら複製する。</summary>
    /// <returns>動かしたら true。</returns>
    public bool MoveTaskTo(string? id, DateOnly date, bool copy = false) => Guard(() => MoveTaskToCore(id, date, copy), false);

    private bool MoveTaskToCore(string? id, DateOnly date, bool copy = false)
    {
        if (id is not { Length: > 0 } || _workspace.Tasks.Find(id) is not { } found) return false;
        if (found.Due == date && !copy) return false;

        var moved = found with { Due = date };

        if (!copy)
        {
            if (!_workspace.SetTaskDue(found.Id, date)) return false;

            StatusMessage = "タスクの期限を移しました";
            return true;
        }

        // 複製先の日付で、暦どおりの繰り返し（毎週の曜日・毎月の日など）を指定し直す。
        // 元のままだと、複製を完了にしたとき次の回が元の曜日・日付で作られる
        moved = TaskRepeating.Normalize(moved, found);

        _workspace.AddTask(moved with
        {
            Id = Guid.NewGuid().ToString("N")[..15],
            GoogleTaskId = null,
            GoogleTaskListId = null,
            GoogleRaw = null,
            GoogleUpdated = null,
            GoogleMissing = false,
            ParentId = null,
            Position = null,
        });

        StatusMessage = "タスクを複製しました";
        return true;
    }

    /// <summary>
    /// 向こうで内容を変えられない予定か。
    /// <para>
    /// メールから起こされた予約（美容室やホテルなど）、誕生日、勤務場所がこれにあたる。
    /// <b>読むだけにする。</b>こちらで変えても向こうへは伝わらず、画面と Google とで
    /// 食い違うだけになる。消すことはできるので、削除は止めない。
    /// </para>
    /// </summary>
    public static bool IsLocked(CalendarEvent value) => EventMapper.IsLocked(value);

    private const string LockedMessage =
        "この予定は Google 側で作られたもので、ここからは変えられません（削除はできます）";

    /// <summary>
    /// 読み取り専用のカレンダーに入っている予定か。
    /// <para>
    /// 送信は止まるので Google 側は無傷だが、こちらだけ変わって食い違い、しかも
    /// 何も知らされないのでは不親切。編集・削除・ドラッグの手前でここを見て、
    /// <see cref="StatusMessage"/> で理由を伝える。判定は <see cref="CalendarSource.IsReadOnly"/>
    /// に1箇所にまとめてあり、同期処理（<c>GoogleSyncService</c>）もここを見る。
    /// </para>
    /// </summary>
    private bool IsInReadOnlyCalendar(CalendarEvent value) =>
        value.CalendarId is { Length: > 0 } id &&
        _workspace.Sources.FindCalendar(id) is { IsReadOnly: true };

    private const string ReadOnlyCalendarMessage =
        "このカレンダーは読み取り専用のため、変えられません（Google から受け取った予定は削除もできません）";

    private const string DetachedCalendarMessage =
        "このカレンダーは Google の一覧から外れているため、変えられません（手元からの削除はできます）";

    /// <summary>
    /// 送れないカレンダー（読み取り専用・Google から外れた）に入っている予定を、変えさせない理由。
    /// 送れるなら null。
    /// <para>
    /// 変えても Google へは伝わらず、こちらだけ食い違う。「Google から外れた」カレンダーは
    /// 同期が止まっているので、同じく変えさせない。見ることと、手元だけの削除はできる
    /// （<see cref="CanDeleteLocallyOnly"/>）。
    /// </para>
    /// </summary>
    private string? UnsendableMessage(CalendarEvent value)
    {
        if (value.CalendarId is not { Length: > 0 } id || _workspace.Sources.FindCalendar(id) is not { } calendar)
        {
            return null;
        }

        if (calendar.IsDetached) return DetachedCalendarMessage;

        return calendar.IsReadOnly ? ReadOnlyCalendarMessage : null;
    }

    /// <summary>
    /// 手元だけで削除してよい予定か（Google には何も送らない）。
    /// <para>
    /// 「Google から外れた」カレンダーの中身はすべて。読み取り専用のカレンダーでは、まだ Google に
    /// 一度も送っていない予定（1行入力などで入ってしまい、送れずに残ったもの）だけ。Google から受け取った
    /// 予定を手元だけ消しても、Google には残るので、これまでどおり止める。
    /// </para>
    /// </summary>
    private bool CanDeleteLocallyOnly(CalendarEvent value)
    {
        if (value.CalendarId is not { Length: > 0 } id || _workspace.Sources.FindCalendar(id) is not { } calendar)
        {
            return false;
        }

        return calendar.IsDetached || (calendar.IsReadOnly && value.GoogleEventId is not { Length: > 0 });
    }

    private void AddEvent() => Guard(AddEventCore);

    private void AddEventCore()
    {
        var editor = new EventEditorViewModel(
            SelectedDate, CalendarChoicesFor(null), NowTime, QuickCalendarId,
            _attachmentUploader, _files, _links);
        if (!ShowUntilSaved(() => _editors.ShowEventEditor(editor), () => _workspace.AddEvent(editor.ToModel()))) return;

        StatusMessage = "予定を追加しました";
    }

    /// <summary>
    /// 時間軸のマスをダブルクリックして、時刻つきで予定を足す（項目2）。
    /// <para>
    /// 押した位置から15分刻みに丸めた時刻は <c>TimelineColumnView.TimeAt</c> がすでに
    /// 出しているので、ここでは受け取るだけ。長さは既定の1時間のまま、開始を
    /// 動かすと終了も付いてくる（<c>EventEditorViewModel.StartTimeText</c>）。
    /// </para>
    /// </summary>
    public void AddEventAt(DateOnly date, TimeOnly time) => Guard(() => AddEventAtCore(date, time));

    private void AddEventAtCore(DateOnly date, TimeOnly time)
    {
        SelectedDate = date;

        var editor = new EventEditorViewModel(
            date, CalendarChoicesFor(null), defaultCalendarId: QuickCalendarId,
            uploader: _attachmentUploader, dialogs: _files, links: _links)
        {
            StartTimeText = TimeInput.Format(time),
        };

        if (!ShowUntilSaved(() => _editors.ShowEventEditor(editor), () => _workspace.AddEvent(editor.ToModel()))) return;

        StatusMessage = "予定を追加しました";
    }

    private void EditEvent(DayEventViewModel? target) => EditEventBy(target?.Id);

    /// <summary>
    /// 識別子だけで予定を開く。
    /// <para>
    /// 月ビューのマスに並ぶ予定は右ペインの行とは別の型なので、識別子で受ける。
    /// 画面ごとに同じ処理を書くと、片方だけ直し忘れる。
    /// </para>
    /// </summary>
    private void EditEventBy(string? id) => Guard(() => EditEventByCore(id));

    private void EditEventByCore(string? id)
    {
        if (id is not { Length: > 0 }) return;

        // 表示用の複製ではなく保存されている内容を直す。繰り返しの展開を書き戻さないため
        if (_workspace.Events.Find(id) is not { } stored) return;

        // 編集できない予定（読み取り専用のカレンダー・Google 側で変えられないもの）は、保存しても
        // 向こうへ伝わらず、こちらだけ食い違う。編集画面は開かず、読み取り専用の画面で中身だけ見せる
        // （右クリックの「詳細を見る」。理由は画面の上に出る）。保存も削除もできない
        if (EditBlockReason(stored) is { } readOnlyReason)
        {
            _editors.ShowEventEditor(new EventEditorViewModel(
                stored, CalendarChoicesFor(stored), _attachmentUploader, _files, _links,
                readOnlyReason: readOnlyReason));
            return;
        }

        var editor = new EventEditorViewModel(
            stored, CalendarChoicesFor(stored), _attachmentUploader, _files, _links);

        while (true)
        {
            if (!_editors.ShowEventEditor(editor))
            {
                // 編集画面の「削除」から閉じたときは、保存はされていないが削除は行う
                if (editor.Deleted) DeleteEventBy(id);
                return;
            }

            // 裏の同期は編集画面を開いている間も走る。保存の前に、開いた時点と今を見比べる
            switch (EditConflict.Check(stored, _workspace.Events.Find(id)))
            {
                case EditConflictKind.Deleted:
                    // 行を作り直すと、Google が消したものを手元だけが生き返らせてしまう
                    ReportFailure("編集中にこの予定が Google 側で消えたため、保存しませんでした");
                    return;

                case EditConflictKind.GoogleChanged
                    when !_editors.ConfirmOverwrite(
                        "予定の保存", "編集中に Google 側でこの予定が変わりました。こちらの内容で上書きしますか？"):
                    // いいえ。同じ入力のまま編集画面に戻る
                    continue;
            }

            // Google との結び付きは、保存の時点の最新の行から採られる（UpdateEventEdit）
            bool saved;
            try
            {
                saved = _workspace.UpdateEvent(editor.ToModel());
            }
            catch (SqliteException ex)
            {
                // 書けなかった。同じ入力のまま編集画面に戻り、直して保存し直せるようにする
                ReportSaveFailure(ex);
                continue;
            }

            if (saved && editor.RecreateRequested) _workspace.RecreateEventOnGoogle(id);
            if (saved && editor.RetryPushRequested) _workspace.RetryEventPush(id);

            ReportResult(saved, "予定を変更しました", "予定が見つかりませんでした");
            return;
        }
    }

    /// <summary>
    /// 予定を削除する。
    /// <para>
    /// 確認ダイアログは出さない。Undo（Ctrl＋Z、ステータス行の「元に戻す」）で
    /// 戻せるので、1クリックごとに尋ねるのは二重の手間になる。
    /// </para>
    /// </summary>
    private void DeleteEvent(DayEventViewModel? target) => DeleteEventBy(target?.Id);

    /// <inheritdoc cref="EditEventBy"/>
    private void DeleteEventBy(string? id) => Guard(() => DeleteEventByCore(id));

    private void DeleteEventByCore(string? id)
    {
        if (id is not { Length: > 0 }) return;

        // Google 側で内容を変えられない予定（メールから起こされた予約など）は
        // 消すことができる（LockedMessage 参照）が、読み取り専用のカレンダーは
        // それ自体に書き込めないので、削除も止める
        if (_workspace.Events.Find(id) is { } target && UnsendableMessage(target) is { } unsendable)
        {
            // すでに入ってしまった送れない予定は、手元だけで消せる。Google には何も送らない
            // （削除の記録を残さない）。残したままだと、見えるのに消せない予定になる
            if (CanDeleteLocallyOnly(target))
            {
                ReportResult(
                    _workspace.DeleteEventLocally(id),
                    "予定を手元だけで削除しました（Google には何も送りません）", "予定が見つかりませんでした");
                return;
            }

            ReportFailure(unsendable);
            return;
        }

        // 繰り返しの回を選ばず、系列ごと消える。1回のつもりで押すと、先の回まで全部消えるので、
        // 消す前に確かめる（右クリック・Delete キー・編集画面の削除のどれから来ても、ここを通る）。
        // 繰り返しでない予定は、今までどおり確認なし（元に戻すで戻せる）
        // （Kado では表せない繰り返しの予定も、向こうでは繰り返しの予定）
        var isRecurring = _workspace.Events.Find(id) is { } found &&
                          (found.IsRecurring || EventMapper.HoldsUnrepresentableRecurrence(found));

        if (isRecurring && !_editors.Confirm(
                "繰り返しの予定の削除", RecurringDeleteMessage, "削除", "キャンセル")) return;

        ReportResult(
            _workspace.DeleteEvent(id),
            isRecurring ? "繰り返しの予定をすべての回、削除しました" : "予定を削除しました",
            "予定が見つかりませんでした");
    }

    /// <summary>繰り返しの予定を消す前の確認の文。</summary>
    public const string RecurringDeleteMessage = "繰り返しの予定を、すべての回、削除します。";

    /// <inheritdoc cref="EditEventBy"/>
    private void EditTaskBy(string? id) => Guard(() => EditTaskByCore(id));

    private void EditTaskByCore(string? id)
    {
        if (id is not { Length: > 0 } || _workspace.Tasks.Find(id) is not { } stored) return;

        var editor = new TaskEditorViewModel(
            stored, TaskListChoicesFor(stored), _today,
            hasChildren: TaskMapper.HasChildren(stored, _workspace.Tasks.All()),
            dialogs: _files, links: _links);

        while (true)
        {
            if (!_editors.ShowTaskEditor(editor))
            {
                // 編集画面の「削除」から閉じたときは、保存はされていないが削除は行う
                if (editor.Deleted) DeleteTaskBy(id);
                return;
            }

            // 予定と同じ。保存の前に、開いた時点と今を見比べる
            switch (EditConflict.Check(stored, _workspace.Tasks.Find(id)))
            {
                case EditConflictKind.Deleted:
                    ReportFailure("編集中にこのタスクが Google 側で消えたため、保存しませんでした");
                    return;

                case EditConflictKind.GoogleChanged
                    when !_editors.ConfirmOverwrite(
                        "タスクの保存", "編集中に Google 側でこのタスクが変わりました。こちらの内容で上書きしますか？"):
                    continue;
            }

            bool saved;
            DateOnly? nextRepeatDue;
            try
            {
                saved = _workspace.UpdateTask(editor.ToModel(), out nextRepeatDue, _today, _weekStart);
            }
            catch (SqliteException ex)
            {
                // 予定と同じ。同じ入力のまま編集画面に戻る
                ReportSaveFailure(ex);
                continue;
            }

            if (saved && editor.RecreateRequested) _workspace.RecreateTaskOnGoogle(id);
            if (saved && editor.RetryPushRequested) _workspace.RetryTaskPush(id);

            // 編集画面で完了にして保存したときも、繰り返しの次の回が作られる（CalendarWorkspace.UpdateTask）
            if (!saved) ReportFailure("タスクが見つかりませんでした");
            else
            {
                StatusMessage = nextRepeatDue is { } next
                    ? $"タスクを完了にしました。{NextRepeatText(next)}"
                    : "タスクを変更しました";
            }
            return;
        }
    }

    /// <inheritdoc cref="EditEventBy"/>
    private void DeleteTaskBy(string? id) => Guard(() => DeleteTaskByCore(id));

    private void DeleteTaskByCore(string? id)
    {
        if (id is not { Length: > 0 }) return;

        ReportResult(_workspace.DeleteTask(id), "タスクを削除しました", "タスクが見つかりませんでした");
    }

    // ------------------------------------------------------------------
    // リンクと添付を開く（右クリックメニュー）
    //
    // 何を開いてよいかの決まりと起動は LinkLauncher が持つ。ここは結果を
    // ステータス行に出すだけ。読むだけの機能なので、Google には何も送らない
    // ------------------------------------------------------------------

    /// <summary>
    /// 右クリックメニューの「添付を開く」の子メニュー。
    /// <para>
    /// 子メニューの項目は、親の項目と違って <c>ContextMenu</c> をたどれず本体を引けない
    /// （別のポップアップに出る）。そこで、押したときのコマンドと渡すものを、ここで項目に
    /// 持たせて渡す。予定の添付とタスクの場所で、起こすコマンドが違う。
    /// </para>
    /// </summary>
    public IReadOnlyList<OpenMenuItem> AttachmentMenuItems(OpenTargets? targets)
    {
        if (targets is null) return [];

        return targets.Attachments
            .Select(item => item.Target switch
            {
                EventAttachment attachment => new OpenMenuItem(item.Label, OpenEventAttachmentCommand, attachment),
                TaskAttachment attachment => new OpenMenuItem(item.Label, OpenTaskAttachmentCommand, attachment),
                _ => null,
            })
            .OfType<OpenMenuItem>()
            .ToArray();
    }

    private void OpenLink(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;

        Report(_links.OpenWeb(url));
    }

    private void OpenEventAttachment(EventAttachment? attachment)
    {
        if (attachment is null) return;

        Report(_links.OpenAttachment(attachment));
    }

    /// <summary>
    /// タスクのファイルの場所を開く。結果は <see cref="StatusMessage"/> に出る。
    /// <para>
    /// 存在の確認が共有フォルダで長くかかることがあるので非同期（<see cref="LinkLauncher.OpenPathAsync"/>）。
    /// 完了まで待てるよう、テストにも公開してある。
    /// </para>
    /// </summary>
    public async Task OpenTaskAttachmentAsync(TaskAttachment? attachment)
    {
        if (attachment is null) return;

        Report(await _links.OpenPathAsync(attachment.Path).ConfigureAwait(true));
    }

    /// <summary>
    /// 画面から呼ぶ入口。<c>async void</c> にせず、漏れた例外はここで文言にして止める
    /// （通信・ファイルを伴う入口は、アプリごと終わらせないため。docs/README.md）。
    /// </summary>
    private async Task OpenTaskAttachmentSafelyAsync(TaskAttachment? attachment)
    {
        try
        {
            await OpenTaskAttachmentAsync(attachment).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportFailure($"開けませんでした（{ex.Message}）");
        }
    }

    /// <summary>開けなかったとき、または伝えることがあるときだけ、ステータス行に出す。</summary>
    private void Report(LaunchResult result)
    {
        if (result.Message is { } message) ReportResult(result.Opened, message, message);
    }

    /// <summary>選択している日を期限にしてタスクを足す。</summary>
    private void AddTask() => Guard(AddTaskCore);

    private void AddTaskCore()
    {
        var editor = new TaskEditorViewModel(
            SelectedDate, TaskListChoicesFor(null), _today, SourceLists.DefaultTaskList?.Id,
            dialogs: _files, links: _links);
        if (!ShowUntilSaved(() => _editors.ShowTaskEditor(editor), () => _workspace.AddTask(editor.ToModel()))) return;

        StatusMessage = "タスクを追加しました";
    }

    /// <summary>日を指定して予定を作る。工程逆算の行から呼ぶ。</summary>
    private void CreateEventOn(DateOnly date) => Guard(() => CreateEventOnCore(date));

    private void CreateEventOnCore(DateOnly date)
    {
        var editor = new EventEditorViewModel(
            date, CalendarChoicesFor(null), NowTime, QuickCalendarId, _attachmentUploader, _files, _links);
        if (!ShowUntilSaved(() => _editors.ShowEventEditor(editor), () => _workspace.AddEvent(editor.ToModel()))) return;

        StatusMessage = "予定を追加しました";
    }

    /// <summary>日を指定してタスクを作る。工程逆算の行から呼ぶ。</summary>
    private void CreateTaskOn(DateOnly date) => Guard(() => CreateTaskOnCore(date));

    private void CreateTaskOnCore(DateOnly date)
    {
        var editor = new TaskEditorViewModel(
            date, TaskListChoicesFor(null), _today, SourceLists.DefaultTaskList?.Id,
            dialogs: _files, links: _links);
        if (!ShowUntilSaved(() => _editors.ShowTaskEditor(editor), () => _workspace.AddTask(editor.ToModel()))) return;

        StatusMessage = "タスクを追加しました";
    }

    private void EditTask(TaskListItemViewModel? target)
    {
        if (target is null) return;

        EditTaskBy(target.Id);
    }

    private void DeleteTask(TaskListItemViewModel? target) => Guard(() => DeleteTaskCore(target));

    private void DeleteTaskCore(TaskListItemViewModel? target)
    {
        if (target is null) return;

        ReportResult(_workspace.DeleteTask(target.Id), "タスクを削除しました", "タスクが見つかりませんでした");
    }

    /// <summary>チェックの入り切り。画面を開かずに切り替えられる。</summary>
    private void ToggleTaskDone(TaskListItemViewModel? target) => Guard(() => ToggleTaskDoneCore(target));

    private void ToggleTaskDoneCore(TaskListItemViewModel? target)
    {
        if (target is null || _workspace.ToggleTask(target.Id, _today, _weekStart) is not { } result) return;

        StatusMessage = ToggledMessage(result);
    }

    /// <summary>
    /// 完了を切り替えた結果の知らせ。繰り返しのタスクを完了にして次の回を作ったときは、その期限も伝える。
    /// </summary>
    private static string ToggledMessage(TaskToggleResult result) => result switch
    {
        { IsDone: false } => "タスクの完了を取り消しました",
        { NextDue: { } next } => $"タスクを完了にしました。{NextRepeatText(next)}",
        _ => "タスクを完了にしました",
    };

    /// <summary>「次は 10/13(月)」。繰り返しの次の回の期限を知らせる。</summary>
    private static string NextRepeatText(DateOnly next) => $"次は {next.Month}/{next.Day}({Weekday(next)})";

    /// <summary>
    /// 月・週・日ビューのタスクチップの右クリックメニューから、完了を切り替える。
    /// <para><see cref="ToggleTaskDone"/> と同じ動きを、<see cref="ScheduledTask"/> を持つ側にも提供する。</para>
    /// </summary>
    private void ToggleTaskChipDone(ScheduledTask? target) => Guard(() => ToggleTaskChipDoneCore(target));

    private void ToggleTaskChipDoneCore(ScheduledTask? target)
    {
        if (target is null || _workspace.ToggleTask(target.Id, _today, _weekStart) is not { } result) return;

        StatusMessage = ToggledMessage(result);
    }

    // ------------------------------------------------------------------
    // タスクの並べ替え（項目「タスクの並び替え」）
    //
    // 同じ期限日（期限なしなら期限なしどうし）のタスクどうしでだけ入れ替えられる。
    // 期限日をまたぐ移動はしない。期限日が並びを決めているので、またぐと話が
    // 合わなくなる（期限日を書き換えたいなら編集画面から）。
    //
    // Google へは送らない。Google Tasks の並びは move API でしか変えられず、
    // こちらの都合の並びを向こうへ押し付ける話でもないため（要件どおり）。
    // ------------------------------------------------------------------

    /// <summary>
    /// ドラッグで、<paramref name="moved"/> を <paramref name="target"/> の位置へ入れる。
    /// <para>並び順は左パネルの <see cref="MoveSource"/> と同じ考え方（抜いてから挿す）。</para>
    /// </summary>
    /// <param name="above">true なら target の上、false なら下に入れる。</param>
    /// <returns>実際に動いたら true。</returns>
    public bool MoveTask(TaskListItemViewModel? moved, TaskListItemViewModel? target, bool above = true)
    {
        if (!CanMoveTask(moved, target)) return false;

        var ids = TaskGroupIds(moved!.Task.Due);
        if (!ids.Remove(moved.Id)) return false;

        var to = ids.IndexOf(target!.Id);
        if (to < 0) return false;

        ids.Insert(above ? to : to + 1, moved.Id);

        _workspace.Tasks.SetOrder(ids);
        RefreshViews();

        StatusMessage = $"「{moved.Title}」の位置を変えました";
        return true;
    }

    /// <summary>並べ替えとして成り立つ組み合わせか。期限日をまたぐ移動は認めない。</summary>
    public bool CanMoveTask(TaskListItemViewModel? moved, TaskListItemViewModel? target) =>
        moved is not null && target is not null &&
        !ReferenceEquals(moved, target) &&
        moved.Task.Due == target.Task.Due;

    /// <summary>右クリックメニューの「上へ／下へ移動」。隣（同じ期限日）と入れ替える。</summary>
    private void MoveTaskInGroup(TaskListItemViewModel? target, bool up)
    {
        if (target is null) return;

        var ids = TaskGroupIds(target.Task.Due);
        var index = ids.IndexOf(target.Id);
        var neighbor = up ? index - 1 : index + 1;

        if (index < 0 || neighbor < 0 || neighbor >= ids.Count) return;

        (ids[index], ids[neighbor]) = (ids[neighbor], ids[index]);

        _workspace.Tasks.SetOrder(ids);
        RefreshViews();

        StatusMessage = up ? $"「{target.Title}」を上へ移しました" : $"「{target.Title}」を下へ移しました";
    }

    /// <summary>グループの端にいて動かせないときは、メニューを無効にする。</summary>
    private bool CanMoveTaskInGroup(TaskListItemViewModel? target, bool up)
    {
        if (target is null) return false;

        var ids = TaskGroupIds(target.Task.Due);
        var index = ids.IndexOf(target.Id);

        return index >= 0 && (up ? index > 0 : index < ids.Count - 1);
    }

    /// <summary>
    /// 同じ期限日（<paramref name="due"/> が null なら期限なしどうし）のタスクの識別子を、
    /// いまの並び順のまま返す。
    /// <para>
    /// 右ペインにいま出ている並び（<see cref="SelectedDayViewModel.Tasks"/> ／
    /// <see cref="SelectedDayViewModel.NoDueTasks"/>）を基準にする。完了済みで他の日にしか
    /// 出てこないタスク（<see cref="SelectedDayViewModel.Tasks"/> の絞り込みを見よ）は
    /// 対象に入らないが、それらは並び替えの操作自体からも見えないので実害は無い。
    /// </para>
    /// </summary>
    private List<string> TaskGroupIds(DateOnly? due) =>
        (due is null ? SelectedDay.NoDueTasks : SelectedDay.Tasks.Where(t => t.Task.Due == due))
            .Select(t => t.Id)
            .ToList();

    /// <summary>
    /// 編集画面に出すカレンダーの候補。名前で選ばせ、保存するのは ID。
    /// <para>
    /// 通知の既定（<see cref="SourceListItemViewModel.Notifies"/>）も添える。予定の編集画面が
    /// 「カレンダーに従う（知らせる／知らせない）」を出すのに使う（実機の報告）。
    /// </para>
    /// </summary>
    private IReadOnlyList<SourceChoice> CalendarNames =>
        SourceLists.Calendars.Select(c => new SourceChoice(c.Id, c.Name, c.Notifies)).ToArray();

    private IReadOnlyList<SourceChoice> TaskListNames =>
        SourceLists.TaskLists.Select(t => new SourceChoice(t.Id, t.Name)).ToArray();

    /// <summary>
    /// 編集画面に出すカレンダーの候補。<see cref="CalendarNames"/> を、その予定にとって
    /// 「移し先」として選んでよいものだけに絞る。
    /// <para>
    /// 読み取り専用のカレンダーはどの予定であっても選べない。送信は止まる
    /// （<see cref="IsInReadOnlyCalendar"/>）ので、選べてしまっても保存できるのに
    /// 相手へは伝わらず、気づかないまま食い違う。
    /// </para>
    /// <para>
    /// すでに Google と結び付いている予定（<paramref name="existing"/> が
    /// <c>GoogleEventId</c> を持つ）は、ローカルだけのカレンダーも選べない。選べると、
    /// 保存した時点で Google 側の予定がこちらの管理から外れる（消さずに残るが、
    /// 二重に残ったまま気づけなくなる）。ローカルの予定を Google 連携のカレンダーへ
    /// 新しく入れる分には、これまでどおり選べる（新規作成として送られる）。
    /// </para>
    /// <para>
    /// 実働日のカレンダー（<see cref="CalendarWorkspace.IsWorkingDayCalendarId"/>）は、
    /// この絞り込みの対象にしない。実働日データは編集画面ではなく別の仕組み
    /// （<c>WriteWorkingDayEvents</c>）で書き込んでいて、今のところこの一覧の扱いは
    /// 変えていない。
    /// </para>
    /// <para>いま実際に入っているカレンダーは、絞り込みに関わらず必ず候補に残す。</para>
    /// </summary>
    private IReadOnlyList<SourceChoice> CalendarChoicesFor(CalendarEvent? existing)
    {
        var isGoogleLinked = existing?.GoogleEventId is { Length: > 0 };
        var currentId = existing?.CalendarId;

        return SourceLists.Calendars
            .Where(c =>
                string.Equals(c.Id, currentId, StringComparison.Ordinal) ||
                _workspace.IsWorkingDayCalendarId(c.Id) ||
                // 読み取り専用と「Google から外れた」ものは、入れても送れない
                (c.CanReceive && (!isGoogleLinked || c.IsGoogle)))
            .Select(c => new SourceChoice(c.Id, c.Name, c.Notifies))
            .ToArray();
    }

    /// <summary>
    /// 編集画面に出すタスクリストの候補。<see cref="CalendarChoicesFor"/> と同じ考え方。
    /// <para>Google Tasks のリストに読み取り専用は無いので、絞るのは入れ先だけ。</para>
    /// </summary>
    private IReadOnlyList<SourceChoice> TaskListChoicesFor(TaskItem? existing)
    {
        var isGoogleLinked = existing?.GoogleTaskId is { Length: > 0 };
        var currentId = existing?.TaskListId;

        return SourceLists.TaskLists
            .Where(t => string.Equals(t.Id, currentId, StringComparison.Ordinal) ||
                        (t.CanReceive && (!isGoogleLinked || t.IsGoogle)))
            .Select(t => new SourceChoice(t.Id, t.Name))
            .ToArray();
    }

    private void Undo() => Guard(UndoCore);

    private void UndoCore()
    {
        if (_workspace.UndoLast() is { } description) StatusMessage = $"{description}を元に戻しました";
    }

    private void Redo() => Guard(RedoCore);

    private void RedoCore()
    {
        if (_workspace.RedoLast() is { } description) StatusMessage = $"{description}をやり直しました";
    }

    /// <summary>
    /// いまの時刻を伝える。週・日ビューの現在時刻の線が動く。
    /// <para>
    /// 日付が変わっていたら「今日」も差し替える。起動しっぱなしで日をまたぐため。
    /// 選んでいた日が前の「今日」だったときは、選択も新しい今日へ連れていく
    /// （<see cref="GoToToday"/>）。別の日を選んでいたら、見ている途中で動かさない。
    /// </para>
    /// </summary>
    public void UpdateNow(DateTime now)
    {
        var date = DateOnly.FromDateTime(now);
        if (date != _today)
        {
            // 差し替える前に見る。差し替えたあとでは、選択日が無いときの
            // 既定（今日）まで新しい日になってしまい、取り違える
            var followsToday = SelectedDate == _today;

            Today = date;

            // 年・一覧は作ってあるものだけ、「今日」の差し替えで作り直され、
            // GoToToday が新しい今日の位置へ合わせる。作っていないものは触らない
            if (followsToday) GoToToday();
        }

        var time = TimeOnly.FromDateTime(now);
        Week.UpdateNowLine(time);
        Day.UpdateNowLine(time);

        // 1分ごとに、いま知らせるものがあるかを見る
        StartupTrace.Measure("ReminderService.Check", () => _reminders?.Check(now));

        // 日付をまたいだら、その日ぶんの実働日データを取りに行く。
        //
        // 以前は起動したときにしか見ていなかった。閉じるボタンでトレイに入る作りが
        // 既定で、ログオン時に自動で起動もするので、何日も立ち上げっぱなしになる。
        // そのあいだ会社の実働日カレンダーが更新されても古いままで、設定の
        // 「1日に1回、自動で取りに行く」が嘘になっていた
        FetchFeedIfDue(now);
    }

    /// <summary>
    /// 同期の知らせ（<see cref="Kado.Google.Sync.SyncReport.Notes"/>）を、ステータス行に出す。
    /// <para>
    /// 困りごとではないので、同期の表示は警告にしない（<see cref="SyncViewModel.AcknowledgeWarningsCommand"/> で
    /// 読んだことにする警告とは別の流れ）。他のステータスと同じく、数秒後に消える。
    /// 知らせが複数あるときは、最初の1件と残りの件数にまとめる。
    /// </para>
    /// </summary>
    private void AnnounceSyncNotes(Kado.Google.Sync.SyncReport? report)
    {
        if (report is not { Notes.Count: > 0 }) return;

        StatusMessage = report.Notes.Count == 1
            ? $"同期しました。{report.Notes[0]}"
            : $"同期しました。{report.Notes[0]} ほか{report.Notes.Count - 1}件";
    }

    /// <summary>
    /// 同期が書き込んだ内容を画面に反映する。
    /// <para>
    /// 所属カレンダーも増えるので一覧ごと引き直す。「Kado」の印も同期で増減するので、
    /// 実働日を組み立て直さないと、他の端末で取り込んだ分がこちらでは「未登録」のまま残る。
    /// この中から DataChanged が飛ぶので、画面はそれで引き直される。
    /// </para>
    /// </summary>
    private void ReloadAfterSync()
    {
        _workspace.EnsureSources();
        _workspace.ReloadWorkingDays();
    }

    /// <summary>
    /// 時計やタイムゾーンが変わった（または眠りから戻った）あとに呼ぶ。
    /// <para>
    /// <c>ClockCaches.Refresh</c> で .NET のキャッシュを捨てたあとに呼ぶこと。いまの時刻と「今日」を
    /// 合わせ直し、予定の日付や完了日などタイムゾーンから決まる表示も読み直す。
    /// </para>
    /// </summary>
    /// <param name="now">いまの日時（ローカル）。</param>
    public void OnClockChanged(DateTime now)
    {
        UpdateNow(now);

        // 日付が変わっていなくても、ゾーンが変われば予定の置かれる日や完了日が変わりうる
        RefreshAfterDataChanged();
    }

    /// <summary>取りに行っている最中か。1本だけ走らせるための札。</summary>
    private bool _fetchingFeed;

    /// <summary>今日、一時的な失敗で取れなかった連続の回数（間隔を延ばすのに使う）。</summary>
    private int _feedFailures;

    /// <summary>次に取りに行ってよい時刻（ローカル）。一時的な失敗のあと、間隔を延ばしている間だけ入る。</summary>
    private DateTime? _feedRetryAt;

    /// <summary>失敗を数えている日。日が変わったら、数え直す。</summary>
    private DateOnly? _feedFailureDay;

    /// <summary>
    /// その日まだ取りに行っていなければ、配信元から実働日データを取りに行く。
    /// <para>
    /// 起動したときと、日付をまたいだときと、1分ごとの確認で呼ばれる。取れたとき、または待っても
    /// 直らない失敗のときは <c>FeedCheckedOn</c> に今日を控えるので、同じ日に何度も出て行くことはない。
    /// 一時的な失敗のときは印を書かず、間隔を延ばしながら（<see cref="FeedFetchPolicy"/>）その日のうちに
    /// やり直す。待っている間の1分ごとの確認は、通信せずに戻る。
    /// </para>
    /// </summary>
    /// <param name="now">いまの時刻（ローカル）。無ければ時計から読む。</param>
    private void FetchFeedIfDue(DateTime? now = null)
    {
        if (_fetchingFeed) return;
        if (_settings is not { FeedAuto: true, FeedUrl.Length: > 0 } settings) return;
        if (settings.FeedCheckedOn == _today) return;

        // 前の日の失敗の数えは持ち越さない
        if (_feedFailureDay != _today)
        {
            _feedFailures = 0;
            _feedRetryAt = null;
        }

        var current = now ?? _clock.GetLocalNow().DateTime;

        // 一時的な失敗のあと、間隔を延ばしている最中
        if (_feedRetryAt is { } retryAt && current < retryAt) return;

        _fetchingFeed = true;
        _ = FetchFeedAndReleaseAsync(current);
    }

    /// <summary>取りに行って、終わったら札を下ろす。取れなくても下ろす。</summary>
    private async Task FetchFeedAndReleaseAsync(DateTime startedAt)
    {
        try
        {
            await FetchFeedAsync(quiet: true, startedAt).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 途中で止めただけ。次の確認でまた試す
        }
        finally
        {
            _fetchingFeed = false;
        }
    }

    /// <summary>
    /// 設定の変更の途中で、ワークスペースが上げる <c>DataChanged</c> を受けないでおく。
    /// <para>
    /// 数え方を渡したときの引き直しと、そのあとの組み直し（または引き直し）が
    /// 二重に走るのを避けるため。受けなかったぶんは、呼んだ側が1回で済ませる。
    /// </para>
    /// </summary>
    private bool _holdingDataRefresh;

    /// <summary>
    /// <c>DataChanged</c> を受けて、画面を引き直す。
    /// <para>
    /// 各ビューの引き直し（<see cref="RefreshViews"/>）に続けて、<b>出している検索結果</b>と
    /// <b>開いている実働日計算パネル</b>も最新にする。どちらも自分でデータを読んで持つもので、
    /// ここで追わせないと、消した予定が検索結果に残り、取り込んだ実働日が計算に反映されない。
    /// </para>
    /// </summary>
    private void RefreshAfterDataChanged()
    {
        RefreshViews();

        // 実働日データは取り込みのたびに作り直される。開いているパネルへ最新を渡す
        _openCalculator?.UseMath(_workspace.WorkingDayMath);

        // 検索結果を出しているときだけ、やり直す（出していなければ何も読まない）。
        // 見出しや各ビューを引き直したあとに走らせる
        if (_searchText.Trim().Length > 0) RunSearch();
    }

    /// <summary>
    /// データが変わったので表示を引き直す。
    /// <para>
    /// <b>カレンダー一覧を先に読み直す。</b>各ビューは予定の帯の色と、出すかどうかの
    /// 判断をこの一覧から引くので、
    /// 順番が逆だと、色を変えた直後の引き直しに古い色が使われる。実機で、カレンダーの色を
    /// 変えても月ビューの帯が変わらなかった。
    /// </para>
    /// </summary>
    private void RefreshViews()
    {
        SourceLists.Refresh();

        // 右パネルの選択日・左パネルのミニ月暦は常に見えているので、その場で直す
        SelectedDay.Refresh();
        MiniCalendar.Refresh();

        // 右パネルの月カレンダーは、出している限り見えている。畳んでいるときだけ、
        // 開いたときに追いつく（CatchUpPaneMonth）
        RefreshPaneMonth();

        // 月・週・日・年・一覧は中央に1つしか出ていない。出していないビューまで
        // 毎回組み直しても誰も見ないので、印だけ付けて、表示に切り替えたときに組む
        MarkCenterViewsStale();
        RefreshVisibleCenterView();

        RaiseViewsRefreshed();
    }

    /// <summary>
    /// 引き直しの締め。見出しと、並びで有効・無効が変わるコマンドを合わせる。
    /// <para><see cref="RefreshViews"/> と、作りたてのビューを渡す <see cref="RebuildViews"/> の両方が通る。</para>
    /// </summary>
    private void RaiseViewsRefreshed()
    {
        RaiseHeader();

        // タスクの並びが変わりうるたびに、右クリックメニューの有効・無効を引き直す
        // （UndoCommand・RedoCommand と同じ理由）。null 許容なのは、コンストラクタの
        // 途中（LoadPanes → RebuildViews）でまだこのコマンドを作る前に一度
        // RefreshViews が呼ばれるため
        MoveTaskUpCommand?.RaiseCanExecuteChanged();
        MoveTaskDownCommand?.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// 月・週・日・ミニ月暦を組み立てる。
    /// <para>
    /// 週の始まりと表示時間帯はそれぞれの ViewModel が作られるときに決まるので、
    /// 設定が変わったときは組み直す。
    /// </para>
    /// </summary>
    [MemberNotNull(nameof(Month), nameof(MiniCalendar), nameof(Week), nameof(Day), nameof(PaneMonth))]
    private void BuildViews(DateOnly month, DateOnly selected, DateOnly? paneMonth = null)
    {
        var start = _settings?.DayStart;
        var end = _settings?.DayEnd;

        Month = StartupTrace.Measure("MonthViewModel", () =>
            new MonthViewModel(_workspace, month, _today, _weekStart, sources: SourceLists)
            {
                SelectedDate = selected,
            });
        MiniCalendar = StartupTrace.Measure("MiniCalendarViewModel", () =>
            new MiniCalendarViewModel(_workspace, month, _today, _weekStart)
            {
                SelectedDate = selected,
            });
        var hourHeight = _settings?.HourHeight ?? 0;

        Week = StartupTrace.Measure("WeekViewModel", () => new WeekViewModel(
            _workspace, selected, _today, _weekStart, SourceLists, start, end, hourHeight)
        {
            // 作り直しても、選んでいる日の列の印は残す（付けないと、次に日を選ぶまで消えたまま）
            SelectedDate = selected,
        });
        Day = StartupTrace.Measure("DayViewModel", () => new DayViewModel(
            _workspace, selected, _today, SourceLists, start, end, hourHeight));

        // 作りたての週・日は、次の1分ごとの更新まで現在時刻の線を知らない。いまの時刻で合わせる
        var now = TimeOnly.FromDateTime(_clock.GetLocalNow().DateTime);
        Week.UpdateNowLine(now);
        Day.UpdateNowLine(now);

        // 年と一覧は重い（項目B-4）。まだ一度も表示していなければ、ここでは作らない。
        // Year／Agenda プロパティを初めて読んだときに組み立てる。すでに表示したことが
        // あるなら（前の組が残っていると週の始まりや年の出し方が食い違うので）作り直す
        if (_year is not null) _year = CreateYear();
        if (_agenda is not null) _agenda = CreateAgenda();

        // 右パネルの月カレンダーは自前の月暦を持つ。中央が週や日を出していても、
        // こちらはひと月の並びを見せ続ける
        //
        // 月は中央とは別に送れる。組み直すときは、いま出している月を引き継ぐ
        PaneMonth = StartupTrace.Measure("PaneMonthViewModel", () =>
            new MonthViewModel(_workspace, paneMonth ?? month, _today, _weekStart, sources: SourceLists)
            {
                SelectedDate = selected,
                IsCompact = true,
            });

        // 作りたてなので、読み直す分は残っていない
        _paneMonthStale = false;
    }

    /// <summary>
    /// 年ビューを組み立てる。
    /// <para>選んでいる日・週の始まり・年の出し方は、呼ばれた時点の最新のものを使う。</para>
    /// </summary>
    private YearViewModel CreateYear() => StartupTrace.Measure("YearViewModel", CreateYearCore);

    private YearViewModel CreateYearCore()
    {
        // 選んでいる日を含む年度から始める（今日の年度で組み立ててから移すと、重い組み立てが
        // 2回走る）。作りたては最新を読んでいるので、組み直しの印は下ろす
        var year = new YearViewModel(
            _workspace, _today, _settings?.YearLayout ?? YearLayout.Grid, SourceLists, _weekStart,
            SelectedDate);
        _yearStale = false;

        // 出し方は年ビューの中のボタンで切り替える。年ビューを見ているときにしか
        // 関係しない選び方なので、設定画面には出さない（要件書 5.1）
        if (_settings is { } settings) year.LayoutChanged += (_, layout) => settings.YearLayout = layout;

        return year;
    }

    /// <summary>一覧ビューを組み立てる。</summary>
    private AgendaViewModel CreateAgenda() => StartupTrace.Measure("AgendaViewModel", CreateAgendaCore);

    private AgendaViewModel CreateAgendaCore()
    {
        // 選んでいた日を引き継ぐ。省くと、作り直したとき新しい今日を選んだことになる。
        // 作りたては最新を読んでいるので、組み直しの印は下ろす
        var agenda = new AgendaViewModel(_workspace, _today, SourceLists, SelectedDate);
        _agendaStale = false;

        // 画面がまだ受け取っていないときの位置合わせは、画面が実体を受け取った時点で
        // 行う（AgendaView の DataContextChanged が TakePendingScroll で引き取る）
        agenda.GoTo(SelectedDate);
        return agenda;
    }

    /// <summary>設定が変わったあとに組み直す。出している月と選んでいる日は引き継ぐ。</summary>
    private void RebuildViews()
    {
        // 新しいビューは作るときに、カレンダー一覧から色と出すかどうかを引く。先に読み直しておく
        SourceLists.Refresh();

        BuildViews(Month.Month, SelectedDate, PaneMonth.Month);

        // PaneMonth も作り直しているので通知する。通知しないと、画面は捨てたほうの
        // 月カレンダーを持ち続け、以後の選択や月送りが画面に届かなくなる
        Raise(nameof(Month), nameof(MiniCalendar), nameof(Week), nameof(Day), nameof(PaneMonth),
            nameof(PaneTitleYear), nameof(PaneTitleMonth));

        // Year／Agenda は、まだ作っていなければ Raise しない。バインディングは
        // Collapsed でも読みに来るので、ここで通知すると「読んでいないのに作られる」
        // という、まさに避けたい動きになる
        if (_year is not null) Raise(nameof(Year), nameof(YearForView));
        if (_agenda is not null) Raise(nameof(Agenda), nameof(AgendaForView));

        // 作りたてのビューは、作るときに最新を読んでいる（どのビューも組み立ての最後で
        // Refresh する）。ここで RefreshViews をそのまま呼ぶと、月・週・日・ミニ月暦・右パネルの月と、
        // 作ってあった年・一覧を、直後にもう一度組み直してしまう。作っていない・出していない
        // ビューを作らないことは今までどおり（年・一覧は _year／_agenda が null のまま）。
        //
        // 作り直さなかったもの（選んでいる日の一覧）だけを引き直す。組み直しの印は、
        // 作りたてのぶんだけ下ろす（立てたままだと、そのビューへ切り替えたときにもう一度組み直す）
        _monthStale = false;
        _weekStale = false;
        _dayStale = false;
        _yearStale = false;
        _agendaStale = false;
        _paneMonthStale = false;

        SelectedDay.Refresh();
        RaiseViewsRefreshed();
    }

    /// <summary>
    /// 実働日計算パネルを開く。
    /// <para>
    /// 選んでいる日を両方の欄の初期値にする。たいてい「今見ている日から数えたい」ので、
    /// 開いてすぐ日付を入れ直さずに済む。
    /// </para>
    /// </summary>
    /// <summary>
    /// いま開いている実働日計算パネル。閉じていれば null。
    /// <para>
    /// モードレスで出すようになったので、開いているあいだはカレンダー上のクリックを
    /// ここへ流す（<see cref="FeedWorkdayCalculator"/>）。
    /// </para>
    /// </summary>
    private WorkdayCalculatorViewModel? _openCalculator;

    /// <summary>
    /// 実働日計算パネルが開いているか。
    /// <para>カレンダー側が、日付クリックの流し先をこれで判断する。</para>
    /// </summary>
    public bool IsWorkdayCalculatorOpen => _openCalculator is not null;

    private void ShowWorkdayCalculator()
    {
        // すでに開いていれば、開いたままの内容を使う（作り直すと入力中のものが消える）
        if (_openCalculator is null)
        {
            _openCalculator = new WorkdayCalculatorViewModel(_workspace.WorkingDayMath, _today, _settings)
            {
                RangeFrom = SelectedDate,
                RangeTo = SelectedDate,
                BaseDate = SelectedDate,
                PlanDueDate = SelectedDate,

                // 工程逆算の各行から、その日の予定・タスクを作れるようにする。
                // 代入しなければ計算画面側でボタンごと出ない
                CreateEventAt = CreateEventOn,
                CreateTaskAt = CreateTaskOn,
            };
            _openCalculator.Closed += OnCalculatorClosed;
        }

        _editors.ShowWorkdayCalculator(_openCalculator);
    }

    private void OnCalculatorClosed(object? sender, EventArgs e)
    {
        if (sender is WorkdayCalculatorViewModel calculator) calculator.Closed -= OnCalculatorClosed;

        _openCalculator = null;
        Raise(nameof(IsWorkdayCalculatorOpen));
    }

    /// <summary>
    /// カレンダー上でクリックした日を、開いている実働日計算パネルへ流す。
    /// <para>
    /// 開いていなければ何もしない。閉じているときの日付選択の動きは変えない
    /// （呼び出し側は、いつもどおりの日付選択と一緒にこれを呼んでよい）。
    /// </para>
    /// </summary>
    /// <param name="date">クリックした日。</param>
    /// <param name="isEnd">Shift を押していたら true。「まで」に入る。</param>
    public void FeedWorkdayCalculator(DateOnly date, bool isEnd)
    {
        if (_openCalculator is not { } calculator) return;

        calculator.SetRange(
            isEnd ? calculator.RangeFrom : date,
            isEnd ? date : calculator.RangeTo);
    }

    /// <summary>
    /// 右パネルの月カレンダーに、読み直していない変更が残っているか。
    /// <para>畳んでいる（または右パネルごと閉じている）あいだだけ溜まる。</para>
    /// </summary>
    private bool _paneMonthStale;

    /// <summary>
    /// 右パネルの月カレンダーが画面に出ているか。
    /// <para>右パネルを開いていて、月カレンダーを畳んでいないとき。</para>
    /// </summary>
    private bool IsPaneMonthShown => _isDetailPaneOpen && !IsPaneCalendarCollapsed;

    /// <summary>
    /// データや絞り込みが変わったので、右パネルの月カレンダーを引き直す。
    /// <para>
    /// 出ていればその場で。出ていなければ印だけ付けて、開いたときに
    /// <see cref="CatchUpPaneMonth"/> が引き直す。
    /// </para>
    /// </summary>
    private void RefreshPaneMonth()
    {
        if (IsPaneMonthShown)
        {
            _paneMonthStale = false;
            PaneMonth.Refresh();
        }
        else
        {
            _paneMonthStale = true;
        }
    }

    /// <summary>
    /// 右パネルの月カレンダーが出るようになったとき、溜めてあった引き直しを済ませる。
    /// <para>溜まっていなければ何もしない。</para>
    /// </summary>
    private void CatchUpPaneMonth()
    {
        if (!_paneMonthStale || !IsPaneMonthShown) return;

        _paneMonthStale = false;
        PaneMonth.Refresh();
    }

    /// <summary>中央に出せる5つのビューに、組み直しが要る印を付ける。</summary>
    private void MarkCenterViewsStale()
    {
        _monthStale = true;
        _weekStale = true;
        _dayStale = true;
        _yearStale = true;
        _agendaStale = true;
    }

    /// <summary>月ビューを組み直す必要があるか。出していないあいだは溜めておく。</summary>
    private bool _monthStale;

    /// <inheritdoc cref="_monthStale"/>
    private bool _weekStale;

    /// <inheritdoc cref="_monthStale"/>
    private bool _dayStale;

    /// <inheritdoc cref="_monthStale"/>
    private bool _yearStale;

    /// <inheritdoc cref="_monthStale"/>
    private bool _agendaStale;

    /// <summary>
    /// いま中央に出しているビューだけ組み直す。
    /// <para>
    /// 月・週・日・年・一覧は中央に1つしか出ない。年と一覧はとくに重く（年は12か月ぶん、
    /// 一覧は数年ぶんの予定を組み立てる）、予定を1件足すたびに5つとも組み直していたので
    /// 全体の動きがもたついていた。<see cref="FocusOn"/> が日付を合わせるときに、実際に
    /// 組み直しが起きたビューの印はそちらで下ろす（ここで二重に組み直さないため）。
    /// </para>
    /// </summary>
    private void RefreshVisibleCenterView()
    {
        switch (_currentView)
        {
            case CalendarView.Month when _monthStale:
                _monthStale = false;
                Month.Refresh();
                break;

            case CalendarView.Week when _weekStale:
                _weekStale = false;
                Week.Refresh();
                break;

            case CalendarView.Day when _dayStale:
                _dayStale = false;
                Day.Refresh();
                break;

            // まだ作っていなければ、読んで作るだけで最新（作りたてを続けて引き直さない）
            case CalendarView.Year when _yearStale:
                _yearStale = false;
                if (_year is null) _ = Year;
                else _year.Refresh();
                break;

            case CalendarView.Agenda when _agendaStale:
                _agendaStale = false;
                if (_agenda is null) _ = Agenda;
                else _agenda.Refresh();
                break;
        }
    }

    /// <summary>
    /// 粗いほうから細かいほうへの並び。
    /// <para>
    /// 一覧（全期間）・年・月・週・日。左へ行くほど広く、右へ行くほど狭い。
    /// Ctrl＋ホイールはこの並びを1つずつ動く。
    /// </para>
    /// </summary>
    private static readonly CalendarView[] ZoomOrder =
    [
        CalendarView.Agenda,
        CalendarView.Year,
        CalendarView.Month,
        CalendarView.Week,
        CalendarView.Day,
    ];

    /// <summary>
    /// 並びを <paramref name="step"/> だけ動く。
    /// <para>端では止まる。回し続けて一覧と日を行き来されると、どこに居るか見失う。</para>
    /// </summary>
    private void Zoom(int step)
    {
        var at = Array.IndexOf(ZoomOrder, _currentView);
        if (at < 0) return;

        var next = Math.Clamp(at + step, 0, ZoomOrder.Length - 1);
        if (next == at) return;

        CurrentView = ZoomOrder[next];
    }

    /// <summary>
    /// その日を選んでから、そのビューへ移る。
    /// <para>
    /// すでにそのビューを出しているときは <see cref="CurrentView"/> が動かないので、
    /// 日付を合わせるほうは自分で呼ぶ。
    /// </para>
    /// </summary>
    private void ShowOn(DateOnly? date, CalendarView view)
    {
        if (date is not { } day) return;

        SelectedDate = day;
        CurrentView = view;
        FocusOn(day);
    }

    /// <summary>
    /// どのビューへ移ってもその日が出ているようにする。
    /// <para>
    /// 年から日へ飛んでも、日から年へ戻っても、見ているものが変わらない。
    /// 「今日」ボタンも、どのビューでも同じように効く。
    /// </para>
    /// </summary>
    private void FocusOn(DateOnly date)
    {
        // 月・週が変われば、それぞれの GoTo がここで組み直す。溜めてある印を
        // 下ろしておかないと、このあと RefreshVisibleCenterView が同じ組み立てを
        // もう一度やることになる
        var month = Month.Month;
        Month.GoTo(date);
        if (Month.Month != month) _monthStale = false;

        SyncMiniToCenter(date);

        var weekStart = Week.WeekStart;
        Week.GoTo(date);
        Week.SelectedDate = date;
        if (Week.WeekStart != weekStart) _weekStale = false;

        var day = Day.Date;
        Day.Date = date;
        if (Day.Date != day) _dayStale = false;

        // 年と一覧は、すでに作っている（前に表示したことがある）か、いままさに
        // 表示する番（_currentView が切り替わった先）のときだけ触る。ここで
        // Year／Agenda を読むと、その場で組み立てられてしまう（項目B-4）
        if (_year is not null || _currentView == CalendarView.Year)
        {
            // 年度が変われば、ここで組み直される
            var fiscal = Year.FiscalYear;
            Year.SelectedDate = date;
            if (Year.FiscalYear != fiscal) _yearStale = false;
        }

        if (_agenda is not null || _currentView == CalendarView.Agenda)
        {
            Agenda.SelectedDate = date;
            Agenda.GoTo(date);
        }

        RaiseHeader();
    }

    private void RaiseHeader() => Raise(
        nameof(Title), nameof(TitleYear), nameof(TitleMonth), nameof(WorkingDaySummary),
        nameof(HasWorkingDayData), nameof(WorkingDayCountText),
        nameof(RemainingWorkingDaysText), nameof(HasRemainingWorkingDays));

    private void RaiseUndoState()
    {
        Raise(nameof(CanUndo), nameof(CanRedo), nameof(UndoLabel), nameof(RedoLabel), nameof(ShowsStatusUndo));
        UndoCommand.RaiseCanExecuteChanged();
        RedoCommand.RaiseCanExecuteChanged();
    }
}
