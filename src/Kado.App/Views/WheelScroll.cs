using System.Windows;
using System.Windows.Controls;

namespace Kado.App.Views;

/// <summary>
/// ホイールを「前後へ送る」に使うか「中身を送る」に使うかの判断。
/// <para>
/// ビューはトンネルの <c>PreviewMouseWheel</c> で受けるので、何もしないと内側の
/// <see cref="ScrollViewer"/> より先に食べてしまう。上下に余地がある場所の上では譲る。
/// </para>
/// </summary>
internal static class WheelScroll
{
    public static bool InsideScrollable(object? source, DependencyObject root)
    {
        for (var node = source as DependencyObject; node is not null && node != root; node = TreeWalk.ParentOf(node))
        {
            if (node is ScrollViewer { ScrollableHeight: > 0 }) return true;
        }

        return false;
    }
}
