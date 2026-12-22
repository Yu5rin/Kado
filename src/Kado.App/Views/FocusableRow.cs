using System.Windows.Automation.Peers;
using System.Windows.Controls;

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
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
