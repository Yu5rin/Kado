using Kado.Data.Repositories;

namespace Kado.Presentation.ViewModels;

/// <summary>
/// 時間軸に並べる列を組み立てる。
/// <para>
/// 週ビューと日ビューは、列の本数以外は同じものを出す（要件書 5.1・5.4）。
/// 置き場所の計算を両方に持たせると、片方だけ直して食い違う。
/// </para>
/// </summary>
public sealed class TimelineBuilder
{
    /// <summary>週ビューの1時間分の高さ。モックの <c>.hcell</c> と同じ。</summary>
    public const double WeekHourHeight = 44;

    /// <summary>
    /// 日ビューの1時間分の高さ。モックの <c>.dayline .hcell</c> と同じ。
    /// <para>列が1本しかないぶん、縦に余裕を取れる。</para>
    /// </summary>
    public const double DayHourHeight = 56;

    /// <summary>ブロックの下を詰める量。詰めないと下の罫線に乗って読みにくい。</summary>
    private const double BlockGap = 3;

    private readonly CalendarWorkspace _workspace;
    private readonly ICalendarSources _sources;

    public TimelineBuilder(CalendarWorkspace workspace, ICalendarSources? sources = null,
        TimeOnly? dayStart = null, TimeOnly? dayEnd = null, double hourHeight = WeekHourHeight)
    {
        HourHeight = hourHeight;
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _sources = sources ?? DefaultCalendarSources.Instance;

        // 表示時間帯は設定で変えられる（要件書 5.5）。既定はモックと同じ 8〜20 時
        DayStart = dayStart ?? new TimeOnly(8, 0);
        DayEnd = dayEnd ?? new TimeOnly(20, 0);
    }

    /// <summary>
    /// 1時間分の高さの下限。
    /// <para>
    /// 時間帯は画面の高さに割り付けるが、24時間ぶんとなると1時間が潰れる。ここまで
    /// 縮めても収まらないぶんはスクロールに回す。予定の題が1行読める高さが目安。
    /// </para>
    /// </summary>
    public const double MinHourHeight = 26;

    /// <summary>1時間分の高さ。</summary>
    public double HourHeight { get; }

    /// <summary>時間軸の上端の時刻。</summary>
    public TimeOnly DayStart { get; }

    /// <summary>時間軸の下端の時刻。</summary>
    public TimeOnly DayEnd { get; }

    /// <summary>
    /// 時間軸に並ぶ時間の数。
    /// <para>
    /// 端数は切り上げる。真夜中までを出すときの下端は 23:59 で持つので（<c>TimeOnly</c> は
    /// 24:00 を表せない）、切り捨てると 23 時台がまるごと落ちる。
    /// </para>
    /// </summary>
    public int HourCount => Math.Max((int)Math.Ceiling((DayEnd - DayStart).TotalHours), 1);

    /// <summary>時間軸全体の高さ。</summary>
    public double TimelineHeight => HourCount * HourHeight;

    /// <summary>左に出す「8:00」などの見出し。</summary>
    public IReadOnlyList<string> HourLabels =>
        Enumerable.Range(DayStart.Hour, HourCount).Select(h => $"{h}:00").ToArray();

    /// <summary>
    /// 1時間の高さだけを変えた複製。
    /// <para>使える高さは表示側にしか分からないので、測ってから作り直す。</para>
    /// </summary>
    public TimelineBuilder WithHourHeight(double hourHeight) =>
        new(_workspace, _sources, DayStart, DayEnd, hourHeight);

    /// <summary>
    /// 使える高さに時間帯を割り付けたときの、1時間の高さ。
    /// <para><see cref="MinHourHeight"/> より縮めない。残りはスクロールで見る。</para>
    /// </summary>
    public double HourHeightFor(double available) =>
        Math.Max(available / HourCount, MinHourHeight);

    /// <summary>表示時間帯に入っている時刻か。現在時刻の線を出すかどうかの判断に使う。</summary>
    public bool Covers(TimeOnly time) => time >= DayStart && time < DayEnd;

    /// <summary>時間軸の上端からの位置。</summary>
    public double OffsetOf(TimeOnly time) =>
        (time.ToTimeSpan() - DayStart.ToTimeSpan()).TotalHours * HourHeight;

    /// <summary>期間ぶんの列を組み立てる。</summary>
    public IReadOnlyList<WeekDayColumnViewModel> Build(DateOnly from, DateOnly to, DateOnly today)
    {
        var eventsByDate = _workspace.Schedule.EventsByDate(from, to);
        var tasksByDate = _workspace.TasksByDate(from, to);

        var columns = new List<WeekDayColumnViewModel>();
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            var all = eventsByDate.TryGetValue(date, out var e) ? e : null;
            var events = EventOrder.Sort(all?.Where(x => _sources.IncludesEvent(x.Source)), _sources);
            var tasks = tasksByDate.TryGetValue(date, out var t)
                ? t.Where(x => _sources.IncludesTask(x.Source)).ToArray() : [];

            var (blocks, earlier, later) = Layout(events);

            columns.Add(new WeekDayColumnViewModel(
                date, today, _workspace.WorkingDays, _workspace.Holidays.NameOf(date),
                // 終日はレーン、時刻付きは時間軸と、置き場所が違う。
                // 日をまたぐ予定の中日（初日でも最終日でもない日）は、一日中なので終日レーンに置く
                events.Where(x => x.Source.IsAllDay || IsMiddleDay(x)).ToArray(),
                tasks,
                blocks,
                _sources,
                MilestoneRow.For(date, all, _sources),
                earlier,
                later));
        }

        return columns;
    }

    /// <summary>
    /// 時刻付きの予定を、時間軸の座標に置き換える。
    /// <para>表示時間帯にまるごと入らないものは、前と後ろに分けて返す（件数を出して開けるようにする）。</para>
    /// </summary>
    private (IReadOnlyList<TimeBlockViewModel> Blocks, IReadOnlyList<TimeBlockViewModel> Earlier,
        IReadOnlyList<TimeBlockViewModel> Later) Layout(IReadOnlyList<ScheduledEvent> events)
    {
        var result = new List<TimeBlockViewModel>();
        var earlier = new List<TimeBlockViewModel>();
        var later = new List<TimeBlockViewModel>();

        foreach (var scheduled in events)
        {
            if (scheduled.Source.StartTime is not { } start) continue;

            // 中日は終日レーンに置く（Build）。時間軸には置かない
            if (IsMiddleDay(scheduled)) continue;

            // 日をまたぐ予定は、日ごとに置き場所が違う。初日は開始〜24:00、最終日は 0:00〜終了。
            // 終了時刻だけを見て置くと、終わりが始まりより前になって、どちらの日にも出ない
            TimeOnly end;
            if (scheduled.IsContinuation)
            {
                start = TimeOnly.MinValue;
                end = scheduled.Source.EndTime ?? start.AddMinutes(30);
            }
            else if (!scheduled.IsLastDay)
            {
                end = EndOfDay;
            }
            else
            {
                // 終了時刻が無い予定は 30 分の枠で置く。潰れて読めないのを避ける
                end = scheduled.Source.EndTime ?? start.AddMinutes(30);
            }

            var placed = Place(start, end);

            // 前の日から 0:00 ちょうどに終わる予定の、長さの無い端は数えない
            if (placed is null && scheduled.IsContinuation && end == TimeOnly.MinValue) continue;

            var block = new TimeBlockViewModel(
                scheduled.Source.Id, scheduled.Source.Title, start, end,
                placed?.Top ?? 0, placed?.Height ?? 0,
                _sources.ColorOf(scheduled.Source.CalendarId),
                scheduled.Source.Location,
                scheduled.Source,
                scheduled.Date);

            if (placed is not null) result.Add(block);
            else if (end <= DayStart) earlier.Add(block);
            else later.Add(block);
        }

        var ordered = result.OrderBy(b => b.Start).ThenByDescending(b => b.End).ToArray();
        AssignLanes(ordered);

        return (ordered, earlier.OrderBy(b => b.Start).ToArray(), later.OrderBy(b => b.Start).ToArray());
    }

    /// <summary>
    /// 画面の上で重なる予定に、横に並べる位置（レーン）を割り振る。
    /// <para>
    /// 重なりで数珠つながりになるひとかたまりごとに、レーンの数をそろえる。時刻ではなく描く高さで
    /// 判定する。短い予定は高さの下限があり、時刻が重なっていなくても画面では重なる。
    /// </para>
    /// </summary>
    private static void AssignLanes(IReadOnlyList<TimeBlockViewModel> blocks)
    {
        var cluster = new List<TimeBlockViewModel>();
        var laneBottoms = new List<double>();
        var clusterBottom = 0d;

        void Close()
        {
            foreach (var block in cluster) block.LaneCount = laneBottoms.Count;
            cluster.Clear();
            laneBottoms.Clear();
        }

        foreach (var block in blocks.OrderBy(b => b.Top).ThenByDescending(b => b.Height))
        {
            if (cluster.Count > 0 && block.Top >= clusterBottom) Close();

            var lane = laneBottoms.FindIndex(bottom => bottom <= block.Top);
            if (lane < 0)
            {
                lane = laneBottoms.Count;
                laneBottoms.Add(0);
            }

            block.Lane = lane;
            laneBottoms[lane] = block.Top + block.Height;
            clusterBottom = cluster.Count == 0
                ? block.Top + block.Height
                : Math.Max(clusterBottom, block.Top + block.Height);
            cluster.Add(block);
        }

        Close();
    }

    /// <summary>その日の終わり。<c>TimeOnly</c> は 24:00 を表せないので、最後の1分で持つ。</summary>
    private static readonly TimeOnly EndOfDay = new(23, 59);

    /// <summary>時刻つきで日をまたぐ予定の、初日でも最終日でもない日か。</summary>
    private static bool IsMiddleDay(ScheduledEvent scheduled) =>
        scheduled.Source.StartTime is not null && scheduled.IsContinuation && !scheduled.IsLastDay;

    /// <summary>
    /// 置き場所を決める。表示時間帯からはみ出す分は端で切る。
    /// <para>まるごと外れているものは置かない。</para>
    /// </summary>
    private (double Top, double Height)? Place(TimeOnly start, TimeOnly end)
    {
        if (end <= DayStart || start >= DayEnd) return null;

        var top = OffsetOf(start < DayStart ? DayStart : start);
        var bottom = OffsetOf(end > DayEnd ? DayEnd : end);

        return (top, Math.Max(bottom - top - BlockGap, HourHeight / 4));
    }
}
