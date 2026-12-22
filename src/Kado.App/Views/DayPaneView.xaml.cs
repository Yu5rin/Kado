using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media;
using Kado.Presentation.ViewModels;

namespace Kado.App.Views;

/// <summary>
/// 選んだ日の予定・タスクをまとめた部品（項目1）。
/// <para>
/// 右パネル（<c>MainWindow.xaml</c> の旧 DetailPane）とスリムパネル
/// （<c>SidebarLayout.xaml</c>）が別々に持っていた同じ中身をここへ一本化した。
/// スリムパネルの月カレンダーを畳むと右パネルとまったく同じ並び（日付ヘッダ＋
/// クイック入力＋予定の節＋タスクの節＋期限なしタスクの節）になることに気づいた
/// ことがきっかけ。以後、両方の直しはこのファイル1つで済む。
/// </para>
/// <para>
/// <b>DataContext の受け方。</b>この <see cref="UserControl"/> 自身の
/// DataContext はホスト（<c>MainWindow</c> 直下でも <c>SidebarLayout</c> 越しでも）
/// から渡ってくる <c>MainViewModel</c> のまま変えない。中身（XAML の根の
/// <c>Grid</c>）だけを <c>SelectedDay</c> へ差し替え、コマンド類はそこから
/// <c>RelativeSource AncestorType={x:Type views:DayPaneView}</c> で自分自身
/// （＝差し替え前の DataContext）まで登って引く。<c>AncestorType=Window</c> に
/// 頼らないので、この部品が <c>SidebarLayout</c> にもう1段包まれていても
/// 経路は変わらない（右パネルが直に Window の子だったときと同じ1段登るだけで
/// 済む）。
/// </para>
/// </summary>
public partial class DayPaneView : UserControl
{
    /// <summary>
    /// 日送り（◀ ▶）を出すか。
    /// <para>
    /// 右パネル・スリムパネルのどちらも <c>MainViewModel.ShowsDayNav</c> を見るが、
    /// この部品自身はその条件を知らない依存関係プロパティとして持ち、ホスト側の
    /// XAML がどちらもこのプロパティへ同じ値を繋ぐ形にしてある。
    /// </para>
    /// </summary>
    public static readonly DependencyProperty ShowsDayNavProperty = DependencyProperty.Register(
        nameof(ShowsDayNav), typeof(bool), typeof(DayPaneView), new PropertyMetadata(false));

    public bool ShowsDayNav
    {
        get => (bool)GetValue(ShowsDayNavProperty);
        set => SetValue(ShowsDayNavProperty, value);
    }

    /// <summary>
    /// 幅が狭いときに詰めた形にするか。
    /// <para>
    /// 月ビュー（<c>MonthView.xaml.cs</c> の <c>IsCompact</c>）と同じ考え方。
    /// スリムパネルは160px近くまで、右パネルは640pxまで動くので、1つの XAML で
    /// 両方の幅を受け止めるには、狭いときだけ詰める仕掛けが要る。ここでは
    /// ViewModel を経由せず、この部品だけが持つ依存関係プロパティとして
    /// 素朴に幅を見る（月ビューのように件数を数える必要が無いぶん単純）。
    /// </para>
    /// </summary>
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact), typeof(bool), typeof(DayPaneView), new PropertyMetadata(false));

    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        private set => SetValue(IsCompactProperty, value);
    }

    /// <summary>この幅を下回ったら詰めた形にする。実機で確かめていない目安値（報告に記載）。</summary>
    private const double CompactWidthThreshold = 260;

    private readonly Settle _settle;

    public DayPaneView()
    {
        InitializeComponent();

        _settle = new Settle(() => IsCompact = ActualWidth > 0 && ActualWidth < CompactWidthThreshold);
        SizeChanged += (_, _) => _settle.Poke();
    }

    /// <summary>本体（MainWindow / SidebarLayout）から、クイック入力欄へフォーカスするために呼ぶ（項目4）。</summary>
    public void FocusQuickInput()
    {
        QuickInputBox.Focus();
        Keyboard.Focus(QuickInputBox);
    }

    /// <summary>クイック入力は Enter で入れる。Esc は打ちかけを消してフォーカスを外す（項目17）。</summary>
    private void OnQuickKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (DataContext is MainViewModel main) main.QuickText = string.Empty;

            Keyboard.ClearFocus();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter) return;
        if (DataContext is not MainViewModel vm || !vm.QuickCommand.CanExecute(null)) return;

        vm.QuickCommand.Execute(null);
        e.Handled = true;
    }

    // ------------------------------------------------------------------
    // 予定・タスクの行。マウスで指している行を控え、Delete キーで消せるように
    // する（項目8。もとは右パネルだけの機能。同じ行の作りを共有するので、
    // 一本化のついでにスリムパネルでも使えるようになる）
    // ------------------------------------------------------------------

    /// <summary>いまマウスが指している行。Delete キー（項目8）が使う。</summary>
    private FrameworkElement? _pointedRow;

    private void OnRowPointerEntered(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement row) _pointedRow = row;
    }

    private void OnRowPointerExited(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(_pointedRow, sender))
        {
            _pointedRow = null;
        }
    }

    /// <summary>
    /// マウスが指している行を消す。何も指していなければ何もしない。
    /// <para>
    /// 本体（<c>MainWindow.xaml.cs</c>）の Window レベルの Delete キー処理から
    /// 呼ぶ。右パネル用・スリムパネル用の2つの <see cref="DayPaneView"/> が
    /// 同時に画面に出ていることがあるので、「消せたか」を bool で返し、
    /// 呼び出し側がもう一方も試せるようにする。
    /// </para>
    /// </summary>
    public bool DeleteHoveredRow(MainViewModel vm)
    {
        // 一覧が作り直されて、控えた行がもう画面に無いことがある。いま指している行だけを消す
        switch (_pointedRow is { IsMouseOver: true, IsVisible: true } row ? row.DataContext : null)
        {
            case DayEventViewModel ev when vm.DeleteEventCommand.CanExecute(ev):
                vm.DeleteEventCommand.Execute(ev);
                return true;

            case TaskListItemViewModel task when vm.DeleteTaskCommand.CanExecute(task):
                vm.DeleteTaskCommand.Execute(task);
                return true;

            default:
                return false;
        }
    }

    // ------------------------------------------------------------------
    // キーボードで行を選ぶ。Tab か上下キーで移り、Enter で開き、Delete で消す。
    // タスクは Space で済みを切り替える
    // ------------------------------------------------------------------

    private void OnEventRowKeyDown(object sender, KeyEventArgs e)
    {
        if (RowOf<DayEventViewModel>(sender) is not { } row) return;
        if (MoveRowFocus((UIElement)sender, e)) return;

        var command = e.Key switch
        {
            Key.Enter => row.Main.EditEventCommand,
            Key.Delete => row.Main.DeleteEventCommand,
            _ => null,
        };

        if (command is null || Keyboard.Modifiers != ModifierKeys.None || !command.CanExecute(row.Item)) return;

        var restore = RememberRow((FocusableRow)sender);
        command.Execute(row.Item);
        e.Handled = true;
        restore();
    }

    private void OnTaskRowKeyDown(object sender, KeyEventArgs e)
    {
        if (RowOf<TaskListItemViewModel>(sender) is not { } row) return;
        if (MoveRowFocus((UIElement)sender, e)) return;

        var command = e.Key switch
        {
            Key.Enter => row.Main.EditTaskCommand,
            Key.Delete => row.Main.DeleteTaskCommand,
            Key.Space => row.Main.ToggleTaskDoneCommand,
            _ => null,
        };

        if (command is null || Keyboard.Modifiers != ModifierKeys.None || !command.CanExecute(row.Item)) return;

        var restore = RememberRow((FocusableRow)sender);
        command.Execute(row.Item);
        e.Handled = true;
        restore();
    }

    /// <summary>
    /// 開く・消す・済みにすると一覧が作り直され、選んでいた行が消えて焦点が外れる。
    /// 作り直したあとで、同じ項目の行（消したときは同じ位置の行）へ戻す。
    /// </summary>
    private Action RememberRow(FocusableRow row)
    {
        var index = Rows(this).ToList().IndexOf(row);
        var key = KeyOf(row.DataContext);

        return () => Dispatcher.BeginInvoke(() =>
        {
            var rows = Rows(this).ToList();
            if (rows.Count == 0) return;

            var target = rows.FirstOrDefault(r => Equals(KeyOf(r.DataContext), key))
                ?? rows[Math.Clamp(index, 0, rows.Count - 1)];
            Keyboard.Focus(target);
        }, DispatcherPriority.Input);
    }

    private static (Type?, string?) KeyOf(object? item) => item switch
    {
        DayEventViewModel ev => (typeof(DayEventViewModel), ev.Id),
        TaskListItemViewModel task => (typeof(TaskListItemViewModel), task.Id),
        _ => (null, null),
    };

    private static IEnumerable<FocusableRow> Rows(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FocusableRow { IsVisible: true } row) yield return row;

            foreach (var inner in Rows(child)) yield return inner;
        }
    }

    private (MainViewModel Main, T Item)? RowOf<T>(object sender) where T : class =>
        sender is FrameworkElement { DataContext: T item } && DataContext is MainViewModel main
            ? (main, item)
            : null;

    private static bool MoveRowFocus(UIElement row, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down) || Keyboard.Modifiers != ModifierKeys.None) return false;

        var direction = e.Key == Key.Up ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next;
        row.MoveFocus(new TraversalRequest(direction));
        e.Handled = true;
        return true;
    }

    private void OnEventClicked(object sender, MouseButtonEventArgs e)
    {
        // 1回押しで行を選ぶ（面の色が変わり、Enter・Delete・上下キーが効く）
        if (e.ClickCount == 1) (sender as UIElement)?.Focus();

        Open<DayEventViewModel>(sender, e, (main, item) => main.EditEventCommand.Execute(item));
    }

    // ------------------------------------------------------------------
    // タスクの行を押したとき
    //
    // 完了を切り替えるのは、行の左のチェックだけ（XAML の CheckBox が自分のコマンドで受ける）。
    // 以前は行のどこを押しても完了になり、2回押しと区別するために 0.5 秒待っていた。
    // 待っているあいだに別の行を押すと先のチェックが捨てられ、押したのに付かないことがあった。
    //
    // 行のそれ以外の所は、1回押しは何もしない。2回押しで編集を開く。
    // ドラッグでの並べ替えはこれまでどおり（下の OnTaskRowPreviewMouseDown 以下）
    // ------------------------------------------------------------------

    private void OnTaskClicked(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TaskListItemViewModel task) return;
        if (DataContext is not MainViewModel main) return;

        // ゴミ箱・チェックの上は行の操作にしない
        if (IsInteractiveControl(e.OriginalSource as DependencyObject, sender as DependencyObject)) return;

        if (e.ClickCount == 1) (sender as UIElement)?.Focus();

        if (e.ClickCount < 2) return;

        main.EditTaskCommand.Execute(task);
        e.Handled = true;
    }

    /// <summary>日付ラベル（マイルストーン）を2回押すと編集を開く。</summary>
    private void OnMilestoneClicked(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        if ((sender as FrameworkElement)?.DataContext is not MilestoneViewModel milestone) return;
        if (DataContext is not MainViewModel main) return;

        main.EditMilestoneCommand.Execute(milestone);
        e.Handled = true;
    }

    /// <summary>ダブルクリックで編集。1回押しは選ぶだけにする。</summary>
    private void Open<T>(object sender, MouseButtonEventArgs e, Action<MainViewModel, T> open) where T : class
    {
        if (e.ClickCount != 2) return;
        if ((sender as FrameworkElement)?.DataContext is not T item) return;
        if (DataContext is not MainViewModel main) return;

        open(main, item);
        e.Handled = true;
    }

    // ------------------------------------------------------------------
    // タスクの並べ替え（ドラッグ）
    //
    // タスクの行そのものを掴んで上下に落とす。押した点を控えて、しきい値を超えて
    // 動いてから DragDrop を始める（DragSession と同じ手口だが、こちらは独立して
    // 持つ。行の中にチェックボックス・ゴミ箱ボタンがあり、それらを押したときは
    // ドラッグの候補にしない）。ペイロードの型は TaskListItemViewModel にして、
    // 月・週ビューの DragSession（ScheduledTask を運ぶ）とは混ざらないようにしている。
    //
    // 落とせるのは同じ期限日（期限なしなら期限なしどうし）のタスクの上だけ
    // （MainViewModel.CanMoveTask）。しきい値に届かないうちはこれまでどおり
    // OnTaskClicked のクリック・ダブルクリックとして通る
    // ------------------------------------------------------------------

    private Point _taskDragOrigin;
    private TaskListItemViewModel? _taskDragCandidate;

    /// <summary>押した点と行を控える。チェックボックス・ゴミ箱ボタンの上では控えない。</summary>
    private void OnTaskRowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1) return;
        if (IsInteractiveControl(e.OriginalSource as DependencyObject, sender as DependencyObject)) return;
        if ((sender as FrameworkElement)?.DataContext is not TaskListItemViewModel task) return;

        _taskDragOrigin = e.GetPosition(null);
        _taskDragCandidate = task;
    }

    /// <summary>押したまま動かしたらドラッグを始める。しきい値に届かなければ何もしない＝クリックとして通る。</summary>
    private void OnTaskRowDragging(object sender, MouseEventArgs e)
    {
        if (_taskDragCandidate is not { } candidate) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _taskDragCandidate = null;
            return;
        }

        if (sender is not UIElement source) return;

        var now = e.GetPosition(null);
        if (Math.Abs(now.X - _taskDragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - _taskDragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _taskDragCandidate = null;

        DragActivity.DoDragDrop(source, candidate, DragDropEffects.Move);
    }

    /// <summary>タスクの行の上を通っているあいだ。落とせるかどうかをカーソルで示す。</summary>
    private void OnTaskRowDragOver(object sender, DragEventArgs e)
    {
        e.Effects = CanDropTask(sender, e) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>落とされたら、その位置（上半分／下半分）へ入れる。</summary>
    private void OnTaskRowDropped(object sender, DragEventArgs e)
    {
        if (!CanDropTask(sender, e)) return;
        if (DataContext is not MainViewModel main) return;

        var moved = DraggedTask(e);
        var target = (sender as FrameworkElement)?.DataContext as TaskListItemViewModel;

        main.MoveTask(moved, target, IsUpperHalf(sender, e));
        e.Handled = true;
    }

    private bool CanDropTask(object sender, DragEventArgs e) =>
        DataContext is MainViewModel main &&
        main.CanMoveTask(DraggedTask(e), (sender as FrameworkElement)?.DataContext as TaskListItemViewModel);

    private static TaskListItemViewModel? DraggedTask(DragEventArgs e) =>
        e.Data.GetDataPresent(typeof(TaskListItemViewModel))
            ? e.Data.GetData(typeof(TaskListItemViewModel)) as TaskListItemViewModel
            : null;

    /// <summary>行の上半分にいるか。上半分ならその行の上、下半分なら下に入る。</summary>
    private static bool IsUpperHalf(object sender, DragEventArgs e) =>
        sender is not FrameworkElement row || e.GetPosition(row).Y < row.ActualHeight / 2;

    /// <summary>
    /// <paramref name="from"/> が、チェックボックスやボタンなどの操作できる部品か
    /// （その子孫か）を、<paramref name="stopAt"/>（行自身）まで遡って見る。
    /// </summary>
    private static bool IsInteractiveControl(DependencyObject? from, DependencyObject? stopAt)
    {
        for (var node = from; node is not null && !ReferenceEquals(node, stopAt);
             node = TreeWalk.ParentOf(node))
        {
            if (node is ButtonBase) return true;
        }

        return false;
    }
}
