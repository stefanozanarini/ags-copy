using System.Diagnostics;
using System.Text;
using AgsCopy.Core.Models;

namespace AgsCopy.Core;

/// <summary>What a script before or after a run did.</summary>
public sealed record ScriptResult(int? ExitCode, bool TimedOut, string Output, TimeSpan Duration)
{
    public bool Ok => ExitCode == 0 && !TimedOut;
}

/// <summary>
/// Runs the commands of <see cref="JobScripts"/> through cmd.exe (sh elsewhere, for the tests) as the service's
/// account, with the run's details in AGSCOPY_* variables. Output and errors are kept for the log (the last
/// 64 KB); a script that runs too long is stopped with every process it started.
/// </summary>
public static class ScriptRunner
{
    private const int MaxOutput = 64 * 1024;

    public static async Task<ScriptResult> RunAsync(string command, IReadOnlyDictionary<string, string> environment, TimeSpan timeout, CancellationToken ct)
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { Arguments = "/d /s /c \"" + command + "\"" }
            : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", command } };
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.RedirectStandardInput = true;
        info.StandardOutputEncoding = info.StandardErrorEncoding = OperatingSystem.IsWindows() ? Encoding.GetEncoding(OemCodePage()) : Encoding.UTF8;
        info.WorkingDirectory = OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/";
        foreach (var (k, v) in environment) info.Environment[k] = v;

        var output = new StringBuilder();
        void Add(string? line)
        {
            if (line == null) return;
            lock (output)
            {
                output.AppendLine(line);
                if (output.Length > 2 * MaxOutput) output.Remove(0, output.Length - MaxOutput);
            }
        }

        var watch = Stopwatch.StartNew();
        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => Add(e.Data);
        process.ErrorDataReceived += (_, e) => Add(e.Data);
        process.Start();
        process.StandardInput.Close(); // a script that asks for input gets none instead of hanging
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            process.WaitForExit(10_000);
            if (!timedOut) throw;
        }
        process.WaitForExit(); // the end of the output
        string text;
        lock (output) text = output.Length > MaxOutput ? output.ToString(output.Length - MaxOutput, MaxOutput) : output.ToString();
        return new ScriptResult(timedOut ? null : process.ExitCode, timedOut, text.TrimEnd(), watch.Elapsed);
    }

    private static int OemCodePage()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
        }
        catch (Exception)
        {
            return 850;
        }
    }

    /// <summary>The variables a script gets: the job, its run and, after the copy, how it went.</summary>
    /// <summary>
    /// The run's message holds names from the source (links, folders, error texts with paths), which a user who is
    /// not an administrator may choose. cmd expands %AGSCOPY_MESSAGE% before it reads the line, so "a&amp;net user ..."
    /// in a folder name would run as SYSTEM: the characters cmd treats specially become '_', line breaks spaces.
    /// </summary>
    public static string Plain(string? text) =>
        string.Concat((text ?? "").Select(c => c is '&' or '|' or '<' or '>' or '^' or '%' or '!' or '"' ? '_' : c < ' ' ? ' ' : c));

    public static Dictionary<string, string> Variables(CopyJob job, RunRecord record, string phase, string? reportFile = null)
    {
        var env = new Dictionary<string, string>
        {
            ["AGSCOPY_PHASE"] = phase,
            ["AGSCOPY_JOB_ID"] = job.Id.ToString(),
            ["AGSCOPY_JOB_NAME"] = job.Name,
            ["AGSCOPY_RUN_ID"] = record.Id.ToString(),
            ["AGSCOPY_TRIGGER"] = record.Trigger.ToString(),
            ["AGSCOPY_MODE"] = job.Mode.ToString(),
            ["AGSCOPY_SOURCES"] = string.Join("|", job.Sources.Select(s => s.Path)),
            ["AGSCOPY_DESTINATIONS"] = string.Join("|", job.Destinations.Select(d => d.Path)),
            ["AGSCOPY_START"] = record.StartUtc.ToString("o"),
        };
        if (phase == "after")
        {
            env["AGSCOPY_OUTCOME"] = record.Outcome.ToString();
            env["AGSCOPY_FILES_COPIED"] = record.FilesCopied.ToString();
            env["AGSCOPY_BYTES_COPIED"] = record.BytesCopied.ToString();
            env["AGSCOPY_ERRORS"] = record.Errors.ToString();
            env["AGSCOPY_MESSAGE"] = Plain(record.Message);
        }
        if (reportFile != null) env["AGSCOPY_REPORT"] = reportFile;
        return env;
    }
}
