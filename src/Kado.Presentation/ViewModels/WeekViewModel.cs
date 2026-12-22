using System.Globalization;
using Kado.Core.WorkingDays;
using Kado.Data.Models;
using Kado.Data.Repositories;
using Kado.Presentation.Infrastructure;

namespace Kado.Presentation.ViewModels;

/// <summary>
/// 時間軸に置く、時刻付きの予定1件。
/// <para>
/// 位置は分ではなく<b>高さそのもの</b>で持つ。モックの1時間 44px に対して
/// 開始・長さを何度も掛け算するより、置き場所を1か所で決めるほうが崩れにくい。
/// </para>
/// </summary>
public sealed class TimeBlockViewModel
{
    internal TimeBlockViewModel(string id, string title, TimeOnly start, TimeOnly end,
        double top, double height, string? color, string? location, CalendarEvent? source = null,
        DateOnly? date = null)
    {
        Source = source;
        Date = date;
        Id = id;
        Title = title;
        Start = start;
        End = end;
        Top = top;
        Height = height;
        Color = color;
        Location = location;
        _marks = Links.OpenTargets.MarksOf(source);
    }

    // 題名の横の印。作るときに1回だけ判断して持つ（再描画のたびに JSON を読み直さない）
    private readonly Links.EventMarkSet _marks;

    /// <summary>題名の横に地球儀を出すか（右クリックの「リンクを開く」と同じ条件）。</summary>
    public bool HasLink => _marks.HasLink;

    /// <summary>題名の横にクリップを出すか（右クリックの「添付を開く」と同じ条件）。</summary>
    public bool HasAttachments => _marks.HasAttachments;

    public string Id { get; }

    /// <summary>
    /// 元の予定。右クリックメニューの「リンクを開く」「添付を開く」が、開ける先を読むのに使う
    /// （<see cref="Links.OpenTargets.From"/>）。
    /// </summary>
    public CalendarEvent? Source { get; }

    /// <summary>
    /// このブロックが出ている日。繰り返しの予定は1件の元の予定が何日にも現れるので、右クリックメニューの
    /// 「複製」「題名と日時をコピー」が、どの回かを知るのに使う。
    /// </summary>
    public DateOnly? Date { get; }

    public string Title { get; }

    public TimeOnly Start { get; }

    public TimeOnly End { get; }

    /// <summary>時間軸の上端からの位置。</summary>
    public double Top { get; }

    /// <summary>高さ。下の罫線と重ならないよう少し詰めてある。</summary>
    public double Height { get; }

    /// <summary>重なる予定を横に並べるときの、左から何番目か（0 始まり）。</summary>
    public int Lane { get; internal set; }

    /// <summary>重なりのかたまりで横に並ぶ本数。重ならなければ 1。</summary>
    public int LaneCount { get; internal set; } = 1;

    /// <summary>帯の色（<c>#rrggbb</c>）。所属カレンダーで決まる。null なら既定のアクセント色。</summary>
    public string? Color { get; }

    public string? Location { get; }

    /// <summary>「09:00」。ブロックには書かず、マウスを載せたときの説明に使う。</summary>
    public string TimeText => Start.ToString("HH:mm", CultureInfo.InvariantCulture);

    public string Tooltip => Location is { Length: > 0 }
        ? $"{TimeText}–{End:HH:mm} {Title}（{Location}）"
        : $"{TimeText}–{End:HH:mm} {Title}";
}

/// <summary>
/// 週ビューの1日分の列。
/// <para>日ビューはこれを1本だけ並べたものとして扱う。</para>
/// </summary>
public sealed class WeekDayColumnViewModel : ObservableObject
{
    private static readonly string[] JapaneseDayNames = ["日", "月", "火", "水", "木", "金", "土"];

    internal WeekDayColumnViewModel(DateOnly date, DateOnly today, WorkingDayCalendar workingDays,
        string? holidayName, IReadOnlyList<ScheduledEvent> allDay, IReadOnlyList<ScheduledTask> tasks,
        IReadOnlyList<TimeBlockViewModel> blocks, ICalendarPalette palette,
        IReadOnlyList<MilestoneViewModel>? milestones = null,
        IReadOnlyList<TimeBlockViewModel>? earlier = null,
        IReadOnlyList<TimeBlockViewModel>? later = null)
    {
        EarlierBlocks = earlier ?? [];
        LaterBlocks = later ?? [];
        Date = date;
        IsToday = date == today;
        HolidayName = holidayName;
        AllDayEvents = allDay
            .Select(e => new EventChipViewModel(e, palette.ColorOf(e.Source.CalendarId)))
            .ToArray();
        Tasks = tasks;
        Blocks = blocks;

        HasWorkingDayData = workingDays.HasDataFor(date);
        IsWorkingDay = workingDays.IsWorkingDay(date);
        Milestones = milestones ?? [];
        WorkingDayIndex = workingDays.IndexInMonth(date);
    }

    public DateOnly Date { get; }

    public int DayNumber => Date.Day;

    /// <summary>「木」。祝日名があれば見出しに続けて出す。</summary>
    public string DayName => JapaneseDayNames[(int)Date.DayOfWeek];

    /// <summary>「木 敬老の日」。祝日でなければ曜日だけ。</summary>
    public string HeaderText => HolidayName is { Length: > 0 } name ? $"{DayName} {name}" : DayName;

    public string? HolidayName { get; }

    public bool IsToday { get; }

    public bool IsSunday => Date.DayOfWeek == DayOfWeek.Sunday;

    /// <inheritdoc cref="DayCellViewModel.IsSundayLike"/>
    public bool IsSundayLike => IsSunday || HolidayName is { Length: > 0 };

    public bool IsSaturday => Date.DayOfWeek == DayOfWeek.Saturday;

    /// <summary>
    /// 選んでいる日か。
    /// <para>
    /// 見出しを押すと右ペインがその日に入れ替わる。どの日を見ているのかを
    /// 列の見出しにも出しておかないと、右ペインとの対応が分からない。
    /// </para>
    /// </summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    private bool _isSelected;

    public bool HasWorkingDayData { get; }

    public bool IsWorkingDay { get; }

    /// <summary>非稼働日は面を沈める。データ範囲外は判断できないので沈めない。</summary>
    public bool IsDimmed => HasWorkingDayData && !IsWorkingDay;

    /// <inheritdoc cref="DayCellViewModel.IsWorkingDayLit"/>
    public bool IsWorkingDayLit => HasWorkingDayData && IsWorkingDay;

    public IReadOnlyList<MilestoneViewModel> Milestones { get; }

    /// <summary>実働日の月内通し番号。</summary>
    public int? WorkingDayIndex { get; }

    /// <summary>
    /// 「実働 15日目」。週ビューの日付ヘッダは通し番号を出す場所のひとつ（要件書 4.3）。
    /// 非稼働日とデータ範囲外は null。
    /// </summary>
    public string? WorkingDayLabel => WorkingDayIndex is { } index ? $"実働 {index}日目" : null;

    /// <summary>終日レーンに並べる予定。</summary>
    public IReadOnlyList<EventChipViewModel> AllDayEvents { get; }

    /// <summary>終日レーンに並べる期限付きタスク。</summary>
    public IReadOnlyList<ScheduledTask> Tasks { get; }

    /// <summary>時間軸に置く、時刻付きの予定。</summary>
    public IReadOnlyList<TimeBlockViewModel> Blocks { get; }

    /// <summary>表示時間帯より前にあって、時間軸に置けない予定。</summary>
    public IReadOnlyList<TimeBlockViewModel> EarlierBlocks { get; }

    /// <summary>表示時間帯より後ろにあって、時間軸に置けない予定。</summary>
    public IReadOnlyList<TimeBlockViewModel> LaterBlocks { get; }

    /// <summary>「時間外（前） 2件」。無ければ null。</summary>
    public string? EarlierLabel => EarlierBlocks.Count > 0 ? $"時間外（前） {EarlierBlocks.Count}件" : null;

    /// <summary>「時間外（後） 1件」。無ければ null。</summary>
    public string? LaterLabel => LaterBlocks.Count > 0 ? $"時間外（後） {LaterBlocks.Count}件" : null;

    /// <summary>終日レーンに何か入っているか。</summary>
    public bool HasAllDayItems => AllDayEvents.Count > 0 || Tasks.Count > 0;
}

/// <summary>週ビュー（要件書 5.1）。上に終日レーン、下に時間軸。</summary>
public sealed class WeekViewModel : ObservableObject
{
    private TimelineBuilder _timeline;

    /// <summary>最後に受け取った「いま」。高さが変わったときに引き直すために控える。</summary>
    private TimeOnly? _now;

    /// <summary>設定で決め打ちにされた1時間の高さ。0 なら画面に合わせる。</summary>
    private readonly double _fixedHourHeight;
    private readonly DayOfWeek _weekStart;

    private DateOnly _anchor;
    private DateOnly _today;
    private IReadOnlyList<WeekDayColumnViewModel> _days = [];

    public WeekViewModel(CalendarWorkspace workspace, DateOnly anchor, DateOnly today,
        DayOfWeek weekStart = DayOfWeek.Sunday, ICalendarSources? sources = null,
        TimeOnly? dayStart = null, TimeOnly? dayEnd = null, double fixedHourHeight = 0)
    {
        _fixedHourHeight = fixedHourHeight;
        _timeline = new TimelineBuilder(
            workspace, sources, dayStart, dayEnd,
            fixedHourHeight > 0 ? fixedHourHeight : TimelineBuilder.WeekHourHeight);
        _weekStart = weekStart;
        _anchor = anchor;
        _today = today;

        Refresh();
    }

    /// <summary>週の頭の日。</summary>
    public DateOnly WeekStart => _anchor.AddDays(-(((int)_anchor.DayOfWeek - (int)_weekStart + 7) % 7));

    /// <summary>週の最後の日。</summary>
    public DateOnly WeekEnd => WeekStart.AddDays(6);

    /// <summary>「2026年9月20日 〜 26日」。月をまたぐときは両方に月を付ける。</summary>
    public string Title
    {
        get
        {
            var (from, to) = (WeekStart, WeekEnd);

            return from.Month == to.Month
                ? $"{from.ToString("yyyy年M月d日", CultureInfo.InvariantCulture)} 〜 {to.Day}日"
                : $"{from.ToString("yyyy年M月d日", CultureInfo.InvariantCulture)} 〜 " +
                  $"{to.ToString("M月d日", CultureInfo.InvariantCulture)}";
        }
    }

    /// <summary>今日。</summary>
    public DateOnly Today
    {
        get => _today;
        set
        {
            if (Set(ref _today, value)) Refresh();
        }
    }

    /// <summary>並べる7日分。</summary>
    public IReadOnlyList<WeekDayColumnViewModel> Days
    {
        get => _days;
        private set => Set(ref _days, value);
    }

    /// <summary>時間軸の左に出す「8:00」などの見出し。</summary>
    public IReadOnlyList<string> HourLabels => _timeline.HourLabels;

    /// <summary>1時間分の高さ。罫線の間隔もこれで決まる。</summary>
    public double HourHeight => _timeline.HourHeight;

    /// <summary>時間軸の上端の時。落とした場所から時刻を出すのに要る。</summary>
    public int DayStartHour => _timeline.DayStart.Hour;

    /// <summary>時間軸全体の高さ。</summary>
    public double TimelineHeight => _timeline.TimelineHeight;

    /// <summary>現在時刻の線を出すか。今日がこの週にあり、表示時間帯に入っているときだけ。</summary>
    public bool ShowNowLine { get; private set; }

    /// <summary>現在時刻の線の位置。</summary>
    public double NowOffset { get; private set; }

    /// <summary>表示する週を変える。</summary>
    public void GoTo(DateOnly date)
    {
        if (_anchor == date) return;

        var previousWeekStart = WeekStart;
        _anchor = date;

        // 週の頭の日（WeekStart）が変わらないなら、同じ週の中で別の日を押しただけ。
        // 列の中身は変わらないので組み直さない。選んだ日の印は呼び出し側が
        // SelectedDate を通して別に更新する
        if (WeekStart == previousWeekStart) return;

        Refresh();
    }

    /// <summary>選んでいる日。列の見出しに印を付ける。</summary>
    public DateOnly? SelectedDate
    {
        get => _selectedDate;
        set
        {
            if (_selectedDate == value) return;

            _selectedDate = value;
            MarkSelected();
            Raise();
        }
    }

    private DateOnly? _selectedDate;

    /// <summary>どの列が選ばれているかを反映する。組み直さずに印だけ動かす。</summary>
    private void MarkSelected()
    {
        foreach (var day in _days)
        {
            day.IsSelected = day.Date == _selectedDate;
        }
    }

    public void GoToPreviousWeek() => GoTo(_anchor.AddDays(-7));

    public void GoToNextWeek() => GoTo(_anchor.AddDays(7));

    /// <summary>
    /// 今日を含む週へ移し、選んでいる日の印も今日にする。
    /// <para>
    /// 月ビューの <c>GoToToday</c> と同じ。移すだけにすると、選んでいた日の列に印が
    /// 前のまま残る。
    /// </para>
    /// </summary>
    public void GoToToday()
    {
        GoTo(_today);
        SelectedDate = _today;
    }

    /// <summary>現在時刻の線を動かす。</summary>
    public void UpdateNowLine(TimeOnly now)
    {
        // 1時間の高さが変わると線の位置も変わる。控えておいて引き直せるようにする
        _now = now;

        ApplyNowLine(now);
    }

    /// <summary>
    /// 控えてある「いま」で線を計算し直す。
    /// <para>
    /// 次の1分ごとの更新（<see cref="UpdateNowLine"/>）を待たない。今日を含む週へ移ったとき、
    /// 今日が変わったとき、列を組み直したときに、線が最大1分出ない（または前の週に出たまま
    /// 残る）のを防ぐ。
    /// </para>
    /// </summary>
    private void ApplyNowLine(TimeOnly now)
    {
        var inRange = _timeline.Covers(now);

        ShowNowLine = inRange && _today >= WeekStart && _today <= WeekEnd;
        NowOffset = inRange ? _timeline.OffsetOf(now) : 0;

        Raise(nameof(ShowNowLine), nameof(NowOffset));
    }

    /// <summary>
    /// 時間軸に使える高さ。表示側が測って渡す。
    /// <para>選んだ時間帯をこの高さに割り付ける。入りきらなければスクロールになる。</para>
    /// </summary>
    public double ViewportHeight
    {
        set
        {
            if (double.IsNaN(value) || value <= 0) return;

            // 高さを決め打ちにしているなら、画面に合わせない
            if (_fixedHourHeight > 0) return;

            var height = _timeline.HourHeightFor(value);
            if (Math.Abs(height - _timeline.HourHeight) < 0.5) return;

            _timeline = _timeline.WithHourHeight(height);

            // 組み直しの中で線も引き直す
            Refresh();
        }
    }

    /// <summary>データを読み直して列を組み直す。</summary>
    public void Refresh()
    {
        Days = _timeline.Build(WeekStart, WeekEnd, _today);

        // 組み直すと列は作り直されるので、印を付け直す
        MarkSelected();

        Raise(nameof(Title), nameof(WeekStart), nameof(WeekEnd),
              nameof(HourLabels), nameof(HourHeight), nameof(DayStartHour), nameof(TimelineHeight));

        // 週や今日が変わると線の出る・出ないも変わる。次の更新を待たずに合わせる
        if (_now is { } now) ApplyNowLine(now);
    }
}
