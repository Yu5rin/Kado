using Kado.Data.Models;
using Kado.Google.Mapping;
using Kado.Presentation.Infrastructure;
using Kado.Presentation.Links;
using Kado.Presentation.Sync;
using Kado.Presentation.ViewModels;

namespace Kado.Presentation.Editing;

/// <summary>終了時刻の候補1つ。長さを添えて、何時間の予定になるかを選ぶ前に見せる。</summary>
/// <param name="Time">「10:30」。</param>
/// <param name="Label">「10:30（1時間30分）」。</param>
public sealed record EndTimeOption(string Time, string Label)
{
    /// <summary>表示名をそのまま返す。理由は <see cref="RecurrenceOption.ToString"/> と同じ。</summary>
    public override string ToString() => Label;
}

/// <summary>
/// 予定の編集内容。
/// <para>
/// 項目は Google Calendar のイベントに合わせてある（タイトル＝summary、説明＝description、
/// 場所＝location、URL＝source.url、繰り返し＝recurrence、カレンダー＝calendarId）。
/// Phase 4 で同期を始めたときに、こちらにしか無い項目・あちらにしか無い項目が
/// 出ないようにするため。
/// </para>
/// <para>
/// <b>色は置かない。</b>所属カレンダーで決まるので1件ずつは選ばせない。
/// </para>
/// <para>
/// 時刻は文字列で受ける。「9」「930」「9:30」のどれでも読むので（<see cref="TimeInput"/>）、
/// 打っても選んでも入る。
/// </para>
/// </summary>
public sealed class EventEditorViewModel : ObservableObject
{
    /// <summary>終了時刻の候補をどこまで出すか。半日ぶんあれば足りる。</summary>
    private const int EndChoiceCount = 48;

    /// <summary>
    /// タイトル（Google Calendar の <c>summary</c>）の上限。
    /// <para>
    /// Google Calendar API のリファレンスには、この項目の文字数上限が明記されていない
    /// （2026年9月時点で確認）。<b>確認できなかったので、保守的な値として置いた。</b>
    /// Google Tasks の <c>title</c> の公式な上限（1024文字）に倣っている。
    /// </para>
    /// </summary>
    private const int TitleMaxLength = 1024;

    /// <summary>
    /// 説明（Google Calendar の <c>description</c>）の上限。
    /// <para>
    /// 同上の理由で、Google Tasks の <c>notes</c> の公式な上限（8192文字）に倣った
    /// 保守的な値。実際の Calendar 側の上限を確認できていない。
    /// </para>
    /// </summary>
    private const int NoteMaxLength = 8192;

    /// <summary>添付の上限。Google Calendar の仕様どおり。</summary>
    private const int MaxAttachments = 25;

    private readonly CalendarEvent? _original;

    /// <summary>向こうで表せない繰り返し（RDATE など）を持つ予定を開いているか。</summary>
    private readonly bool _holdsUnrepresentableRecurrence;

    private readonly IAttachmentUploader _uploader;
    private readonly IFileDialogs _dialogs;
    private readonly LinkLauncher _links;

    private List<EventAttachment> _attachments = [];
    private bool _attachmentsDirty;
    private bool _isUploadingAttachment;
    private string? _attachmentError;

    private string _title = string.Empty;
    private DateOnly _date;
    private bool _isAllDay;
    private bool? _notify;
    private string _startTimeText = "09:00";
    private string _endTimeText = "10:00";
    private DateOnly _endDate;
    private string? _location;
    private string? _note;
    private string? _calendarId;
    private string? _url;
    private RecurrenceKind _recurrence;

    /// <summary>
    /// 新しく作る。
    /// <para>
    /// 開始は<b>いまの時刻の次の30分区切り</b>、終了はその1時間後。固定の 9:00 だと、
    /// いつ足してもまず時刻を直すことになる。
    /// </para>
    /// </summary>
    /// <param name="now">いまの時刻。渡さなければ 9:00〜10:00 のまま。</param>
    /// <param name="date">開く日。</param>
    /// <param name="calendars">選べるカレンダー。</param>
    /// <param name="now">いまの時刻。開始時刻の初期値に使う。</param>
    /// <param name="defaultCalendarId">入れ先の既定。左の一覧で選ばれているもの。</param>
    /// <param name="uploader">添付をドライブへ上げる口。</param>
    /// <param name="dialogs">ファイルを選ばせる口。</param>
    /// <param name="links">添付を開く口。渡さなければ何も起動しない。</param>
    public EventEditorViewModel(DateOnly date, IReadOnlyList<SourceChoice> calendars, TimeOnly? now = null,
        string? defaultCalendarId = null, IAttachmentUploader? uploader = null, IFileDialogs? dialogs = null,
        LinkLauncher? links = null)
    {
        Calendars = calendars;
        _uploader = uploader ?? NullAttachmentUploader.Instance;
        _dialogs = dialogs ?? NullFileDialogs.Instance;
        _links = links ?? LinkLauncher.None;
        _date = date;
        _endDate = date;
        _calendarId = calendars.Any(c => string.Equals(c.Id, defaultCalendarId, StringComparison.Ordinal))
            ? defaultCalendarId
            : calendars.Count > 0 ? calendars[0].Id : null;

        if (now is { } value)
        {
            var start = TimeInput.NextHalfHour(value);

            _startTimeText = TimeInput.Format(start);
            _endTimeText = TimeInput.Format(TimeInput.OneHourAfter(start));
        }

        _baseline = Snapshot();
    }

    /// <summary>すでにある予定を直す。</summary>
    /// <param name="value">直す予定。</param>
    /// <param name="calendars">選べるカレンダー。</param>
    /// <param name="uploader">添付をドライブへ上げる口。</param>
    /// <param name="dialogs">ファイルを選ばせる口。</param>
    /// <param name="links">添付を開く口。渡さなければ何も起動しない。</param>
    /// <param name="readOnlyReason">
    /// 渡すと<b>読み取り専用</b>の画面になる（右クリックの「詳細を見る」）。値は、変えられない理由で、画面の上に出す。
    /// 読み取り専用のカレンダー・Google 側で変えられない予定のように、保存しても向こうへ伝わらないものを、
    /// こちらだけ食い違わせないために使う。保存も削除もできない。
    /// </param>
    public EventEditorViewModel(CalendarEvent value, IReadOnlyList<SourceChoice> calendars,
        IAttachmentUploader? uploader = null, IFileDialogs? dialogs = null, LinkLauncher? links = null,
        string? readOnlyReason = null)
    {
        ArgumentNullException.ThrowIfNull(value);

        _readOnlyReason = readOnlyReason;
        _original = value;
        Calendars = calendars;
        _uploader = uploader ?? NullAttachmentUploader.Instance;
        _dialogs = dialogs ?? NullFileDialogs.Instance;
        _links = links ?? LinkLauncher.None;

        _title = value.Title;
        _date = value.Date;
        _isAllDay = value.IsAllDay;
        _location = value.Location;
        _note = value.Note;
        _calendarId = value.CalendarId;
        _url = value.Url;
        _holdsUnrepresentableRecurrence = EventMapper.HoldsUnrepresentableRecurrence(value);

        // 表せない繰り返しは「このまま」の1項目。欄を「繰り返さない」にすると、
        // 開いただけで繰り返しが外れて見える
        _recurrence = _holdsUnrepresentableRecurrence
            ? RecurrenceKind.Custom
            : RecurrenceChoice.KindOf(value.Recurrence, value.Date);

        if (value.StartTime is { } start) _startTimeText = TimeInput.Format(start);
        if (value.EndTime is { } end) _endTimeText = TimeInput.Format(end);

        _endDate = value.EndDate ?? value.Date;
        _notify = value.Notify;

        // Google Tasks には添付の API が無いので予定だけが対象。ローカルだけのカレンダー
        // の予定は attachments を書き戻せないので使わせない（CanUseAttachments を見よ）
        _attachments = [.. EventMapper.EffectiveAttachments(value)];

        _baseline = Snapshot();
    }

    /// <summary>開いた直後の値。<see cref="IsDirty"/> はこれと見比べる。</summary>
    private readonly string _baseline;

    /// <summary>
    /// 開いたときから、何か変えたか。
    /// <para>
    /// 画面を Esc・キャンセル・×で閉じるとき、変えているときだけ「変更を破棄しますか？」と尋ねる。
    /// 変えていなければ尋ねない。読み取り専用の画面は、変えられないので常に false。
    /// </para>
    /// </summary>
    public bool IsDirty =>
        !IsReadOnly && (_isUploadingAttachment || !string.Equals(Snapshot(), _baseline, StringComparison.Ordinal));

    /// <summary>入力欄の値をひとまとめの文字にする。開いた直後と見比べるため。</summary>
    private string Snapshot() => string.Join(
        '\u001f',
        _title, _date, _endDate, _isAllDay, _notify, _startTimeText, _endTimeText,
        _location, _note, _calendarId, _url, _recurrence,
        string.Join('\u001e', _attachments.Select(a => a.ToString())));

    /// <summary>新規か。見出しとボタンの文言を変える。</summary>
    public bool IsNew => _original is null;

    // ------------------------------------------------------------------
    // Google 上で見つからない予定
    // ------------------------------------------------------------------

    /// <summary>
    /// 同期で「Google 上で見つからない」印が付いた予定か。
    /// <para>
    /// 送ろうとして 404 が返った。以後は送らないので、ここで直しても Google には伝わらない。
    /// 取り込みで見つかれば印は外れる。使う人が「Google に新しく作り直す」を選べば、
    /// 結び付きを外して新規として送る（<see cref="RequestRecreate"/>）。
    /// </para>
    /// </summary>
    public bool IsMissingOnGoogle => _original?.GoogleMissing == true;

    /// <summary>印が付いているときに、編集画面に出す説明。無ければ null。</summary>
    public string? MissingOnGoogleMessage => IsMissingOnGoogle
        ? "Google 上でこの予定が見つかりません（別のカレンダーへ移された、削除された、など）。" +
          "このままでは変更が Google に送られません。"
        : null;

    /// <summary>
    /// 「Google に新しく作り直す」を求めて保存したか。
    /// <para>呼び出し側（<c>MainViewModel</c>）が保存のあとにこれを見て、結び付きを外す。</para>
    /// </summary>
    public bool RecreateRequested { get; private set; }

    /// <summary>
    /// 「Google に新しく作り直す」を選ぶ。印が付いた予定のときだけ効く。
    /// <para>印が無いのに効かせると、向こうに本物があるのに新規として送って二重にしてしまう。</para>
    /// </summary>
    public void RequestRecreate()
    {
        if (IsMissingOnGoogle) RecreateRequested = true;
    }

    // ------------------------------------------------------------------
    // Google に送れていない予定
    // ------------------------------------------------------------------

    /// <summary>
    /// 送ろうとしたら Google に断られ、中身がそのときから変わっていない予定か。
    /// <para>
    /// 同期はこの間、送り直さず、警告も繰り返さない（知らせたのは印を付けた1回だけ）。中身を直して
    /// 保存すれば、次の同期でもう一度送る。直さずにもう一度送りたいときは「もう一度送る」。
    /// </para>
    /// </summary>
    public bool IsPushRejected => _original is not null && EventMapper.IsHeldBack(_original);

    /// <summary>送れていないときに、編集画面に出す説明。無ければ null。</summary>
    public string? PushRejectionMessage => IsPushRejected
        ? $"この予定は Google に送れていません：{_original!.PushRejection}。手元にだけ残しています。" +
          "直して保存すると、次の同期で送り直します。"
        : null;

    /// <summary>「もう一度送る」を求めて保存したか。呼び出し側が保存のあとにこれを見て、印を外す。</summary>
    public bool RetryPushRequested { get; private set; }

    /// <summary>「もう一度送る」を選ぶ。印が付いた予定のときだけ効く。</summary>
    public void RequestRetryPush()
    {
        if (IsPushRejected) RetryPushRequested = true;
    }

    // ------------------------------------------------------------------
    // Kado では表せない繰り返しの予定
    // ------------------------------------------------------------------

    /// <summary>
    /// 繰り返しと日時を変えられるか。
    /// <para>
    /// 向こうで RDATE などの表せない繰り返しを持つ予定は、こちらでは <c>Recurrence</c> が空で、
    /// 見た目は単発の予定になる。開始日を動かすと系列の開始がずれる。題・場所・メモ・通知・
    /// カレンダーなどは直せる。
    /// </para>
    /// </summary>
    public bool CanChangeSchedule => !_holdsUnrepresentableRecurrence;

    /// <summary>繰り返しと日時を変えられない理由。変えられるなら null。</summary>
    public string? ScheduleLockReason => CanChangeSchedule
        ? null
        : "Kado では表せない繰り返しの予定のため、日時と繰り返しは Google で編集してください";

    /// <summary>画面の見出し。</summary>
    public string HeaderText => IsReadOnly ? "予定の詳細" : IsNew ? "予定の追加" : "予定の編集";

    // ------------------------------------------------------------------
    // 読み取り専用（変えられない予定を、中身だけ見せる）
    // ------------------------------------------------------------------

    private readonly string? _readOnlyReason;

    /// <summary>読み取り専用の画面か。保存も削除もできず、欄は触れない。</summary>
    public bool IsReadOnly => _readOnlyReason is not null;

    /// <summary>欄を触れるか。読み取り専用でなければ true。</summary>
    public bool IsEditable => !IsReadOnly;

    /// <summary>読み取り専用の理由。画面の上に出す。読み取り専用でなければ null。</summary>
    public string? ReadOnlyReason => _readOnlyReason;

    /// <summary>閉じるボタンの名前。読み取り専用では、取り消すものが無いので「閉じる」。</summary>
    public string CancelLabel => IsReadOnly ? "閉じる" : "キャンセル";

    /// <summary>削除のボタンを出すか。既存の予定を直しているときだけ。新規作成と読み取り専用では出さない。</summary>
    public bool CanDelete => !IsNew && !IsReadOnly;

    /// <summary>
    /// 削除を求めて閉じたか。
    /// <para>
    /// 呼び出し側（<see cref="IEditorPresenter"/> の実装）が画面を閉じたあとにこれを見て、
    /// 実際の削除（確認ダイアログを含む）を行う。編集画面そのものは削除を実行しない。
    /// </para>
    /// </summary>
    public bool Deleted { get; private set; }

    /// <summary>
    /// 削除して閉じることを求める。既存の予定を編集しているときだけ効く。
    /// <para>新規作成の途中では消すものが無いので、呼んでも何もしない。</para>
    /// </summary>
    public void RequestDelete()
    {
        if (IsNew || IsReadOnly) return;

        Deleted = true;
    }

    /// <summary>選べるカレンダー。ひとつも無ければ欄を出さない。</summary>
    public IReadOnlyList<SourceChoice> Calendars { get; }

    public string Title
    {
        get => _title;
        set => SetAndRevalidate(ref _title, value ?? string.Empty);
    }

    public DateOnly Date
    {
        get => _date;
        set
        {
            if (!CanChangeSchedule) return;

            var span = _endDate.DayNumber - _date.DayNumber;

            if (!SetAndRevalidate(ref _date, value)) return;

            // 終了日が開始日より前に取り残されるのを防ぐ
            if (_endDate < _date) EndDate = _date;

            // またがる日数を保ったまま、終了日も動かす。
            // 置いていくと「終わりが始まりより前」になる
            if (span > 0) EndDate = _date.AddDays(span);
            else if (_endDate < _date) EndDate = _date;

            // 「毎週 木曜日」は開始日で決まる。日付を動かしたら表示も付いてくる
            Raise(nameof(RecurrenceOptions), nameof(IsMultiDay));
        }
    }

    /// <summary>
    /// この予定を知らせるか。
    /// <para>
    /// 「カレンダーに従う」「知らせる」「知らせない」の3つ。既定は従う。
    /// ふつうはカレンダー側（左パネルのベル）で決め、例外だけここで指す。
    /// </para>
    /// <para>
    /// <b>「カレンダーに従う」はどちらになるかを添えて出す。</b>左パネルのベルを
    /// 開かないと結果が分からず、選んでいるカレンダーによって変わる（実機の報告）。
    /// <see cref="CalendarId"/> を選び直すたびに知らせて追従させる。
    /// </para>
    /// </summary>
    public IReadOnlyList<NotifyChoice> NotifyOptions =>
    [
        new(null, $"カレンダーに従う（{FollowsCalendarLabel}）"),
        new(true, "知らせる"),
        new(false, "知らせない"),
    ];

    /// <summary>
    /// 「カレンダーに従う」を選んだとき、実際に知らせるかどうか。
    /// <para>
    /// いま選んでいるカレンダー（<see cref="CalendarId"/>）の既定に従う。
    /// 一覧に見つからなければ（読み込み中など）、カレンダー側の既定と同じ
    /// 「知らせる」に合わせておく。
    /// </para>
    /// </summary>
    private string FollowsCalendarLabel =>
        Calendars.FirstOrDefault(c => string.Equals(c.Id, _calendarId, StringComparison.Ordinal)) is { } chosen
            ? (chosen.Notifies ? "知らせる" : "知らせない")
            : "知らせる";

    /// <summary>選ばれている通知の指定。</summary>
    public bool? Notify
    {
        get => _notify;
        set => Set(ref _notify, value);
    }

    /// <summary>終日か。時刻欄を使うかどうかが変わる。</summary>
    public bool IsAllDay
    {
        get => _isAllDay;
        set
        {
            if (!CanChangeSchedule) return;

            SetAndRevalidate(ref _isAllDay, value);
        }
    }

    /// <summary>
    /// 開始時刻。「9」「930」「9:30」のどれでも読む。
    /// <para>動かすと終了時刻も同じ長さを保ったまま付いてくる。</para>
    /// </summary>
    public string StartTimeText
    {
        get => _startTimeText;
        set
        {
            if (!CanChangeSchedule) return;

            var before = TimeInput.Parse(_startTimeText);
            if (!SetAndRevalidate(ref _startTimeText, Tidy(value))) return;

            ShiftEnd(before);
            Raise(nameof(EndTimeOptions), nameof(DurationText));
        }
    }

    /// <summary>終了時刻。候補から選んだ「10:30（1時間30分）」もそのまま読む。</summary>
    public string EndTimeText
    {
        get => _endTimeText;
        set
        {
            if (!CanChangeSchedule) return;

            if (SetAndRevalidate(ref _endTimeText, Tidy(value))) Raise(nameof(DurationText));
        }
    }

    /// <summary>時刻の候補。15分刻み。</summary>
    public IReadOnlyList<string> StartTimeOptions { get; } = TimeInput.EveryQuarterHour();

    /// <summary>
    /// 終了時刻の候補。開始時刻の後ろだけを、長さを添えて並べる。
    /// <para>「何時まで」より「何時間の予定か」で決めることが多い。</para>
    /// </summary>
    public IReadOnlyList<EndTimeOption> EndTimeOptions
    {
        get
        {
            if (TimeInput.Parse(_startTimeText) is not { } start) return [];

            var options = new List<EndTimeOption>(EndChoiceCount);
            for (var i = 1; i <= EndChoiceCount; i++)
            {
                var candidate = start.AddMinutes(15 * i);

                // 日をまたぐぶんは終了日のほうで表す。候補には出さない
                if (candidate <= start) break;

                var text = TimeInput.Format(candidate);
                options.Add(new EndTimeOption(
                    text, $"{text}（{TimeInput.FormatDuration(start, candidate)}）"));
            }

            return options;
        }
    }

    /// <summary>「1時間30分」。いまの入力での長さ。読めなければ null。</summary>
    public string? DurationText =>
        TimeInput.Parse(_startTimeText) is { } start && TimeInput.Parse(_endTimeText) is { } end
            ? TimeInput.FormatDuration(start, end)
            : null;

    /// <summary>複数日にまたがるか。</summary>
    /// <summary>
    /// 2日以上にまたがるか。
    /// <para>
    /// <b>終了日そのものが決める。</b>始まりと同じ日なら1日、後ろなら複数日。
    /// チェックを入れさせてから終了日を出す作りだと、ひと手間多い。
    /// </para>
    /// </summary>
    public bool IsMultiDay => _endDate > _date;

    /// <summary>
    /// 終了日。
    /// <para>
    /// 始まりより前には置けない。前の日を選んだら、始まりと同じ日に直す。
    /// 「終わりが始まりより前」という保存できない状態を作らせない。
    /// </para>
    /// </summary>
    public DateOnly EndDate
    {
        get => _endDate;
        set
        {
            if (!CanChangeSchedule) return;

            var end = value < _date ? _date : value;
            if (!SetAndRevalidate(ref _endDate, end)) return;

            Raise(nameof(IsMultiDay), nameof(DurationText));
        }
    }

    /// <summary>繰り返し。Google Calendar の <c>recurrence</c> にあたる。</summary>
    public RecurrenceKind Recurrence
    {
        get => _recurrence;
        set
        {
            if (!CanChangeSchedule) return;

            Set(ref _recurrence, value);
        }
    }

    /// <summary>
    /// 繰り返しの選択肢。開始日に合わせて文言が変わる。
    /// <para>
    /// こちらの5択に当てはまらない指定は「このまま」の1項目になる。その文言には、
    /// 元の指定を読んだ中身（「2週ごと 月・水・金」など）を書く。以前は
    /// 「この予定の設定のまま」としか出ず、繰り返しなのかどうかも読めなかった。
    /// </para>
    /// </summary>
    public IReadOnlyList<RecurrenceOption> RecurrenceOptions =>
        RecurrenceChoice.OptionsFor(
            _date, includeCustom: _recurrence == RecurrenceKind.Custom, spec: _original?.Recurrence,
            unrepresentable: _holdsUnrepresentableRecurrence);

    /// <summary>場所。Google Calendar の <c>location</c>。</summary>
    public string? Location
    {
        get => _location;
        set => Set(ref _location, value);
    }

    /// <summary>説明。Google Calendar の <c>description</c>。</summary>
    public string? Note
    {
        get => _note;
        // 長さの上限に引っかかるかで保存できるかが変わるので、出し直す
        set => SetAndRevalidate(ref _note, value);
    }

    public string? CalendarId
    {
        get => _calendarId;
        set
        {
            if (!CanChangeCalendar) return;
            if (!Set(ref _calendarId, value)) return;

            // 「カレンダーに従う」の結果はカレンダーごとに変わる。選び直したら文言も追従させる
            // 添付が使えるかも、入れ先が Google 連携かどうかで変わる
            Raise(nameof(NotifyOptions), nameof(CanUseAttachments), nameof(AttachmentsDisabledReason));
        }
    }

    /// <summary>
    /// カレンダー欄を変えられるか。
    /// <para>
    /// 繰り返しのうち1回だけを差し替えた回（例外回）は、Google でも単体で
    /// カレンダーを移せない。編集画面でも変えさせず、理由を
    /// <see cref="CalendarLockReason"/> に出す。
    /// </para>
    /// </summary>
    public bool CanChangeCalendar => CalendarLockReason is null;

    /// <summary>
    /// カレンダー欄を変えられない理由。変えられるなら null。
    /// <para>
    /// 繰り返しの1回だけの回、他人が主催する予定、種類が default 以外（集中時間・不在・勤務場所・
    /// メールから作られた予定）は、Google の move が受け付けない。変えさせても同期のたびに
    /// 断られるだけなので、ここで止めて理由を出す（<see cref="EventMapper.MoveBlockReason"/>）。
    /// </para>
    /// </summary>
    public string? CalendarLockReason => _original is null ? null : EventMapper.MoveBlockReason(_original);

    // ------------------------------------------------------------------
    // 添付。Google 連携のカレンダーの予定だけが対象（Google Tasks には無い機能）
    // ------------------------------------------------------------------

    /// <summary>いま付いている添付。</summary>
    public IReadOnlyList<EventAttachment> Attachments => _attachments;

    /// <summary>
    /// 添付を使えるか。
    /// <para>
    /// ローカルだけのカレンダーの予定は Google に書き戻せないので使わせない。
    /// 入れ先を選んでいなければ（一覧が空など）使わせない。
    /// </para>
    /// </summary>
    public bool CanUseAttachments =>
        _calendarId is { Length: > 0 } id && !Kado.Presentation.CalendarWorkspace.IsLocalId(id);

    /// <summary>添付欄を使えない理由。使えるなら null。</summary>
    public string? AttachmentsDisabledReason => CanUseAttachments
        ? null
        : "このアプリだけのカレンダーの予定には添付を付けられません";

    /// <summary>アップロード中か。ボタンの二重押しを防ぐ表示に使う。</summary>
    public bool IsUploadingAttachment
    {
        get => _isUploadingAttachment;
        private set
        {
            if (Set(ref _isUploadingAttachment, value)) Raise(nameof(CanSave), nameof(ValidationMessage), nameof(IsDirty));
        }
    }

    /// <summary>添付にまつわる最後のエラー。無ければ null。</summary>
    public string? AttachmentError
    {
        get => _attachmentError;
        private set => Set(ref _attachmentError, value);
    }

    /// <summary>もう1件足せるか。上限（25件）に達していたら false。</summary>
    public bool CanAddAttachment => CanUseAttachments && !_isUploadingAttachment && _attachments.Count < MaxAttachments;

    /// <summary>
    /// ファイルを選ばせて、ドライブへ上げてから添付に足す。
    /// <para>
    /// 上げるところまでこの中で行う（オフラインなら <see cref="AttachmentError"/> に出す）。
    /// 「足した・外した」という操作をしたときだけ保存時に <c>attachments</c> を送るため、
    /// ここで <see cref="_attachmentsDirty"/> を立てる。
    /// </para>
    /// </summary>
    public async Task AddAttachmentAsync(CancellationToken cancellationToken = default)
    {
        if (!CanAddAttachment) return;

        var path = _dialogs.PickOpenFile("添付するファイル", "すべてのファイル (*.*)|*.*");
        if (path is not { Length: > 0 }) return;

        IsUploadingAttachment = true;
        AttachmentError = null;

        try
        {
            var result = await _uploader.UploadAsync(path, cancellationToken).ConfigureAwait(true);

            if (!result.Succeeded)
            {
                AttachmentError = result.ErrorMessage ?? "添付を上げられませんでした。";
                return;
            }

            _attachments = [.. _attachments, result.Attachment!];
            _attachmentsDirty = true;
            Raise(nameof(Attachments), nameof(CanAddAttachment));
        }
        catch (OperationCanceledException)
        {
            // 取り消し。失敗ではないので、何も足さず、エラーも出さない
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 口の約束は「例外を投げない」だが、画面の async void から呼ばれるので、
            // 破られたときにアプリごと終わらないよう最後の砦を置く
            AttachmentError = AttachmentFailure.Describe(ex);
        }
        finally
        {
            IsUploadingAttachment = false;
            Raise(nameof(CanAddAttachment));
        }
    }

    /// <summary>
    /// 添付の追加で漏れた例外を、画面の文言にして出す。
    /// <para>画面の <c>async void</c> が最後の砦として呼ぶ。上げている最中の表示も戻す。</para>
    /// </summary>
    public void ReportAttachmentFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        AttachmentError = AttachmentFailure.Describe(exception);
        IsUploadingAttachment = false;
        Raise(nameof(CanAddAttachment));
    }

    /// <summary>
    /// 添付を予定から外す。
    /// <para>ドライブのファイルそのものは消さない。予定との結びつきを外すだけ。</para>
    /// </summary>
    public void RemoveAttachment(EventAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);

        if (!CanUseAttachments) return;
        if (!_attachments.Any(a => SameAttachment(a, attachment))) return;

        _attachments = _attachments
            .Where(a => !SameAttachment(a, attachment))
            .ToList();
        _attachmentsDirty = true;

        Raise(nameof(Attachments), nameof(CanAddAttachment));
    }

    /// <summary>
    /// 同じ添付か。<b>fileUrl で見分ける</b>（無ければ fileId と題の組）。
    /// <para>
    /// fileId だけで見ると、ドライブ以外の添付など fileId を持たないもの（空文字どうし）が
    /// すべて「同じ」になり、1件外しただけでほかの添付まで一緒に外れる。
    /// </para>
    /// </summary>
    private static bool SameAttachment(EventAttachment left, EventAttachment right)
    {
        if (left.FileUrl is { Length: > 0 } && right.FileUrl is { Length: > 0 })
        {
            return string.Equals(left.FileUrl, right.FileUrl, StringComparison.Ordinal);
        }

        return string.Equals(left.FileId, right.FileId, StringComparison.Ordinal) &&
               string.Equals(left.Title, right.Title, StringComparison.Ordinal);
    }

    /// <summary>
    /// 開いてよい URL か。
    /// <para>https 以外は開かない（安全のため）。決まりは <see cref="LinkRules"/> に集めてあり、
    /// 右クリックメニューの「添付を開く」も同じ決まりを通る。</para>
    /// </summary>
    public static bool IsSafeToOpen(EventAttachment attachment) => LinkRules.IsHttps(attachment.FileUrl);

    /// <summary>
    /// 添付を既定のブラウザで開く。
    /// <para>
    /// https 以外は開かない。<see cref="SettingsViewModel"/> の「Kado のページを開く」と
    /// 同じ流儀（ShellExecute に無検証で文字列を渡さない）。確認と起動は右クリックメニューと
    /// 共通の <see cref="LinkLauncher"/> が行い、開けなかった理由はここに出す。
    /// </para>
    /// </summary>
    public void OpenAttachment(EventAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);

        var result = _links.OpenAttachment(attachment);

        if (!result.Opened) AttachmentError = result.Message;
    }

    private string? _urlError;

    /// <summary>URL を開けなかった理由。開けたら null。</summary>
    public string? UrlError
    {
        get => _urlError;
        private set => Set(ref _urlError, value);
    }

    /// <summary>URL 欄の中身を既定のブラウザで開く。http と https だけ（<see cref="LinkLauncher"/>）。</summary>
    public void OpenUrl()
    {
        var result = _links.OpenWeb(Url);
        UrlError = result.Opened ? null : result.Message;
    }

    /// <summary>
    /// 関連する URL。Google Calendar の <c>source.url</c>。
    /// <para>資料や図面の置き場所。説明欄に書くと本文と混ざって拾いにくい。</para>
    /// </summary>
    public string? Url
    {
        get => _url;
        set => Set(ref _url, value);
    }

    /// <summary>保存できるか。読み取り専用の画面では保存できない。</summary>
    public bool CanSave => !IsReadOnly && ValidationMessage is null;

    /// <summary>
    /// 保存できない理由。問題が無ければ null。
    /// <para>ボタンを押せなくするだけだと、なぜ押せないのか分からない。</para>
    /// </summary>
    public string? ValidationMessage
    {
        get
        {
            // 上げ終わる前に保存すると、その添付は予定に載らずに落ちる
            if (_isUploadingAttachment) return "添付をアップロードしています。";

            if (string.IsNullOrWhiteSpace(_title)) return "タイトルを入れてください。";

            // 長すぎるタイトルは Google 側で断られる。入口で止めておく
            if (_title.Length > TitleMaxLength) return $"タイトルは{TitleMaxLength}文字以内にしてください。";

            if (_note is { Length: > 0 } && _note.Length > NoteMaxLength)
                return $"詳細は{NoteMaxLength}文字以内にしてください。";

            if (!_isAllDay)
            {
                if (TimeInput.Parse(_startTimeText) is not { } start) return "開始時刻を「9:30」の形で入れてください。";
                if (TimeInput.Parse(_endTimeText) is not { } end) return "終了時刻を「9:30」の形で入れてください。";

                // 日をまたぐ予定は終了日のほうで表す。時刻の逆転は打ち間違いとみなす
                if (!IsMultiDay && end <= start) return "終了時刻は開始時刻より後にしてください。";
            }

            // 終了日は入れるときに始まりへ寄せてあるので、ここに来ることはない。
            // 別の道から入った値の取りこぼしを拾うための番人として残す
            if (_endDate < _date) return "終了日は開始日以降にしてください。";

            return null;
        }
    }

    /// <summary>
    /// 開始・終了時刻を分単位で動かす。
    /// <para>上下キーやホイールで刻む。1文字ずつ打ち直すより速い。</para>
    /// </summary>
    public void NudgeStart(int minutes) =>
        StartTimeText = TimeInput.Format((TimeInput.Parse(_startTimeText) ?? new TimeOnly(9, 0)).AddMinutes(minutes));

    public void NudgeEnd(int minutes) =>
        EndTimeText = TimeInput.Format((TimeInput.Parse(_endTimeText) ?? new TimeOnly(10, 0)).AddMinutes(minutes));

    /// <summary>入力から予定を組み立てる。<see cref="CanSave"/> が true のときだけ呼ぶ。</summary>
    public CalendarEvent ToModel()
    {
        if (IsReadOnly) throw new InvalidOperationException(_readOnlyReason);
        if (ValidationMessage is { } message) throw new InvalidOperationException(message);

        return new CalendarEvent
        {
            // 既存を直すときは識別子を引き継ぐ。変えると別の予定になってしまう
            Id = _original?.Id ?? NewId(),
            Title = _title.Trim(),
            Date = _date,
            EndDate = _endDate > _date ? _endDate : null,
            StartTime = _isAllDay ? null : TimeInput.Parse(_startTimeText),
            EndTime = _isAllDay ? null : TimeInput.Parse(_endTimeText),
            Location = Blank(_location),
            Note = Blank(_note),
            Url = Blank(_url),

            // 受け取った source.title は編集画面で触らない。引き継がないと、保存のたびに
            // 予定の題が source.title として送られる（EventMapper.ToGoogle を見よ）
            SourceTitle = _original?.SourceTitle,
            CalendarId = _calendarId,
            Notify = _notify,

            // 色は所属カレンダーで決まる。1件ずつは選ばせない。
            // 取り込んだ予定が持っている色は、上書きせずそのまま残す
            Color = _original?.Color,

            // 選択肢で表せない指定は、元の文字列をそのまま持ち続ける。
            // 選択肢にある指定は日付から作り直すが、例外回のために手元で足した除外日
            // （EXDATE=）は引き継ぐ。落とすと、動かした回が元の日にも出る
            Recurrence = _recurrence == RecurrenceKind.Custom
                ? _original?.Recurrence
                : RecurrenceConverter.CopyExceptionDates(
                    RecurrenceChoice.ToSpec(_recurrence, _date), _original?.Recurrence),

            // Google 側の情報は編集画面で触らない。消さずに引き継ぐ。
            //
            // GoogleRaw を引き継ぎ忘れると、保存するたびに「Google から一度も
            // 受け取っていない」状態に戻ってしまう。EventMapper.NeedsPush は
            // 毎回送り直すようになるだけで済むが、EventMapper.HoldsUnrepresentableRecurrence
            // は GoogleRaw が無いと「表せない繰り返しではない」と誤判定し、
            // カスタムの繰り返し（RDATE など）を持つ予定のタイトルを直しただけで
            // 繰り返しの指定ごと消して送ってしまう。GoogleCalendarId を引き継がないと、
            // カレンダーを移したあと別の項目も直したときに move ではなく素の patch に
            // なり、相手の元のカレンダーに孤立した予定を残してしまう
            GoogleEventId = _original?.GoogleEventId,
            GoogleCalendarId = _original?.GoogleCalendarId,
            GoogleUpdated = _original?.GoogleUpdated,
            GoogleRaw = _original?.GoogleRaw,
            GoogleMissing = _original?.GoogleMissing ?? false,
            PushRejection = _original?.PushRejection,
            PushRejectionFingerprint = _original?.PushRejectionFingerprint,
            Status = _original?.Status,
            Source = _original?.Source,

            // 添付は「足した・外した」という操作をしたときだけ保存する。触っていなければ
            // 前の値（null なら null のまま）を引き継ぐ
            PendingAttachments = _attachmentsDirty
                ? EventMapper.ToPendingAttachmentsJson(_attachments)
                : _original?.PendingAttachments,

            UpdatedAt = DateTimeOffset.Now,
        };
    }

    /// <summary>
    /// 読めた入力は「09:30」の形に揃える。
    /// <para>
    /// 候補から選ぶと「10:30（1時間30分）」が入るので、長さの添え字を落とす。
    /// 読めない入力はそのまま残す。打ちかけを消されると直せない。
    /// </para>
    /// </summary>
    private static string Tidy(string? value) =>
        TimeInput.Parse(value) is { } time ? TimeInput.Format(time) : value ?? string.Empty;

    /// <summary>開始時刻が動いたぶん、終了時刻も動かして長さを保つ。</summary>
    private void ShiftEnd(TimeOnly? before)
    {
        if (before is not { } previous ||
            TimeInput.Parse(_startTimeText) is not { } start ||
            TimeInput.Parse(_endTimeText) is not { } end) return;

        // 元から逆転していたら触らない。直そうとしている最中かもしれない
        if (end <= previous) return;

        var length = end - previous;
        EndTimeText = TimeInput.Format(start.Add(length));
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NewId() => Guid.NewGuid().ToString("N")[..15];

    /// <summary>値を差し替えて、保存できるかどうかも出し直す。</summary>
    private bool SetAndRevalidate<T>(ref T field, T value,
        [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (!Set(ref field, value, propertyName)) return false;

        Raise(nameof(CanSave), nameof(ValidationMessage));
        return true;
    }
}
