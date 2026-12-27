using System.Diagnostics;
using System.IO;
using System.Threading;
using Kado.Core.Net;
using Kado.Presentation.Update;

namespace Kado.App.Update;

/// <summary>
/// 更新の Windows 側。確認とダウンロードは <see cref="UpdateClient"/>、exe の入れ替えは
/// <see cref="ExecutableSwap"/>。ここは、入れ替えられるかの判断と、新しい版の起動の確かめを持つ。
/// </summary>
internal sealed class UpdateService
{
    /// <summary>新しい版の合図を待つ上限。過ぎても動いていれば、戻さずに任せる（利用者が窓を見ているかもしれない）。</summary>
    internal static readonly TimeSpan SignalWait = TimeSpan.FromMinutes(3);

    private readonly Action<string> _log;
    private readonly UpdateClient _client;

    public UpdateService(Action<string> log)
    {
        _log = log;

        var http = KadoHttp.CreateClient(Timeout.InfiniteTimeSpan);
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Kado/{CurrentVersion}");
        _client = new UpdateClient(http, CurrentVersion, log);
    }

    public static UpdateVersion CurrentVersion =>
        typeof(UpdateService).Assembly.GetName().Version is { } v
            ? new UpdateVersion(v.Major, v.Minor, Math.Max(v.Build, 0))
            : default;

    private static string ExePath => Environment.ProcessPath ?? string.Empty;

    private static string WorkDirectory => Path.Combine(Path.GetTempPath(), "Kado", "update");

    public static UpdatePolicy? LoadPolicy() =>
        Path.GetDirectoryName(ExePath) is { Length: > 0 } directory ? UpdatePolicy.Load(directory) : null;

    public Task<UpdateCheck> CheckAsync(string userSource, CancellationToken cancellationToken = default) =>
        Task.Run(() => _client.CheckAsync(userSource, LoadPolicy(), cancellationToken), cancellationToken);

    /// <summary>自分で入れ替えられるか。だめなら理由。</summary>
    public static (bool Ok, string? Reason) CanInstall()
    {
#if DEBUG
        return (false, "開発中のビルドでは入れ替えません。");
#else
        var directory = Path.GetDirectoryName(ExePath);
        if (string.IsNullOrEmpty(directory)) return (false, "実行ファイルの場所が分からないため、入れ替えられません。");

        try
        {
            var probe = Path.Combine(directory, $".kado-write-test-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return (true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, $"{directory} に書き込めないため、自分では入れ替えられません。配布元から取り直して置き換えてください。");
        }
#endif
    }

    public Task<string> DownloadAsync(UpdateRelease release) =>
        Task.Run(() => _client.DownloadAsync(release, WorkDirectory));

    /// <summary>
    /// exe を入れ替え、新しい版を起動して、起動できた合図を待つ。合図の前に終わったら元の版へ戻す。
    /// </summary>
    /// <param name="downloaded">照合の済んだ新しい exe。</param>
    /// <param name="keepHidden">新しい版を、窓を隠したまま始めるか。</param>
    /// <remarks>呼ぶ側は、先に常駐の後片付けを済ませておく（改名の途中で入力や終了を受けないように）。</remarks>
    public Task<SwapResult> ApplyAsync(string downloaded, bool keepHidden)
    {
        LoadReferencedAssemblies();

        return Task.Run(() => ExecutableSwap.Run(
            ExePath, downloaded, exe => LaunchAndConfirm(exe, keepHidden), _log));
    }

    /// <summary>
    /// 単一 exe は、まだ読んでいない部品を exe のパスから読む。改名したあとは読めなくなるので、
    /// 入れ替える前に読み切っておく。
    /// </summary>
    private void LoadReferencedAssemblies()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<System.Reflection.Assembly>([typeof(UpdateService).Assembly]);

        while (pending.TryPop(out var assembly))
        {
            foreach (var name in assembly.GetReferencedAssemblies())
            {
                if (!seen.Add(name.FullName)) continue;

                try
                {
                    pending.Push(System.Reflection.Assembly.Load(name));
                }
                catch (Exception ex) when (ex is IOException or BadImageFormatException)
                {
                    _log($"更新: 先読みできない部品 {name.Name}");
                }
            }
        }
    }

    private void LaunchAndConfirm(string exe, bool keepHidden)
    {
        var name = StartupArguments.SignalPrefix + Guid.NewGuid().ToString("N");
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, name);

        var start = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var argument in new[]
                 {
                     StartupArguments.UpdatedFrom, CurrentVersion.ToString(), StartupArguments.UpdateSignal, name,
                 })
        {
            start.ArgumentList.Add(argument);
        }

        if (keepHidden) start.ArgumentList.Add(StartupArguments.KeepHidden);

        using var process = Process.Start(start)
                            ?? throw new InvalidOperationException("新しい版を起動できませんでした。");

        var outcome = StartConfirmation.Wait(
            span => started.WaitOne(span), () => process.HasExited, SignalWait, () => Environment.TickCount64);

        _log($"更新: 新しい版の起動の確認 = {outcome}");

        if (outcome == StartOutcome.Exited) throw new InvalidOperationException("新しい版が起動の途中で終わりました。");
    }

    /// <summary>元の版を起動し直す（戻したあと）。</summary>
    public bool RelaunchPrevious()
    {
        try
        {
            var start = new ProcessStartInfo(ExePath) { UseShellExecute = false };
            start.ArgumentList.Add(StartupArguments.UpdateFailed);
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _log($"更新: 元の版を起動し直せなかった。{NetworkDiagnostics.Summarize(ex)}");
            return false;
        }
    }

    /// <summary>前回の更新の残り（.old・作業フォルダー・1.3.x の控え）を片付ける。</summary>
    public void CleanupLeftovers()
    {
        if (ExePath.Length > 0)
        {
            // 消す前に、入れ替えの途中で終わった状態（exe が無く .old だけ）を戻す
            ExecutableSwap.RecoverLeftovers(ExePath, _log);
            ExecutableSwap.TryDelete(ExePath + ExecutableSwap.OldSuffix);
            ExecutableSwap.TryDelete(ExePath + ExecutableSwap.FailedSuffix);
        }

        // 更新の前に取ったデータベースの写し。起動できたあとは要らない
        Kado.Data.Backup.UpdateSnapshot.Delete(Kado.Data.CalendarDatabase.DefaultPath);

        try
        {
            if (Directory.Exists(WorkDirectory)) Directory.Delete(WorkDirectory, recursive: true);

            var staged = Path.Combine(Kado.Data.DataLocation.Directory, "updates");
            if (Directory.Exists(staged))
            {
                foreach (var file in Directory.EnumerateFiles(staged, "Kado-v*.exe")) ExecutableSwap.TryDelete(file);
                if (!Directory.EnumerateFileSystemEntries(staged).Any()) Directory.Delete(staged);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 次の起動でまた試す
        }
    }
}
