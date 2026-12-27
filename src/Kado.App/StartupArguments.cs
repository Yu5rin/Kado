namespace Kado.App;

/// <summary>
/// 起動の引数。WPF にも Windows API にも触れない純粋な部分で、Linux で試験できる。
/// </summary>
internal static class StartupArguments
{
    /// <summary>
    /// 入れ替え直後の起動だと新しいほうへ伝える合図。1.3.x までの版が、入れ替えたあとに付けて起動する。
    /// </summary>
    internal const string AfterUpdate = "--after-update";

    /// <summary>
    /// 自分で立ち上げ直したあと（復元・壊れたデータの退避・失敗後のやり直し・シャットダウンの取り消し）の合図。
    /// </summary>
    internal const string AfterRestart = "--after-restart";

    /// <summary>
    /// 窓を出さずに、トレイに入った状態で始めるよう伝える合図。
    /// 常駐中の自動更新で、トレイに入っていた窓を、再起動のたびに前へ出さないため。
    /// </summary>
    internal const string KeepHidden = "--keep-hidden";

    // 次の3つと合図の名前の頭は、配った版どうしが当てにする約束。後の版で変えない。

    /// <summary>更新して起動した（次の引数がいままでの版）。二重起動の判定は、合図を出したあとに行う。</summary>
    internal const string UpdatedFrom = "--updated-from";

    /// <summary>起動できたことを知らせる先（次の引数が名前付きイベントの名前）。</summary>
    internal const string UpdateSignal = "--update-signal";

    /// <summary>更新に失敗し、元の版を起動し直した。</summary>
    internal const string UpdateFailed = "--update-failed";

    /// <summary>合図の名前の頭。このあとに GUID が付く。</summary>
    internal const string SignalPrefix = @"Local\Kado.Update.Started.";

    /// <summary>更新の引き継ぎで起動されたなら、いままでの版と合図の名前を返す。</summary>
    internal static (string From, string Signal)? Handoff(IReadOnlyList<string> args)
    {
        string? ValueOf(string name)
        {
            for (var i = 0; i + 1 < args.Count; i++)
            {
                if (string.Equals(args[i], name, StringComparison.Ordinal)) return args[i + 1];
            }

            return null;
        }

        return ValueOf(UpdatedFrom) is { } from && ValueOf(UpdateSignal) is { } signal
               && signal.StartsWith(SignalPrefix, StringComparison.Ordinal)
            ? (from, signal)
            : null;
    }

    /// <summary>前のプロセスが終わるのを待つ長さ。</summary>
    internal static readonly TimeSpan PreviousProcessWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 二重起動の判定の前に、前のプロセスが終わるのを待つべきか。
    /// <para>
    /// 待たずに判定すると、前のプロセスがまだミューテックスを持っていて「すでに起動しています」で
    /// 即座に終わり、立ち上げ直したのに起動しないように見える。
    /// </para>
    /// </summary>
    internal static bool WaitsForPreviousProcess(IEnumerable<string> args) =>
        args.Any(a => string.Equals(a, AfterUpdate, StringComparison.Ordinal)
                      || string.Equals(a, AfterRestart, StringComparison.Ordinal)
                      || string.Equals(a, UpdateFailed, StringComparison.Ordinal));

    /// <summary>窓を隠したまま始めるよう伝えられているか。</summary>
    internal static bool KeepsHidden(IEnumerable<string> args) =>
        args.Any(a => string.Equals(a, KeepHidden, StringComparison.Ordinal));
}
