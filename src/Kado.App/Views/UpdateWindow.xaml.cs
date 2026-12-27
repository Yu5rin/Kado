using System.Windows;
using Kado.Presentation.Update;

namespace Kado.App.Views;

internal enum UpdateChoice
{
    Later,
    Install,
    OpenPage,
}

/// <summary>新しい版の案内。何をするかは呼んだ側が受け持つ。</summary>
public partial class UpdateWindow : Window
{
    private UpdateChoice _choice = UpdateChoice.Later;

    private UpdateWindow(UpdateVersion current, UpdateRelease release, string? cannotInstall)
    {
        InitializeComponent();

        VersionText.Text = $"いまの版：{current}　新しい版：{release.Version}";

        if (release.Notes is { Length: > 0 } notes) NotesText.Text = notes;
        else NotesBox.Visibility = Visibility.Collapsed;

        HowText.Text = cannotInstall
            ?? "ダウンロードして照合（SHA256）してから入れ替え、Kado を再起動します。設定やデータはそのまま残ります。";

        if (cannotInstall is not null)
        {
            InstallButton.Visibility = Visibility.Collapsed;
            InstallButton.IsDefault = false;
            PageLastButton.Visibility = Visibility.Collapsed;
            PageFirstButton.Visibility = Visibility.Visible;
            PageFirstButton.IsDefault = true;
        }
    }

    internal static UpdateChoice Ask(Window? owner, UpdateVersion current, UpdateRelease release, string? cannotInstall)
    {
        var window = new UpdateWindow(current, release, cannotInstall);

        if (owner is { IsVisible: true }) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        window.ShowDialog();
        return window._choice;
    }

    private void Install_Click(object sender, RoutedEventArgs e)
    {
        _choice = UpdateChoice.Install;
        Close();
    }

    private void Page_Click(object sender, RoutedEventArgs e)
    {
        _choice = UpdateChoice.OpenPage;
        Close();
    }
}
