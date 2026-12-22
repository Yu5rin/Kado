using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Kado.Presentation.ViewModels;

namespace Kado.App.Views;

/// <summary>
/// 実働日計算パネル。
/// <para>数えるだけなので、閉じる以外の操作を置かない。工程逆算の「結果をコピー」だけ、
/// クリップボードが WPF 側の機能なのでここで橋渡しする。</para>
/// </summary>
public partial class WorkdayCalculatorWindow : Window
{
    public WorkdayCalculatorWindow(WorkdayCalculatorViewModel calculator)
    {
        ArgumentNullException.ThrowIfNull(calculator);

        InitializeComponent();
        DataContext = calculator;

        // 低い画面や拡大表示で、下が作業領域の外に出ないようにする
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);

        calculator.ConfirmRemoval = (title, message) =>
            ConfirmWindow.Ask(this, title, message, "削除する", "キャンセル");

        // ViewModel はクリップボードを知らない（WPF に依存しないため）。文字列を
        // 受け取ってこちらで貼るだけにする
        calculator.CopyText = text =>
        {
            try
            {
                Clipboard.SetText(text);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // 他のアプリがクリップボードを掴んでいると失敗することがある。
                // 数えるだけの道具なので、失敗してもこの画面は落とさない
            }
        };

        // 「閉じる」も Esc も、フォーカスを動かさずに閉じる。いまは実働日数欄が
        // PropertyChanged で確定するので実害は無いが、閉じ方によらず確定させておく
        Closing += (_, _) => CommitFocusedBinding();

        // モードレス（Show）なので IsCancel では閉じない。Esc は窓で受けて閉じる
        ModelessWindow.CloseOnEscape(this);
    }

    /// <summary>「閉じる」。モードレスの窓は <c>IsCancel</c> だけでは閉じないので、自分で閉じる。</summary>
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>いまフォーカスしている要素の Text 系バインディングを確定させる。</summary>
    private static void CommitFocusedBinding()
    {
        if (Keyboard.FocusedElement is TextBox box) box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
    }
}
