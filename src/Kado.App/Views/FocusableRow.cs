using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Kado.App.Views;

/// <summary>
/// キーボードで選べる行。右パネルの予定とタスクに使う。
/// <para>
/// 型を分けるのは2つの理由から。本体のキー割当が、この行にフォーカスがあるあいだは矢印・Enter・Delete を
/// 奪わないようにする（<c>KeyFocusPolicy</c>）。もう1つは、読み上げに行を1件として見せる。
/// </para>
/// </summary>
public sealed class FocusableRow : Border
{
    /// <summary>
    /// Enter で右クリックと同じメニューを開くか。一覧・月・週・日の予定とタスクに使う。
    /// 右パネルの行は Enter で直接編集するので使わない。
    /// </summary>
    public bool OpensMenuOnEnter { get; set; }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (!OpensMenuOnEnter || e.Key != Key.Enter || ContextMenu is not { } menu) return;

        // 共有のメニューなので、閉じたら置き場所を戻す（右クリックはマウスの位置に出す）
        menu.PlacementTarget = this;
        menu.Placement = PlacementMode.Bottom;
        menu.Closed += RestorePlacement;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private static void RestorePlacement(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        menu.ClearValue(ContextMenu.PlacementProperty);
        menu.Closed -= RestorePlacement;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
