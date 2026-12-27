using System.ComponentModel;
using System.Windows;

namespace Kado.App.Views;

/// <summary>更新中の小窓。<see cref="Finish"/> を呼ぶまで閉じない。</summary>
public partial class UpdateProgressWindow : Window
{
    private bool _finished;

    public UpdateProgressWindow() => InitializeComponent();

    public void Finish()
    {
        _finished = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Windows の終了は妨げない
        if (!_finished && Application.Current is App { IsSessionEnding: false }) e.Cancel = true;

        base.OnClosing(e);
    }
}
