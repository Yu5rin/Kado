using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Kado.Presentation.ViewModels;

namespace Kado.App.Views;

/// <summary>表示時間帯の外にある予定の件数と、その一覧。</summary>
public partial class OutsideHoursButton : UserControl
{
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(OutsideHoursButton), new PropertyMetadata(null));

    public static readonly DependencyProperty BlocksProperty = DependencyProperty.Register(
        nameof(Blocks), typeof(IReadOnlyList<TimeBlockViewModel>), typeof(OutsideHoursButton),
        new PropertyMetadata(null));

    public OutsideHoursButton() => InitializeComponent();

    /// <summary>「時間外（前） 2件」。null なら出さない。</summary>
    public string? Label
    {
        get => (string?)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    /// <summary>一覧に出す予定。</summary>
    public IReadOnlyList<TimeBlockViewModel>? Blocks
    {
        get => (IReadOnlyList<TimeBlockViewModel>?)GetValue(BlocksProperty);
        set => SetValue(BlocksProperty, value);
    }

    private void OnOpenClicked(object sender, RoutedEventArgs e)
    {
        if (Blocks is not { Count: > 0 } blocks) return;
        if (Window.GetWindow(this)?.DataContext is not MainViewModel main) return;

        var menu = new ContextMenu { PlacementTarget = Open, Placement = PlacementMode.Bottom };

        foreach (var block in blocks)
        {
            // 題名の「_」をアクセスキーと読まれないように、TextBlock で渡す
            var item = new MenuItem { Header = new TextBlock { Text = $"{block.TimeText}　{block.Title}" } };
            item.Click += (_, _) => main.EditBlockCommand.Execute(block);
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }
}
