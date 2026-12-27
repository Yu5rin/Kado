using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Kado.Presentation.ViewModels;

namespace Kado.App.Views;

/// <summary>
/// 画面の隅に出す知らせ。数秒で消える。
/// <para>押すと本体を前に出す。閉じるボタンでも消える。</para>
/// </summary>
public partial class ToastWindow : Window
{
    /// <summary>いま出ているもの。下から積み上げるために控える。</summary>
    private static readonly List<ToastWindow> Shown = [];

    private readonly DispatcherTimer _life = new() { Interval = TimeSpan.FromSeconds(10) };

    private readonly DateOnly? _date;

    public ToastWindow(string title, string message, DateOnly? date = null)
    {
        InitializeComponent();
        _date = date;

        // 読んでいるあいだは消さない
        MouseEnter += (_, _) => _life.Stop();
        MouseLeave += (_, _) =>
        {
            if (!_persistent) _life.Start();
        };

        TitleText.Text = title;
        MessageText.Text = message;

        _life.Tick += (_, _) => Close();

        Loaded += (_, _) =>
        {
            Place();
            if (!_persistent) _life.Start();
        };

        // 高さは中身で決まる。決まってから置き直さないと、画面の外にはみ出す
        SizeChanged += (_, _) => Place();

        Closed += (_, _) =>
        {
            _life.Stop();
            Shown.Remove(this);
            Restack();
        };
    }

    /// <summary>知らせを出す。</summary>
    /// <param name="title">見出し。</param>
    /// <param name="message">本文。</param>
    /// <param name="withSound">音を鳴らすか。続けて何件も出すときは最初の1件だけにする。</param>
    public static void Show(string title, string message, bool withSound = true, DateOnly? date = null)
    {
        // 古いものから引っ込める。積み上がると画面が埋まる
        while (Shown.Count >= MaxShown && Shown.FirstOrDefault(t => !t._persistent) is { } oldest) oldest.Close();

        var toast = new ToastWindow(title, message, date);
        Shown.Add(toast);

        // 触らせない。入力を奪うと、打っている最中に文字が飛ぶ
        toast.Show();

        if (withSound) PlaySound();
    }

    /// <summary>
    /// 音で気づかせる。
    /// <para>
    /// 画面を見ていないときに出しても意味がない。Windows の「メッセージ（情報）」の
    /// 音を借りる。利用者が音を切っていれば鳴らない。
    /// </para>
    /// </summary>
    private static void PlaySound()
    {
        try
        {
            System.Media.SystemSounds.Asterisk.Play();
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
        {
            // 鳴らせなくても知らせは出す
        }
    }

    /// <summary>
    /// 消えない知らせ（確認中の表示や、読んで閉じてもらう失敗）。閉じるのは呼んだ側か利用者。
    /// </summary>
    public static ToastWindow ShowPersistent(string title, string message)
    {
        var toast = new ToastWindow(title, message) { _persistent = true };
        Shown.Add(toast);
        toast.Show();
        return toast;
    }

    private bool _persistent;

    /// <summary>積み上げの上限。これ以上は画面を埋めるだけ。</summary>
    public const int MaxShown = 4;

    /// <summary>いま出ている数。</summary>
    public static int Count => Shown.Count;

    /// <summary>右下に置く。すでに出ているものがあれば、その上に積む。</summary>
    private void Place()
    {
        var area = SystemParameters.WorkArea;

        Left = area.Right - Width;
        Top = area.Bottom - OffsetOf(Shown.IndexOf(this)) - ActualHeight;
    }

    /// <summary>1つ消えたら、残りを詰め直す。</summary>
    private static void Restack()
    {
        var area = SystemParameters.WorkArea;

        for (var i = 0; i < Shown.Count; i++)
        {
            Shown[i].Top = area.Bottom - OffsetOf(i) - Shown[i].ActualHeight;
        }
    }

    /// <summary>下に積んだ小窓の実際の高さを足す。本文の長さで高さが変わる。</summary>
    private static double OffsetOf(int index) => Shown.Take(Math.Max(index, 0)).Sum(t => t.ActualHeight + Gap);

    private void OnClicked(object sender, MouseButtonEventArgs e)
    {
        // Activate だけでは、トレイに入っている本体やスライド・ピン留めの本体は出てこない。
        // 2本目を起動したときと同じ App.BringToFront（ShellController.Show）を通す
        // 失敗の知らせは読むためのもの。押しても本体は前に出さず、閉じるだけ
        if (!_persistent) (Application.Current as App)?.BringToFront();

        // 知らせた日を選んで、右パネルにその予定を出す
        if (_date is { } day
            && Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault()?.DataContext is MainViewModel main)
        {
            main.SelectedDate = day;
        }

        Close();
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    /// <summary>積んだ小窓のあいだの余白。</summary>
    private const double Gap = 4;
}
