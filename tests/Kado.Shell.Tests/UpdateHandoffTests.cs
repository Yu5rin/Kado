using Kado.App;
using Kado.App.Update;

namespace Kado.Shell.Tests;

public class UpdateHandoffTests
{
    private static StartOutcome Wait(Func<int, bool> signaled, Func<int, bool> exited)
    {
        var step = 0;
        return StartConfirmation.Wait(_ => signaled(step), () => exited(step), TimeSpan.FromSeconds(1), () => step++ * 200);
    }

    [Fact]
    public void 合図が来れば起動できた() => Assert.Equal(StartOutcome.Started, Wait(s => s >= 2, _ => false));

    [Fact]
    public void 合図の前に終われば戻す() => Assert.Equal(StartOutcome.Exited, Wait(_ => false, s => s >= 1));

    [Fact]
    public void 合図もなく動いていれば戻さない() => Assert.Equal(StartOutcome.TimedOut, Wait(_ => false, _ => false));

    [Fact]
    public void 引き継ぎの引数を読む()
    {
        var name = StartupArguments.SignalPrefix + "abc";

        Assert.Equal(("1.3.7", name), StartupArguments.Handoff(["--updated-from", "1.3.7", "--update-signal", name]));
        Assert.Null(StartupArguments.Handoff(["--updated-from", "1.3.7"]));
        Assert.Null(StartupArguments.Handoff(["--updated-from", "1.3.7", "--update-signal", "Global\\other"]));
    }

    [Fact]
    public void 配った版が使う約束は変えない()
    {
        Assert.Equal("--after-update", StartupArguments.AfterUpdate);
        Assert.Equal("--keep-hidden", StartupArguments.KeepHidden);
        Assert.Equal("--updated-from", StartupArguments.UpdatedFrom);
        Assert.Equal("--update-signal", StartupArguments.UpdateSignal);
        Assert.Equal(@"Local\Kado.Update.Started.", StartupArguments.SignalPrefix);
    }
}
