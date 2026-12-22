using System.Globalization;
using Kado.Presentation;
using Kado.Presentation.Links;
using Kado.Presentation.Menus;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Kado.Core.WorkingDays;
using Kado.Presentation.ViewModels;

namespace Kado.App.Converters;

/// <summary>
/// 配色（<c>Application.Resources</c> の辞書）から色を引くコンバーターの目印。
/// <para>
/// 引いたブラシは、バインドの元の値が変わらない限り再評価されない。配色を当て直したあとは
/// 前の配色のブラシが残るので、<c>ThemeBindingRefresh</c> がこの印の付いたコンバーターの
/// バインドだけ結び直す。<b><c>TryFindResource</c> で色を引くコンバーターには必ず付ける</b>
/// （<c>tests/Kado.App.Tests</c> が見張っている）。
/// </para>
/// </summary>
public interface IThemeSensitiveConverter;

/// <summary>true なら表示、false なら畳む。</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility.Visible;
}

/// <summary>
/// タスクから、題名の横に出す印（地球儀・クリップ）の有無を読む。
/// <para>
/// 予定は表示用のデータが印の有無を持っているが、タスクを描くデータ（<c>ScheduledTask</c> など）は
/// Data に置いてあり、リンクの判定（Presentation）を呼べない。そこで、印の部品の
/// <c>DataContext</c> にこの結果を渡して、予定と同じ部品をそのまま使う。
/// </para>
/// </summary>
public sealed class TaskMarksConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        Kado.Presentation.Links.OpenTargets.MarksOf(value as Kado.Data.Models.TaskItem);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>null や空文字なら畳む。補足の行を出し分けるのに使う。</summary>
/// <summary>
/// 値が null でないかを bool にする。
/// <para>
/// ステータス帯の出入りを DataTrigger の EnterActions/ExitActions で
/// アニメーションさせるために使う。null かどうかの比較だけなら
/// <c>Binding.Value="{x:Null}"</c> で足りるが、Trigger の bool 条件として
/// 扱いたいのでここで変換する。
/// </para>
/// </summary>
public sealed class NotNullToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value switch
        {
            null => Visibility.Collapsed,
            string s when string.IsNullOrWhiteSpace(s) => Visibility.Collapsed,
            System.Collections.ICollection { Count: 0 } => Visibility.Collapsed,
            _ => Visibility.Visible,
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// マイルストーンの種類名から色を引く。
/// <para>
/// 名前は取り込んだ文字列そのままで、固定4種に限らない（要件書 4.1）。現行の4種は
/// 配色が決まっているので名前で引き、それ以外は名前のハッシュから既定の系列に割り当てる。
/// 見分けがつけば十分で、同じ名前なら常に同じ色になることのほうが大事。
/// </para>
/// </summary>
public sealed class MilestoneBrushConverter : IValueConverter, IThemeSensitiveConverter
{
    /// <summary>面と文字、どちらを返すか。XAML から ConverterParameter で指定する。</summary>
    public const string FaceParameter = "Face";

    private static readonly string[] FallbackFaceKeys =
    [
        "MilestoneSpecFaceBrush", "MilestoneGoFaceBrush", "MilestoneSFaceBrush", "MilestoneMFaceBrush",
    ];

    private static readonly string[] FallbackTextKeys =
    [
        "MilestoneSpecTextBrush", "MilestoneGoTextBrush", "MilestoneSTextBrush", "MilestoneMTextBrush",
    ];

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var name = value switch
        {
            Milestone milestone => milestone.Name,
            string text => text,
            _ => null,
        };

        if (name is null) return null;

        var wantFace = string.Equals(parameter as string, FaceParameter, StringComparison.Ordinal);
        var key = ResolveKey(name, wantFace);

        // 配色を当て直すまで同じ結果を使い回す（ThemeResources）
        return ThemeResources.Find(key);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static string ResolveKey(string name, bool wantFace) => name switch
    {
        "仕様期限" => wantFace ? "MilestoneSpecFaceBrush" : "MilestoneSpecTextBrush",
        "1次GO" => wantFace ? "MilestoneGoFaceBrush" : "MilestoneGoTextBrush",
        "S中日程" => wantFace ? "MilestoneSFaceBrush" : "MilestoneSTextBrush",
        "M中日程" => wantFace ? "MilestoneMFaceBrush" : "MilestoneMTextBrush",

        // 実働日データから起こす2つの印。名前のハッシュ任せにすると、
        // 他の名前と同じ色になったり、種類の追加で色が入れ替わったりする
        CalendarWorkspace.ClosedDayTitle => wantFace ? "ClosedDayFaceBrush" : "ClosedDayTextBrush",
        CalendarWorkspace.OpenDayTitle => wantFace ? "OpenDayFaceBrush" : "OpenDayTextBrush",

        // 知らない名前。名前から決まる添字を使い、同じ名前には常に同じ色を割り当てる
        _ => (wantFace ? FallbackFaceKeys : FallbackTextKeys)[StableIndex(name, FallbackFaceKeys.Length)],
    };

    private static int StableIndex(string name, int count)
    {
        // string.GetHashCode は実行ごとに変わるため使えない。色が毎回変わってしまう
        var hash = 17;
        foreach (var c in name) hash = unchecked(hash * 31 + c);
        return Math.Abs(hash % count);
    }
}

/// <summary>
/// 年ビューの印の色。
/// <para>
/// 日付の行の印（仕様期限・1次GO など）は名前ごとに色が決まっている。ふつうの
/// 予定は所属カレンダーの色。どちらなのかは印自身が持っている。
/// </para>
/// </summary>
public sealed class DayMarkBrushConverter : IValueConverter, IThemeSensitiveConverter
{
    private static readonly MilestoneBrushConverter Milestones = new();
    private static readonly EventColorBrushConverter Events = new();

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not Kado.Presentation.ViewModels.DayMark mark) return null;

        return mark.MilestoneName is { Length: > 0 } name
            ? Milestones.Convert(name, targetType, parameter!, culture)
            : Events.Convert(mark.Color!, targetType, parameter!, culture);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>期限の強調度から文字色を引く。</summary>
public sealed class DueEmphasisBrushConverter : IValueConverter, IThemeSensitiveConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        ThemeResources.Find(value switch
        {
            DueEmphasis.Overdue => "SundayBrush",   // 超過は赤（要件書 4.4）
            DueEmphasis.Today => "AccentBrush",
            _ => "Ink3Brush",
        });

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>予定の開始時刻。終日なら「終日」。</summary>
public sealed class EventTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is TimeOnly time ? time.ToString("HH:mm", CultureInfo.InvariantCulture) : "終日";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 予定の色から帯のブラシを作る。
/// <para>
/// 色は所属カレンダーで決まる（<c>ICalendarPalette</c>）。決まっていなければ
/// 既定のアクセント色に倒す。
/// </para>
/// <para>
/// <b>表示のときだけ</b>、いまの配色の地（PanelColor）に対するコントラストが 3:1 に満たない色を、
/// 明るさだけ直して使う（<see cref="Kado.Presentation.Infrastructure.DisplayColor"/>）。保存している色・Google に送る色は
/// 変えない。配色を替えたら結び直す（<see cref="IThemeSensitiveConverter"/>）。
/// </para>
/// </summary>
public sealed class EventColorBrushConverter : IValueConverter, IThemeSensitiveConverter
{
    /// <summary>
    /// 色の文字列と地の色ごとに、凍結したブラシを1つだけ作って使い回す（<see cref="BrushCache"/>）。
    /// 壊れた色・色なしは、既定のアクセント色（配色の辞書から。当て直すまで使い回す）。
    /// </summary>
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string { Length: > 0 } hex && BrushCache.Solid(hex, DisplayBackground.Current()) is { } brush
            ? brush
            : ThemeResources.Find("AccentBrush");

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 予定の色から面のブラシを作る。
/// <para>帯の色を薄く敷く（<see cref="BrushCache.FaceAlpha"/>）。帯と同じく、地に合わせて明るさを直した色を使う。</para>
/// </summary>
public sealed class EventColorFaceConverter : IValueConverter, IThemeSensitiveConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string { Length: > 0 } hex && BrushCache.Face(hex, DisplayBackground.Current()) is { } brush
            ? brush

            // 既定の藍には専用の面色がある
            : ThemeResources.Find("AccentSoftBrush");

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// <c>#rrggbb</c> の文字列からブラシを作る。
/// <para>カレンダーの色を<b>元のまま</b>出す（色を選ぶ画面の見本）。色はデータ側が文字列で持っているため。</para>
/// </summary>
public sealed class HexBrushConverter : IValueConverter
{
    /// <summary>
    /// 取り込んだ色が壊れていても表示は続ける。見本が出ないだけで済ませる（null）。
    /// 同じ色の文字列には、凍結した同じブラシを返す（<see cref="BrushCache"/>）。
    /// </summary>
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string { Length: > 0 } hex ? BrushCache.Solid(hex) : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// <c>#rrggbb</c> の文字列から、いまの配色の地に合わせて明るさを直したブラシを作る（表示専用）。
/// <para>
/// 左パネルの一覧・右クリックメニューの色の四角に使う。予定の帯（<see cref="EventColorBrushConverter"/>）と
/// 同じ色で出すため。色を選ぶ画面の見本は <see cref="HexBrushConverter"/>（元の色のまま）。
/// </para>
/// </summary>
public sealed class DisplayHexBrushConverter : IValueConverter, IThemeSensitiveConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string { Length: > 0 } hex ? BrushCache.Solid(hex, DisplayBackground.Current()) : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>色を表示に合わせて直すときの「地」。いまの配色の PanelColor。</summary>
internal static class DisplayBackground
{
    /// <summary>辞書から引けなければ白（ライトの Panel）。</summary>
    public static System.Windows.Media.Color Current() =>
        ThemeResources.Find("PanelColor") is System.Windows.Media.Color color
            ? color
            : System.Windows.Media.Colors.White;
}

/// <summary>false なら表示、true なら畳む。</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility.Collapsed;
}

/// <summary>
/// 列挙値が <c>ConverterParameter</c> と一致するか。
/// <para>ビュー切替のセグメントを、コマンドを挟まずに双方向で結ぶのに使う。</para>
/// </summary>
public sealed class EnumToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is not null && parameter is string name &&
        string.Equals(value.ToString(), name, StringComparison.Ordinal);

    /// <summary>チェックが入ったときだけ値を返す。外れたときは他のボタンが値を入れる。</summary>
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true && parameter is string name
            ? Enum.Parse(targetType, name)
            : Binding.DoNothing;
}

/// <summary>
/// <see cref="DateOnly"/> と <see cref="DateTime"/> をつなぐ。
/// <para>
/// WPF の DatePicker は <see cref="DateTime"/> しか扱えない。モデル側を
/// DateTime に寄せると時刻の無い日付に 0 時が付いて回るので、ここで変換する。
/// </para>
/// </summary>
public sealed class DateOnlyToDateTimeConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is DateOnly date ? date.ToDateTime(TimeOnly.MinValue) : null;

    public object? ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is DateTime dateTime ? DateOnly.FromDateTime(dateTime) : null;
}

/// <summary>
/// 時間軸の上端からの位置を余白に変える。
/// <para>
/// ブロックは横に伸ばしたいので Canvas には置けない。上端からの距離を
/// <see cref="Thickness"/> の上側に入れ、左右は <c>2</c> 空けて重なりを避ける。
/// </para>
/// </summary>
public sealed class TimelineOffsetToMarginConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double top ? new Thickness(2, top, 2, 0) : new Thickness(2, 0, 2, 0);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 幅から一定量を引き、上限で頭打ちにする。
/// <para>
/// ステータス帯の <c>MaxWidth</c> を「本体の幅 − 余白」に結ぶために使う。広い
/// ウィンドウでは既定の上限（560）で止め、狭い帯（最小160px）では
/// <c>Root.ActualWidth</c> ぴったりまで伸びて左右の縁にくっつくのを避ける。
/// <c>ConverterParameter</c> に <c>"引く量:上限"</c>（例: <c>"24:560"</c>）を渡す。
/// </para>
/// </summary>
public sealed class ShrinkWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double width) return double.PositiveInfinity;

        double margin = 24, cap = double.PositiveInfinity;
        if (parameter is string s)
        {
            var parts = s.Split(':');
            if (parts.Length > 0) double.TryParse(parts[0], out margin);
            if (parts.Length > 1) double.TryParse(parts[1], out cap);
        }

        return Math.Min(cap, Math.Max(0, width - margin));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 同期の状態を丸印の色にする。
/// <para>
/// 文字を読まなくても状態が分かるようにする。ただし色だけに頼らせない。
/// 隣の文字にも同じ内容を出してある。
/// </para>
/// </summary>
public sealed class SyncStateBrushConverter : IValueConverter, IThemeSensitiveConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var key = value as SyncState? switch
        {
            SyncState.Idle => "CategoryGreenBrush",
            SyncState.Running => "AccentBrush",
            SyncState.Warned => "CategoryAmberBrush",
            SyncState.Failed => "SundayBrush",

            // 繋いでいないときは目立たせない。異常ではないため
            _ => "Ink3Brush",
        };

        return ThemeResources.Find(key) ?? ThemeResources.Find("Ink3Brush");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 同期の丸が「警告・失敗」を示しているかどうか。
/// 色だけに頼らせないよう、丸の中に「！」を出すかどうかをここで決める（項目10）。
/// </summary>
public sealed class SyncStateIsAlertConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value as SyncState? is SyncState.Warned or SyncState.Failed ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// すべて true のときだけ出す。
/// <para>
/// 条件が2つ以上ある出し分けに使う。Style の中の条件で書くと、名前で指した要素が
/// 解けずに黙って出なくなることがある。こちらは Style を通らないので確実。
/// </para>
/// </summary>
public sealed class AllTrueToVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is { Length: > 0 } && values.All(v => v is true)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 右クリックされた行の中身（<c>PlacementTarget.DataContext</c>）から、開けるリンクと添付を読む。
/// <para>
/// 右クリックメニューの「リンクを開く」「添付を開く」の項目が、自分の <c>DataContext</c> にこの結果
/// （<see cref="OpenTargets"/>）を置く。行の型は画面ごとに違うので、振り分けは
/// <see cref="OpenTargets.From"/> に任せる。
/// </para>
/// </summary>
public sealed class OpenTargetsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        OpenTargets.From(value);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 「添付を開く」の子メニューの項目を作る。値は、本体の <c>MainViewModel</c> と <see cref="OpenTargets"/>。
/// <para>
/// 子メニューの項目は別のポップアップに出るので、<c>RelativeSource AncestorType=ContextMenu</c> で
/// 本体をたどれない。押したときのコマンドを、項目自身に持たせて渡す（<c>MainViewModel.AttachmentMenuItems</c>）。
/// </para>
/// </summary>
public sealed class AttachmentMenuItemsConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [Kado.Presentation.ViewModels.MainViewModel main, OpenTargets targets]
            ? main.AttachmentMenuItems(targets)
            : Array.Empty<OpenMenuItem>();

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 予定の右クリックメニューの出し分け（<see cref="EventMenuInfo"/>）を作る。
/// 値は、本体の <c>MainViewModel</c>（右クリックされた要素の <c>Tag</c>）と、右クリックされた行
/// （<c>PlacementTarget.DataContext</c>）。
/// <para>
/// 行の型は画面ごとに違うが、振り分けは <c>MainViewModel.EventMenuFor</c> が持つので、
/// メニュー側はどの画面でも同じ書き方で済む（<see cref="OpenTargetsConverter"/> と同じ作り）。
/// 項目の押せる・押せない、押せない理由、「編集」か「詳細を見る」か、移し先の一覧を決める。
/// </para>
/// </summary>
public sealed class EventMenuInfoConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [MainViewModel main, var entry, ..] ? main.EventMenuFor(entry) : EventMenuInfo.Unavailable;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// タスクの右クリックメニューの出し分け（<see cref="TaskMenuInfo"/>）を作る。
/// 値は <see cref="EventMenuInfoConverter"/> と同じ。
/// </summary>
public sealed class TaskMenuInfoConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [MainViewModel main, var entry, ..] ? main.TaskMenuFor(entry) : TaskMenuInfo.Unavailable;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 日付・空き時間の右クリックメニューの出し分け（<see cref="DayMenuInfo"/>）を作る。
/// <para>
/// 値は、本体の <c>MainViewModel</c>、右クリックされた場所の中身（<c>PlacementTarget.DataContext</c>）、
/// 時間帯の上で右クリックしたときの時刻（<see cref="Views.DayMenu.TimeProperty"/>。無ければ null）、
/// いま出しているビュー。<b>最後のビューは読まない</b>。変わったときに作り直させる（「今いるビューと同じものは
/// 出さない」ので、右ペインのように、ビューが変わっても残る場所では出し分けが変わる）ための目印。
/// </para>
/// </summary>
public sealed class DayMenuInfoConverter : IMultiValueConverter
{
    public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [MainViewModel main, var entry, ..]) return null;

        var time = values.Length > 2 && values[2] is TimeOnly at ? at : (TimeOnly?)null;

        return main.DayMenuFor(entry, time);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// ドックグリップ（<c>DockGrip</c>）の掴みしろぶん、画面の内側の辺にだけ
/// 8px の余地を作る。
/// <para>
/// 以前は <c>DockPanel</c> 全体に <c>Margin</c> を掛けていたが、それだと
/// マージンぶんが素通りして窓の背景（<c>BackgroundBrush</c>、暗い色）が
/// そのまま見え、パネルの色との境に隙間があるように見えていた。
/// ここでは <c>Padding</c>／<c>Margin</c> の対象を「色を塗っている入れ物」
/// ではなく「その中身」に絞り、入れ物自身は窓の端まで自分の色で塗り切る。
/// </para>
/// <para>
/// どのパネルが窓の内側の辺に触れているかは、開いているパネルの並び
/// （左・中央・右）のうち先頭／末尾で決まる。ここは3つの
/// <c>bool</c> を見るだけの分岐で、<c>Style</c> の中の
/// <c>MultiDataTrigger</c> を何本も重ねるより確実（<see cref="AllTrueToVisibilityConverter"/>
/// と同じ理由）。
/// </para>
/// <para>
/// <c>ConverterParameter</c> は対象を表す文字列。<c>"Toolbar"</c> は
/// どのパネルが出ていても関係なく常に対象（ツールバーは常に窓いっぱいの帯
/// なので）。<c>"Side"</c>／<c>"Main"</c>／<c>"Detail"</c> は、それぞれの
/// パネルが実際に窓の内側の辺に触れているときだけ余地を返す（旧「スリム」
/// パネルは右パネルへ統合済み）。
/// </para>
/// </summary>
public sealed class EdgePaddingConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [bool isAtEdge, bool isAtLeft, bool side, bool main, bool detail])
            return new Thickness(0);

        // 端に寄せていないときは窓自身の掴みしろがあるので余地を空けない
        if (!isAtEdge) return new Thickness(0);

        var pane = parameter as string;
        var innerLeft = new Thickness(8, 0, 0, 0);
        var innerRight = new Thickness(0, 0, 8, 0);
        var none = new Thickness(0);

        // ツールバーは窓いっぱいの1本の帯。出ているパネルに関わらず内側の辺が対象
        if (pane == "Toolbar") return isAtLeft ? innerRight : innerLeft;

        if (isAtLeft)
        {
            // 左端に寄せていれば内側は右。開いている中でいちばん右（列の並びは
            // 左・中央・右の順）のパネルだけが窓の右の辺に触れる
            var trailing = detail ? "Detail" : main ? "Main" : side ? "Side" : null;
            return pane == trailing ? innerRight : none;
        }

        // 右端に寄せていれば内側は左。開いている中でいちばん左のパネルだけが
        // 窓の左の辺に触れる
        var leading = side ? "Side" : main ? "Main" : detail ? "Detail" : null;
        return pane == leading ? innerLeft : none;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 時間軸の予定の置き場所。値は順に、上端の位置・レーン・レーンの数・列の幅。
/// </summary>
public sealed class TimelineLaneToMarginConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [double top, int lane, int count, double width]) return new Thickness(0);
        if (count <= 1 || width <= 0) return new Thickness(0, top, 0, 0);

        var step = width / count;

        // 隣との間に 1px の隙間を空ける
        return new Thickness(step * lane, top, Math.Max(step * (count - 1 - lane), 0) + (lane < count - 1 ? 1 : 0), 0);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
