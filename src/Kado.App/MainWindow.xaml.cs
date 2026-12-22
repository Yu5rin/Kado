using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Kado.App.Views;
using System.Windows.Media;
using System.Windows.Threading;
using Kado.App.Shell;
using Kado.Presentation.Infrastructure;
using Kado.Presentation.Settings;
using Kado.Presentation.ViewModels;

namespace Kado.App;

/// <summary>
/// ウィンドウモードの本体。状態は <see cref="MainViewModel"/> が持つ。
/// <para>
/// ここに書いてあるのはダブルクリックの受け口だけ。<c>InputBinding</c> は視覚ツリーに
/// 居ないため <c>RelativeSource</c> で祖先をたどれず、XAML だけでは繋げられない。
/// </para>
/// <para>
/// <see cref="ISlideRevealHost"/> も実装する。<c>ShellController</c> は <c>Window</c>
/// 型で窓を受け取っているので、開く演出（滑り出し）のあいだ中身（<c>Root</c>）を
/// 固定する役目はこちらに持たせ、そちら越しに頼んでもらう。
/// </para>
/// </summary>
public partial class MainWindow : Window, ISlideRevealHost
{
    /// <summary>現在時刻の線を動かす時計。1分ごとで足りる。</summary>
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMinutes(1) };

    /// <summary>
    /// 左パネルの幅。閉じているあいだ列は 0 になるので、戻す幅をここに控える。
    /// </summary>
    private double _sideWidth = MainViewModel.DefaultSidePanelWidth;

    /// <summary>幅を入れ終わったか。<c>Loaded</c> は出し直すたびに来るので、一度だけにする。</summary>
    private bool _widthsRestored;

    /// <summary>
    /// いまの置き場所。
    /// <para>
    /// 閉じるときに読むのではなく、動かすたびにここへ控える。閉じたあとでは
    /// <c>RestoreBounds</c> が当てにならず、更新のための終了（<c>Shutdown</c>）では
    /// <c>Closing</c> も来ない。動いた時点で控えておけば、どちらの終わり方でも残る。
    /// </para>
    /// </summary>
    private WindowPlacement _placement = WindowPlacement.Unknown;

    /// <summary>置き場所の出し入れ。渡されなければ覚えない。</summary>
    public WindowPlacementStore? Placements { get; init; }

    /// <summary>
    /// いちばん細くできる幅を設定から受ける。
    /// <para>
    /// <b>ここが窓の下限をそのまま決める。</b>WPF は <c>MinWidth</c> を Windows へ
    /// 「これ以上小さくできない」として答えるので、他に仕掛けは要らない。
    /// </para>
    /// </summary>
    public AppSettings? Settings
    {
        get => _settings;
        init
        {
            _settings = value;

            if (value is null) return;

            MinWidth = value.MinWidth;
            value.Changed += (_, _) => MinWidth = value.MinWidth;
        }
    }

    private readonly AppSettings? _settings;

    public MainWindow()
    {
        // 起動の記録。XAML を読んで部品を作る（5つのビューと3つのパネルの入れ物を含む）。
        // 100ms を超えたら shell.log に1行残る
        StartupTrace.Measure("MainWindow.InitializeComponent", InitializeComponent);

        _clock.Tick += (_, _) => ViewModel?.UpdateNow(DateTime.Now);

        // 窓ができた時点で入れる。出してから動かすと、一度出てから飛ぶのが見える
        SourceInitialized += (_, _) =>
        {
            RestorePlacement();
            Shell.TaskbarIcon.Refresh(this);
        };

        // 幅を伝えるとツールバーの詰め方が決まり、レイアウトが走る。ドラッグの
        // あいだ毎回やると重いので、手が止まってから1回だけにする
        _settle = new Views.Settle(() =>
        {
            TrackPlacement();
            PublishLayoutWidth();
        });

        // 置き場所とパネル幅の DB 書き込み（項目7）。強制終了・電源断だと Closed が
        // 来ず、最後に正常終了したときの位置に戻ってしまう。落ち着いたところでも
        // 書いておく。DB を叩くので、_settle よりゆったりした間隔にする
        _persist = new Views.Settle(SavePlacementAndPanes, TimeSpan.FromSeconds(3));

        LocationChanged += (_, _) =>
        {
            TrackPlacement();
            _persist.Poke();
        };

        SizeChanged += (_, _) =>
        {
            // 幅は待たずに流す。ここを _settle に預けていたので、掴んで動かしている
            // あいだツールバーはずっと前の幅のまま組まれていた。掴みっぱなしでは
            // タイマーが毎回振り出しに戻るので、手を止めるまで一度も詰め直さない。
            // 狭めると「日」や検索のアイコンが重なったまま、広げてもしばらく
            // 畳んだ姿のまま、という見え方になっていた。
            //
            // 流すのは PropertyChanged だけで、動くのはツールバー1本ぶん。
            // 月のマスや年の12か月を組み直すのは各ビューが自分の SizeChanged で
            // やるので、ここが増えても重くならない
            PublishLayoutWidth();

            _settle.Poke();
            _persist.Poke();
        };
        StateChanged += (_, _) =>
        {
            TrackPlacement();
            _persist.Poke();
        };

        // ステータス行（項目1）。出すたびに数秒後へ仕切り直し、最後の1件だけを消す。
        // 失敗の知らせは自動では消さない。カーソルが載っているあいだは、成功も消さない
        _statusClear = new Views.Settle(ClearStatusIfIdle, TimeSpan.FromSeconds(4.5));

        // 検索語は打つたびに欄自体は動くが、ViewModel への反映（＝検索の実行）は
        // 手が止まってから。1文字ごとに DB を読みに行っていたのをやめる
        // （Text バインディングは UpdateSourceTrigger=Explicit にしてある）
        _searchSettle = new Views.Settle(CommitSearchText, TimeSpan.FromMilliseconds(250));

        DataContextChanged += (_, args) =>
        {
            if (args.OldValue is MainViewModel before)
            {
                before.PropertyChanged -= OnStatusMessageChanged;
                before.PropertyChanged -= OnBusyChanged;
            }
            if (args.NewValue is MainViewModel after)
            {
                after.PropertyChanged += OnStatusMessageChanged;
                after.PropertyChanged += OnBusyChanged;
            }
        };

        // 出した直後に一度合わせる。1分待たないと線が出ないのを避ける
        //
        // 現在時刻の線と通知の確認（DB を読む）・実働日の配信の確認は、最初の描画を
        // 待たせないよう、画面が落ち着いてから行う。Loaded の時点ではまだ最初の描画が
        // 済んでいない。時計（1分ごと）は従来どおりここで始める
        Loaded += (_, _) =>
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                StartupTrace.Measure("UpdateNow(通知の確認・配信の確認)", () => ViewModel?.UpdateNow(DateTime.Now)));

            _clock.Start();
            StartupTrace.Measure("Loaded:RestorePaneWidths", RestorePaneWidths);
            StartupTrace.Measure("Loaded:PublishLayoutWidth", _settle.Now);
        };

        Closed += (_, _) =>
        {
            _clock.Stop();
            _statusClear.Dispose();
            _persist.Dispose();
            _searchSettle.Dispose();
            SavePaneWidths();
            Placements?.Save(_placement);
        };
    }

    // ------------------------------------------------------------------
    // ウィンドウの置き場所と大きさ
    // ------------------------------------------------------------------

    /// <summary>前回の置き場所で出す。最大化で終わっていれば最大化で出す。</summary>
    private void RestorePlacement()
    {
        if (Placements is not { } store) return;

        // 前に使っていた画面が無くなっていることがある。外付けのディスプレイを
        // 外したまま起動すると、画面の外に開いて手が出せなくなる
        var saved = FitToScreens(store.Load().ClampTo(
            SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight));

        Width = saved.Width;
        Height = saved.Height;

        if (saved.HasPosition)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = saved.Left;
            Top = saved.Top;
        }

        _placement = saved;

        // 大きさを入れたあとで最大化する。先に最大化すると、元に戻したときの
        // 大きさが既定のまま残る
        if (saved.IsMaximized) WindowState = WindowState.Maximized;
    }

    /// <summary>
    /// 控えてあった置き場所が、今の画面のどれにも十分に乗っていなければ、主画面へ収める。
    /// <para>
    /// 仮想画面全体の外接矩形に収めるだけでは足りない。ノート PC を持ち出す・戻すと、前に
    /// 使っていた画面とはまるごと別の構成になり、外接矩形の中でもどの画面でもない場所に
    /// なることがある（画面が L 字に並んだとき、隙間が空く）。乗っていれば何も変えない。
    /// 判断は <see cref="Shell.ShellGeometry.RestoreWindow"/>、記録は <c>shell.log</c> の
    /// <c>startup-restore</c> 行。
    /// </para>
    /// </summary>
    private WindowPlacement FitToScreens(WindowPlacement placement)
    {
        if (!placement.HasPosition) return placement;

        try
        {
            // 出す前なので、窓はまだ既定の位置（主画面）に居る。ここで取れる倍率は主画面のもの
            var scale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11
                ?? VisualTreeHelper.GetDpi(this).DpiScaleX;

            var screens = Shell.Screens.All(scale);

            // 控えてあるのは、窓が居た画面の倍率で割った値（DIP）。物理ピクセルへ戻す倍率は、
            // 窓が居た画面のもの。主画面の倍率で戻すと、倍率の違う別の画面に置いていた窓は
            // 本来の場所からずれる（ShellGeometry.ResolveSavedWindow）
            var resolved = Shell.ShellGeometry.ResolveSavedWindow(
                placement.Left, placement.Top, placement.Width, placement.Height, screens, scale);

            var saved = resolved.Physical;

            var fit = Shell.ShellGeometry.RestoreWindow(saved, screens);

            Shell.ShellDiagnosticsLog.Write(
                Shell.ShellGeometry.FormatWindowRestoreLine(saved, screens, fit, resolved));

            if (!fit.Relocated) return placement;

            // 置き直した先の画面の倍率で、DIP に戻す
            var placedScale = fit.ScreenIndex >= 0 ? screens[fit.ScreenIndex].Scale : resolved.Scale;

            return placement with
            {
                Left = fit.Placed.left / placedScale,
                Top = fit.Placed.top / placedScale,
                Width = fit.Placed.Width / placedScale,
                Height = fit.Placed.Height / placedScale,
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 確かめられなくても、これまでどおり外接矩形に収めた値で出す
            Shell.ShellDiagnosticsLog.Write($"startup-restore 窓の置き場所の確認に失敗した {ex.GetType().Name}: {ex.Message}");
            return placement;
        }
    }

    /// <summary>いまの置き場所を控える。</summary>
    private void TrackPlacement()
    {
        // スライド／ピン留めのあいだ、窓は帯の形をしている。
        // それを「ウィンドウのときの置き場所」として覚えてしまうと、
        // 次に起動したとき帯の幅の窓で出てくる
        if (ViewModel?.Shell.IsAtEdge == true) return;

        switch (WindowState)
        {
            // 最小化で終わった次の起動でアイコンのまま出てくると、
            // 立ち上がったのかどうか分からない。覚えない
            case WindowState.Minimized:
                return;

            // 最大化中の大きさは覚えない。覚えるのは元に戻したときの大きさのほう
            case WindowState.Maximized:
                _placement = _placement with { IsMaximized = true };
                return;

            default:
                _placement = new WindowPlacement(Left, Top, Width, Height, IsMaximized: false);
                return;
        }
    }

    // ------------------------------------------------------------------
    // 3ペインの幅
    //
    // 両端はピクセルで、中央だけが「*」。こうしておけばウィンドウの幅が
    // 変わっても両端は動かず、増えたぶんは中央が受け取る
    // ------------------------------------------------------------------

    /// <summary>前回の幅を列に入れ、左パネルの開け閉めに追従させる。</summary>
    private void RestorePaneWidths()
    {
        if (_widthsRestored || ViewModel is not { } vm) return;

        _widthsRestored = true;

        _sideWidth = vm.SidePanelWidth;
        _detailWidth = vm.DetailPaneWidth;

        ApplyPanes(vm);

        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(MainViewModel.IsSidePanelOpen)
                or nameof(MainViewModel.IsMainViewOpen)
                or nameof(MainViewModel.IsDetailPaneOpen))
            {
                ApplyPanes(vm);
            }
        };
    }

    /// <summary>残りの幅を受け取るのは、どのパネルか。</summary>
    private enum Filler
    {
        Main,
        Detail,
        Side,
    }

    /// <summary>
    /// パネルの出し分けと幅。
    /// <para>
    /// <b>残りを受け取るのは1つだけ。</b>中央 → 右 → 左 の順で決める。
    /// どれも「*」でないと、窓を広げたぶんが誰にも行き渡らず、黒いまま余る。
    /// パネルごとに別々の条件で決めていたら、右パネルだけを出したときに
    /// 受け取り手がいなくなっていた。
    /// </para>
    /// <para>
    /// 畳むときは列ごと 0 にする。中身を隠すだけでは、手で決めた幅ぶんの余白が残る。
    /// </para>
    /// </summary>
    private void ApplyPanes(MainViewModel vm)
    {
        // 手で決めた幅を控える。畳んで開き直したとき、そこへ戻す
        if (vm.IsSidePanelOpen && SideColumn.ActualWidth > 0) _sideWidth = SideColumn.ActualWidth;
        if (vm.IsDetailPaneOpen && DetailColumn.ActualWidth > 0) _detailWidth = DetailColumn.ActualWidth;

        var filler =
            vm.IsMainViewOpen ? Filler.Main
            : vm.IsDetailPaneOpen ? Filler.Detail
            : Filler.Side;

        Fit(SideColumn, vm.IsSidePanelOpen, filler == Filler.Side, _sideWidth,
            MainViewModel.MinSidePanelWidth, MainViewModel.MaxSidePanelWidth);

        Fit(MainColumn, vm.IsMainViewOpen, filler == Filler.Main, MainViewModel.MinMainViewWidth,
            MainViewModel.MinMainViewWidth, double.PositiveInfinity);

        Fit(DetailColumn, vm.IsDetailPaneOpen, filler == Filler.Detail, _detailWidth,
            MainViewModel.MinDetailPaneWidth, MainViewModel.MaxDetailPaneWidth);

        // 掴みしろは、つまんで動かす相手がいるときだけ出す
        SideSplitter.Visibility = Between(
            vm.IsSidePanelOpen, vm.IsMainViewOpen || vm.IsDetailPaneOpen);
        DetailSplitter.Visibility = Between(vm.IsDetailPaneOpen, vm.IsMainViewOpen);

        WarnIfClipped();
    }

    private bool _panesClipped;

    private void OnWindowLayoutSizeChanged(object sender, SizeChangedEventArgs e) => WarnIfClipped();

    /// <summary>
    /// 開いているパネルが幅に入りきらなくなったら知らせる。勝手には畳まない
    /// （どれを残すかは使う人が決める）。
    /// </summary>
    private void WarnIfClipped()
    {
        if (ViewModel is not { } vm || WindowLayout.ActualWidth <= 0) return;

        var needed = (vm.IsSidePanelOpen ? MainViewModel.MinSidePanelWidth : 0)
            + (vm.IsMainViewOpen ? MainViewModel.MinMainViewWidth : 0)
            + (vm.IsDetailPaneOpen ? MainViewModel.MinDetailPaneWidth : 0);
        var clipped = needed > WindowLayout.ActualWidth + 1;

        if (clipped && !_panesClipped) vm.AnnounceStatus("幅が狭く、一部が隠れています。上の「パネル」のボタンで閉じられます");
        _panesClipped = clipped;
    }

    /// <summary>列を、開いているか・残りを受け取るかに合わせて整える。</summary>
    private static void Fit(
        ColumnDefinition column, bool open, bool fills, double width, double min, double max)
    {
        column.MinWidth = open ? min : 0;

        // 受け取り手のときは上限を外す。付けたままだと、そこで止まって先が余る
        column.MaxWidth = open && !fills ? max : double.PositiveInfinity;

        column.Width = (open, fills) switch
        {
            (false, _) => new GridLength(0),
            (true, true) => new GridLength(1, GridUnitType.Star),
            _ => new GridLength(width),
        };
    }

    private static Visibility Between(bool left, bool right) =>
        left && right ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>右パネルを畳むあいだ、戻す幅をここに控える。</summary>
    private double _detailWidth = MainViewModel.DefaultDetailPaneWidth;

    /// <summary>大きさが落ち着いてから、幅を伝える。</summary>
    private readonly Views.Settle _settle;

    /// <summary>ステータス行（項目1）を数秒後に消すためのタイマー。</summary>
    private readonly Views.Settle _statusClear;

    /// <summary>
    /// 置き場所とパネル幅を落ち着いてから DB へ書く（項目7）。
    /// <para>
    /// <c>Closed</c> だけだと、強制終了・電源断で前回正常終了したときの位置に
    /// 戻ってしまう。書き込みのたびに DB を叩くので、間隔は控えめに取ってある。
    /// </para>
    /// </summary>
    private readonly Views.Settle _persist;

    /// <summary>検索語の入力が落ち着いてから、ViewModel へ渡して検索を走らせる。</summary>
    private readonly Views.Settle _searchSettle;

    /// <summary>
    /// StatusMessage が変わるたびに、消すまでの時間を仕切り直す。
    /// <para>失敗の知らせは仕切り直さず、待っている分も取りやめる（×を押すか、次の知らせが出るまで残す）。</para>
    /// </summary>
    private void OnStatusMessageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(MainViewModel.StatusMessage) or nameof(MainViewModel.StatusKind))) return;

        // 空になった（もう消えている）ときは、あらためて仕切り直さない
        if (ViewModel?.StatusMessage is null) return;

        if (ViewModel.IsStatusFailure)
        {
            _statusClear.Cancel();
            return;
        }

        _statusClear.Poke();
    }

    /// <summary>知らせの帯の上にカーソルがあるか。載っているあいだは、成功の知らせも消さない。</summary>
    private bool _pointerOnStatus;

    private void OnStatusPointerEntered(object sender, MouseEventArgs e)
    {
        _pointerOnStatus = true;
        _statusClear.Cancel();
    }

    private void OnStatusPointerLeft(object sender, MouseEventArgs e)
    {
        _pointerOnStatus = false;

        // 離れたら、あらためて数え直す。失敗の知らせは残す
        if (ViewModel is { StatusMessage: not null, IsStatusFailure: false }) _statusClear.Poke();
    }

    /// <summary>消す時間になった。失敗の知らせと、カーソルが載っている知らせは消さない。</summary>
    private void ClearStatusIfIdle()
    {
        if (ViewModel is not { } vm) return;
        if (vm.IsStatusFailure || _pointerOnStatus) return;

        vm.ClearStatusMessage();
    }

    /// <summary>
    /// 取り込み・復元の間、待機カーソルに変える（項目5）。
    /// <para>
    /// 重い処理は UI スレッドのまま動くので、<c>StatusMessage</c> の「実行しています…」は
    /// 描画のタイミングによっては間に合わないことがある。カーソルは OS へ直接効くので、
    /// この形でも確実に見える。
    /// </para>
    /// </summary>
    private void OnBusyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.IsBusy)) return;

        Mouse.OverrideCursor = ViewModel?.IsBusy == true ? Cursors.Wait : null;
    }

    /// <summary>
    /// 落ち着いたところで、置き場所とパネル幅の両方を書く（項目7）。<c>_persist</c> から呼ぶ。
    /// </summary>
    private void SavePlacementAndPanes()
    {
        SavePaneWidths();
        Placements?.Save(_placement);
    }

    /// <summary>仕切りをつまんで離した。パネル幅を落ち着いてから書く側へ仕切り直す。</summary>
    private void OnPaneResized(object sender, MouseButtonEventArgs e) => _persist.Poke();

    /// <summary>手で決めた幅を覚える。次に起動したときも同じ幅で出す。</summary>
    private void SavePaneWidths()
    {
        if (ViewModel is not { } vm) return;

        vm.SidePanelWidth = SideColumn.ActualWidth > 0 ? SideColumn.ActualWidth : _sideWidth;
        vm.DetailPaneWidth = vm.IsDetailPaneOpen && DetailColumn.ActualWidth > 0
            ? DetailColumn.ActualWidth
            : _detailWidth;
    }

    // ------------------------------------------------------------------
    // ドック幅のグリップ（要件書 7.2）
    //
    // 端に寄せているあいだは枠を消しているので、OS の掴みしろが無い。
    // 画面の内側にあたる辺に自前の掴みしろを置き、ここで幅を変える。
    // ------------------------------------------------------------------

    /// <summary>掴んだときの画面上の位置。ウィンドウ内の座標だと、動かすたびにずれる。</summary>
    private Point? _gripFrom;

    /// <summary>掴んだときの幅。</summary>
    private double _gripWidth;

    private void OnGripPressed(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not { } vm) return;

        _gripFrom = PointToScreen(e.GetPosition(this));
        _gripWidth = vm.Shell.DockWidth;

        // つまんでいるあいだはスライドを引っ込めない。狭める向きに引くと、
        // つまんでいる手そのものが窓の外へ出る
        vm.Shell.IsResizing = true;

        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    private void OnGripDragging(object sender, MouseEventArgs e)
    {
        if (_gripFrom is not { } from || ViewModel is not { } vm) return;

        var moved = PointToScreen(e.GetPosition(this)).X - from.X;

        // 右に寄せていれば、左へ引くほど広くなる。左に寄せていれば逆
        vm.Shell.DockWidth = vm.Shell.IsAtLeft ? _gripWidth + moved : _gripWidth - moved;
    }

    /// <summary>
    /// 掴みしろの上でホイールを回したら、日を送る。
    /// <para>
    /// 細い帯では、ここが指を置きやすい場所になる。何も起きないと、送り方が
    /// 無いように見える。
    /// </para>
    /// </summary>
    private void OnGripWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || ViewModel is not { } vm) return;

        var command = e.Delta > 0 ? vm.PreviousCommand : vm.NextCommand;

        if (!command.CanExecute(null)) return;

        command.Execute(null);
        e.Handled = true;
    }

    /// <summary>
    /// 離さないまま、マウスの捕捉が奪われた（Alt+Tab・ほかの窓が前に出たなど）。
    /// <para>
    /// 離したことにしないと、つまんでいる最中の印が残り続ける。引っ込めない・幅を記憶しない
    /// （幅の記憶は離したときに1回だけ書くため）状態のままになる。
    /// </para>
    /// </summary>
    private void OnGripCaptureLost(object sender, MouseEventArgs e)
    {
        if (_gripFrom is null) return;

        _gripFrom = null;

        if (ViewModel is { } vm) vm.Shell.IsResizing = false;
    }

    private void OnGripReleased(object sender, MouseButtonEventArgs e)
    {
        if (_gripFrom is null) return;

        _gripFrom = null;

        if (ViewModel is { } vm) vm.Shell.IsResizing = false;

        ((UIElement)sender).ReleaseMouseCapture();
        e.Handled = true;
    }

    /// <summary>
    /// Ctrl＋ホイールでビューを切り替える。
    /// <para>
    /// 一覧 → 年 → 月 → 週 → 日 の並びを1つずつ動く。回すたびに見ている範囲が
    /// 狭まる（または広がる）。選んでいる日はそのまま持っていくので、切り替えた
    /// 先でも同じ日を見ている。
    /// </para>
    /// <para>
    /// どのビューの上でも効かせたいので、いちばん外で受ける。中のビューは Ctrl を
    /// 押しているあいだホイールを受けない作りにしてある。
    /// </para>
    /// </summary>
    private void OnZoomWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        if (ViewModel is not { } vm) return;

        // 手前に回すと細かく、奥に回すと粗く。地図と同じ向き
        if (e.Delta < 0) vm.ZoomOutCommand.Execute(null);
        else vm.ZoomInCommand.Execute(null);

        e.Handled = true;
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    /// <summary>
    /// 中身がもらっている幅を渡す。詰め方はこれで決まる。
    /// <para>
    /// <b><c>Window.ActualWidth</c> を使わない。</b>あれは見えないリサイズ枠
    /// （左右7〜8px）を含むうえ、<c>MinWidth</c> を下回らない。中身の根元の幅なら
    /// どちらのずれも無い。
    /// </para>
    /// <para>
    /// 流すのはここ1か所だけにする。詰め方は ViewModel が <c>LayoutWidth</c> の
    /// 変化を受けて決めるので、こちらから重ねて頼まない。
    /// </para>
    /// </summary>
    private void PublishLayoutWidth()
    {
        if (ViewModel is not { } vm) return;

        vm.Shell.LayoutWidth = Root.ActualWidth > 0 ? Root.ActualWidth : ActualWidth;
    }

    // ------------------------------------------------------------------
    // 開く演出（滑り出し）のあいだ、中身の幅を固定する
    //
    // ShellController から Root へ直接触るのは筋が悪いので、ISlideRevealHost 越しに
    // ここへ頼んでもらう。窓の Width が演出で動いても、Root の幅を定位置に固定して
    // 寄せている辺へ寄せておけば、中身のレイアウト（月・年ビューなど）は
    // 組み直されない。演出が終わったら、忘れずに元（Stretch・Auto幅）へ戻す。
    // 戻し忘れると、そのあと利用者が幅をつまんで変えても中身が追従しなくなる。
    // ------------------------------------------------------------------

    void ISlideRevealHost.BeginSlideReveal(double restingWidth, DockEdge edge)
    {
        Root.Width = restingWidth;
        Root.HorizontalAlignment = edge == DockEdge.Left
            ? HorizontalAlignment.Left
            : HorizontalAlignment.Right;
    }

    void ISlideRevealHost.EndSlideReveal()
    {
        Root.Width = double.NaN;
        Root.HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    /// <summary>検索の結果の上で、Enter で開き、上下で移り、Esc で入力欄に戻る。</summary>
    private void OnSearchResultKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FocusableRow row) return;

        switch (e.Key)
        {
            case Key.Enter when row.DataContext is SearchResultViewModel found:
                ViewModel?.OpenSearchResult(found);
                break;
            case Key.Down:
                row.MoveFocus(new TraversalRequest(FocusNavigationDirection.Down));
                break;
            case Key.Up:
                if (!row.MoveFocus(new TraversalRequest(FocusNavigationDirection.Up))) FocusSearchBox();
                break;
            case Key.Escape:
                FocusSearchBox();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private static FocusableRow? FirstRow(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FocusableRow row) return row;
            if (FirstRow(child) is { } found) return found;
        }

        return null;
    }

    /// <summary>検索の結果を押したら、その日へ移って開く。</summary>
    private void OnSearchResultClicked(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SearchResultViewModel found) return;

        ViewModel?.OpenSearchResult(found);
        e.Handled = true;
    }

    /// <summary>
    /// 本体のキー割当（項目3）。
    /// <para>
    /// 修飾キー無しの単独キー（T・Home・1〜5・テンキーの1〜5・PageUp・PageDown）は、
    /// <c>InputBindings</c> には置かず、ここで受ける。クイック入力欄・検索欄・エディタの中で打ったときに
    /// 「3」と打つと月表示に切り替わる、では実害が出る。フォーカスがテキスト入力系の要素にあるときは何もせず、
    /// 文字としてそのまま入力させる。
    /// </para>
    /// <para>
    /// <b>PreviewKeyDown を <c>Handled</c> にして「止める」作りにはしない。</b>Windows では、キーを
    /// 先に処理済みにすると、そのキーの文字入力（WM_CHAR）まで生まれない。打ちたい文字が入らなくなる。
    /// </para>
    /// <para>
    /// Enter・Space・矢印・Delete は、フォーカスがボタン・仕切り・メニュー・スライダーなど、
    /// 自分でそのキーを使う操作部品にあるときも、ここでは奪わない（<see cref="KeyFocusPolicy"/>）。
    /// </para>
    /// <para>
    /// Ctrl＋F（検索）・Ctrl＋L と /（クイック入力）はフォーカス移動そのものなので、
    /// ViewModel のコマンドにはせず、ここで直に受ける。
    /// </para>
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var focusedType = Keyboard.FocusedElement?.GetType();
        var inTextInput = KeyFocusPolicy.IsTextInput(focusedType);
        var onOperable = KeyFocusPolicy.TakesNavigationKeys(focusedType);

        // Esc でスライドを引っ込める（項目9）。検索欄・クイック入力は自分の Esc
        // （打ちかけを消す・検索を消す）を持っているので、そちらを優先して奪わない。
        // ウィンドウ居かたでは意味が無いので ShellViewModel.RequestRetract 側で弾く。
        // 実際に画面を動かすのは ShellController（App 側）で、マウスが外れたときと
        // 同じ経路を通る
        if (!inTextInput && e.Key == Key.Escape
            && ViewModel is { } shellVm && shellVm.Shell.Mode != ShellMode.Window)
        {
            shellVm.Shell.RequestRetract();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            FocusSearchBox();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
        {
            FocusQuickInput();
            e.Handled = true;
            return;
        }

        // 「/」は単独キーなので、テキスト入力中は普通に打たせる
        if (!inTextInput && e.Key == Key.OemQuestion && Keyboard.Modifiers == ModifierKeys.None)
        {
            FocusQuickInput();
            e.Handled = true;
            return;
        }

        if (inTextInput || Keyboard.Modifiers != ModifierKeys.None) return;

        // 修飾キー無しの単独キー（今日・ビュー切替・前へ・次へ）
        if (HandleBareKey(e.Key))
        {
            e.Handled = true;
            return;
        }

        // キーボードだけで日を選ぶ（項目8）。入力欄にも、自分で矢印や Enter を使う部品にも
        // フォーカスが無いときだけ効かせる
        if (!onOperable && HandleDaySelectionKey(e.Key))
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// 修飾キー無しの単独キー。T・Home＝今日、1〜5（テンキーも）＝ビュー切替（一覧・年・月・週・日）、
    /// PageUp・PageDown＝前へ・次へ。
    /// <para>テキスト入力の最中は、呼び出し側が先に除いている。</para>
    /// </summary>
    private bool HandleBareKey(Key key)
    {
        if (ViewModel is not { } vm) return false;

        switch (key)
        {
            case Key.T:
            case Key.Home:
                return Run(vm.TodayCommand, null);

            case Key.PageUp:
                return Run(vm.PreviousCommand, null);

            case Key.PageDown:
                return Run(vm.NextCommand, null);

            case Key.D1 or Key.NumPad1:
                return Run(vm.SwitchViewCommand, "Agenda");

            case Key.D2 or Key.NumPad2:
                return Run(vm.SwitchViewCommand, "Year");

            case Key.D3 or Key.NumPad3:
                return Run(vm.SwitchViewCommand, "Month");

            case Key.D4 or Key.NumPad4:
                return Run(vm.SwitchViewCommand, "Week");

            case Key.D5 or Key.NumPad5:
                return Run(vm.SwitchViewCommand, "Day");

            default:
                return false;
        }

        static bool Run(ICommand command, object? parameter)
        {
            if (!command.CanExecute(parameter)) return false;

            command.Execute(parameter);
            return true;
        }
    }

    /// <summary>
    /// ←→↑↓・Enter・Delete で選択日を動かす、その日に予定を足す、行を消す（項目8）。
    /// <para>
    /// ←→ は ±1日、↑↓ は ±7日。PageUp/PageDown は <see cref="HandleBareKey"/>（ビューの単位＝月・週・日・年度）が受ける。
    /// </para>
    /// </summary>
    private bool HandleDaySelectionKey(Key key)
    {
        if (ViewModel is not { } vm) return false;

        switch (key)
        {
            case Key.Left:
                vm.MoveSelection(-1);
                return true;

            case Key.Right:
                vm.MoveSelection(1);
                return true;

            case Key.Up:
                vm.MoveSelection(-7);
                return true;

            case Key.Down:
                vm.MoveSelection(7);
                return true;

            case Key.Enter:
                if (!vm.AddEventCommand.CanExecute(null)) return false;
                vm.AddEventCommand.Execute(null);
                return true;

            case Key.Delete:
                return DeletePointedRow(vm);

            default:
                return false;
        }
    }

    /// <summary>
    /// マウスが指している行を消す（項目8）。何も指していなければ何もしない。
    /// <para>
    /// 予定・タスクの行は右パネル（<c>Detail</c>、中身は <see cref="Views.SidebarLayout"/>
    /// 経由の <see cref="Views.DayPaneView"/>）の中にある。パネルは1つに統合済みなので、
    /// ここへそのまま聞く。
    /// </para>
    /// </summary>
    private bool DeletePointedRow(MainViewModel vm) =>
        Detail.DayPane.DeleteHoveredRow(vm);

    /// <summary>
    /// クイック入力へフォーカスする（項目4）。
    /// <para>右パネルが閉じていれば開いてから当てる。</para>
    /// <para>
    /// トレイの Ctrl＋Alt＋N（<c>App.xaml.cs</c>）と、本体の Ctrl＋L・/ の両方から呼ぶ。
    /// </para>
    /// </summary>
    public void FocusQuickInput()
    {
        if (ViewModel is not { } vm) return;

        if (!vm.IsDetailPaneOpen) vm.IsDetailPaneOpen = true;

        // パネルの開閉直後は、まだ幅が 0 のままでフォーカスを受け取れないことがある。
        // レイアウトが一段落してから当てる
        Dispatcher.BeginInvoke(() => Detail.FocusQuickInput(), DispatcherPriority.Input);
    }

    /// <summary>
    /// 検索欄へフォーカスする（Ctrl＋F・メニューの「検索」）。
    /// <para>
    /// 畳んでいる（虫めがねだけの）ときは、先に入力欄を開かないと
    /// <c>Visibility="Collapsed"</c> のままでフォーカスが乗らない。
    /// </para>
    /// </summary>
    private void FocusSearchBox()
    {
        if (ViewModel is { UsesCompactSearch: true } vm && vm.OpenSearchCommand.CanExecute(null))
        {
            vm.OpenSearchCommand.Execute(null);
        }

        Dispatcher.BeginInvoke(() =>
        {
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
        }, DispatcherPriority.Input);
    }

    /// <summary>メニューの「検索」（窓が狭いときの「…」にだけ出る）。</summary>
    private void OnSearchMenuClicked(object sender, RoutedEventArgs e) => FocusSearchBox();

    /// <summary>
    /// 畳んであるときの虫めがね。
    /// <para>開いたら打ち始められるよう、入力欄に手を渡す。</para>
    /// </summary>
    private void OnCompactSearchClicked(object sender, RoutedEventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
        }, System.Windows.Threading.DispatcherPriority.Input);

    /// <summary>Esc で検索をやめる。</summary>
    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && SearchPopup is { IsOpen: true, Child: { } results } && FirstRow(results) is { } first)
        {
            first.Focus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            // 確定操作。待たずにすぐ検索する
            _searchSettle.Now();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Escape) return;

        ViewModel?.ClearSearch();
        e.Handled = true;
    }

    /// <summary>
    /// 検索欄の中身が変わった（1文字打つたび）。
    /// <para>
    /// バインディングは <c>UpdateSourceTrigger=Explicit</c> にしてあるので、ここで
    /// 明示的に押さないと ViewModel の <c>SearchText</c> は動かない。手を止めてから
    /// 250ms 後に <see cref="CommitSearchText"/> がまとめて反映する（項目A-3）。
    /// </para>
    /// </summary>
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => _searchSettle.Poke();

    /// <summary>欄から離れたら、待っている分があればすぐ確定する。</summary>
    private void OnSearchLostFocus(object sender, RoutedEventArgs e) => _searchSettle.Now();

    /// <summary>検索欄の中身を ViewModel へ渡し、検索を走らせる。</summary>
    private void CommitSearchText() =>
        SearchBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();

    /// <summary>
    /// 同期の状態を右クリックしたとき。読んでいない警告が無ければ、メニューを出さない
    /// （出しても「確認済みにする」が灰色なだけで、何をするメニューなのか分からない）。
    /// </summary>
    private void OnSyncContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (ViewModel is { Sync.HasUnreadWarnings: false }) e.Handled = true;
    }

    /// <summary>設定ボタン。押した位置にメニューを開く。</summary>
    private void OnSettingsClicked(object sender, RoutedEventArgs e) => OpenAttachedMenu(sender);

    /// <summary>
    /// パネルのボタン（項目1）。左クリックで、寄せる辺と出すパネルを選ぶメニューを開く。
    /// <para>ツールバーのボタンを右クリックする習慣は Windows に無いため、左クリックで開く。</para>
    /// </summary>
    private void OnPanesClicked(object sender, RoutedEventArgs e) => OpenAttachedMenu(sender);

    /// <summary>「…」畳みボタン（項目5）。左クリックでメニューを開く。</summary>
    private void OnOverflowClicked(object sender, RoutedEventArgs e) => OpenAttachedMenu(sender);

    /// <summary>右クリック待ちの ContextMenu を、既定の右クリックではなく左クリックで開く。</summary>
    private void OpenAttachedMenu(object sender)
    {
        if (sender is not FrameworkElement { ContextMenu: { } menu } button) return;

        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.DataContext = DataContext;
        menu.IsOpen = true;
    }

    // ------------------------------------------------------------------
    // 左パネルの並べ替え
    //
    // 掴めるのは行の右端の取っ手だけ。行のどこでも掴めるようにすると、
    // チェックを入り切りするふつうの押し下げと区別が付かない
    // ------------------------------------------------------------------

    private Point _dragStart;
    private SourceListItemViewModel? _dragging;

    private void OnSourceRowPressed(object sender, MouseButtonEventArgs e)
    {
        if (!IsGrip(e.OriginalSource as DependencyObject)) return;
        if (DataContextOf<SourceListItemViewModel>(sender) is not { } item) return;

        _dragging = item;
        _dragStart = e.GetPosition(null);

        // 取っ手ではチェックを切り替えない
        e.Handled = true;
    }

    private void OnSourceRowMoved(object sender, MouseEventArgs e)
    {
        if (_dragging is not { } moved) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _dragging = null;
            return;
        }

        // 少し動かすまでは始めない。押しただけで掴んだことにすると、
        // 取っ手を軽く触っただけで並びが変わる
        var now = e.GetPosition(null);
        if (Math.Abs(now.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _dragging = null;
        Views.DragActivity.DoDragDrop((DependencyObject)sender, moved, DragDropEffects.Move);
    }

    private void OnSourceRowDragOver(object sender, DragEventArgs e)
    {
        var ok = CanDrop(sender, e);

        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;

        // どこへ入るのかを線で示す。示さないと、落としてみるまで分からない
        ViewModel?.ShowDropHint(
            ok ? DataContextOf<SourceListItemViewModel>(sender) : null, IsUpperHalf(sender, e));
    }

    private void OnSourceRowDragLeave(object sender, DragEventArgs e) =>
        ViewModel?.ShowDropHint(null, above: false);

    private void OnSourceRowDropped(object sender, DragEventArgs e)
    {
        if (!CanDrop(sender, e)) return;

        ViewModel?.MoveSource(
            Dragged(e), DataContextOf<SourceListItemViewModel>(sender), IsUpperHalf(sender, e));

        e.Handled = true;
    }

    /// <summary>行の上半分にいるか。上半分ならその行の上、下半分なら下に入る。</summary>
    private static bool IsUpperHalf(object sender, DragEventArgs e) =>
        sender is not FrameworkElement row ||
        e.GetPosition(row).Y < row.ActualHeight / 2;

    /// <summary>落とせる先か。カレンダーとタスクリストの間では動かさない。</summary>
    private bool CanDrop(object sender, DragEventArgs e) =>
        Dragged(e) is { } moved &&
        DataContextOf<SourceListItemViewModel>(sender) is { } target &&
        !ReferenceEquals(moved, target) &&
        ViewModel?.CanMoveSource(moved, target) == true;

    private static SourceListItemViewModel? Dragged(DragEventArgs e) =>
        e.Data.GetDataPresent(typeof(SourceListItemViewModel))
            ? e.Data.GetData(typeof(SourceListItemViewModel)) as SourceListItemViewModel
            : null;

    /// <summary>押した場所が並べ替えの取っ手の中か。</summary>
    private static bool IsGrip(DependencyObject? from)
    {
        for (var node = from; node is not null; node = Views.TreeWalk.ParentOf(node))
        {
            if (node is FrameworkElement { Name: "Grip" }) return true;
        }

        return false;
    }

    private static T? DataContextOf<T>(object sender) where T : class =>
        (sender as FrameworkElement)?.DataContext as T;
}
