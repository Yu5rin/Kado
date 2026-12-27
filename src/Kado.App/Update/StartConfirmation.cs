namespace Kado.App.Update;

internal enum StartOutcome
{
    /// <summary>新しい版から合図が来た。</summary>
    Started,

    /// <summary>合図の前に終わった。元の版へ戻す。</summary>
    Exited,

    /// <summary>合図は無いがまだ動いている。戻さずに任せる。</summary>
    TimedOut,
}

/// <summary>
/// 新しい版が起動できたかを、合図で確かめる（一定時間生きていることは、起動できた証拠にしない）。
/// </summary>
internal static class StartConfirmation
{
    public static StartOutcome Wait(
        Func<TimeSpan, bool> signaled, Func<bool> exited, TimeSpan limit, Func<long> milliseconds)
    {
        var step = TimeSpan.FromMilliseconds(200);
        var until = milliseconds() + (long)limit.TotalMilliseconds;

        while (true)
        {
            if (signaled(step)) return StartOutcome.Started;

            // 合図を出してすぐ終わった場合を取りこぼさない
            if (exited()) return signaled(TimeSpan.Zero) ? StartOutcome.Started : StartOutcome.Exited;

            if (milliseconds() >= until) return StartOutcome.TimedOut;
        }
    }
}
