using AgsCopy.Core.Models;

namespace AgsCopy.Core.Tests;

public class ScriptTests
{
    private static readonly CopyJob Job = new() { Name = "Contabilità", Source = new JobEndpoint { Path = "/data" }, Destination = new JobEndpoint { Path = "/backup" } };

    [Fact]
    public async Task A_script_gets_the_run_in_its_variables_and_its_output_is_kept()
    {
        var record = new RunRecord { Outcome = RunOutcome.Warning, FilesCopied = 12 };
        var r = await ScriptRunner.RunAsync("echo \"$AGSCOPY_JOB_NAME $AGSCOPY_PHASE $AGSCOPY_OUTCOME $AGSCOPY_FILES_COPIED\"; echo oops >&2; exit 3",
            ScriptRunner.Variables(Job, record, "after"), TimeSpan.FromSeconds(30), default);
        Assert.Equal(3, r.ExitCode);
        Assert.False(r.Ok);
        Assert.Contains("Contabilità after Warning 12", r.Output);
        Assert.Contains("oops", r.Output);
        Assert.True((await ScriptRunner.RunAsync("true", ScriptRunner.Variables(Job, record, "before"), TimeSpan.FromSeconds(30), default)).Ok);
    }

    [Fact]
    public async Task A_script_that_runs_too_long_is_stopped()
    {
        var r = await ScriptRunner.RunAsync("sleep 30", new Dictionary<string, string>(), TimeSpan.FromSeconds(1), default);
        Assert.True(r.TimedOut);
        Assert.False(r.Ok);
        Assert.True(r.Duration < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task A_script_waiting_for_input_gets_none()
    {
        var r = await ScriptRunner.RunAsync("read x; echo \"got [$x]\"", new Dictionary<string, string>(), TimeSpan.FromSeconds(10), default);
        Assert.True(r.Ok);
        Assert.Contains("got []", r.Output);
    }
}
