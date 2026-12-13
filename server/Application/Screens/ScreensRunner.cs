using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Screens;

/// <summary>
/// GitHub #238: what a screens run asks the repo's command to capture. <see cref="RepositoryPath"/> is a project's local checkout of
/// the repo; the command fetches <see cref="BaseSha"/> and <see cref="HeadSha"/>, builds Storybook at both, screenshots the stories
/// the change affects and writes <c>manifest.json</c> (<see cref="ScreensManifest"/>) into <see cref="OutputDirectory"/>.
/// </summary>
public sealed record ScreensJob(
    Guid RunId,
    string Repo,
    int PrNumber,
    string BaseSha,
    string HeadSha,
    string HeadRef,
    string RepositoryPath,
    IReadOnlyList<string> ChangedFiles,
    ScreensConfig Config,
    string OutputDirectory,
    TimeSpan Timeout)
{
    /// <summary>GitHub #240: <c>book</c> captures every scenario story at <see cref="HeadSha"/> alone (no base, no diff); else <c>pr</c>.</summary>
    public string Mode { get; init; } = ScreensModes.Pr;
}

/// <summary>GitHub #240: what a screens run captures.</summary>
public static class ScreensModes
{
    /// <summary>A pull request's affected stories at its base and head.</summary>
    public const string Pr = "pr";

    /// <summary>The repo's scenario book: every story matching screens.yaml <c>book</c>, at the default branch head.</summary>
    public const string Book = "book";
}

/// <summary>How the command ended. <see cref="Error"/> is null on success; <see cref="LogTail"/> is its last output lines.</summary>
public sealed record ScreensRunnerResult(string? Error, string? LogTail)
{
    public bool Ok => Error is null;
}

/// <summary>Runs a screens job. The default starts the repo's command; tests write the manifest themselves.</summary>
public interface IScreensRunner
{
    Task<ScreensRunnerResult> RunAsync(ScreensJob job, CancellationToken ct);
}

/// <summary>
/// GitHub #238: the command's output, <c>manifest.json</c> in the run folder (paths are relative to it).
/// </summary>
public sealed record ScreensManifest(
    int Version,
    IReadOnlyList<ScreensManifestStory> Stories,
    IReadOnlyList<ScreensManifestShot> Shots,
    string? Storybook,
    bool Truncated,
    IReadOnlyList<string>? Notes);

public sealed record ScreensManifestStory(string Id, string Title, string Name, string? File, string? Why, bool AtBase)
{
    /// <summary>GitHub #240: the story's <c>parameters.scenario</c> when it is a scenario step.</summary>
    public ScreensManifestScenario? Scenario { get; init; }
}

/// <summary>GitHub #240: a scenario step: its job (J1 to J8) and title, its step number and title, who it is for and what they are trying to do.</summary>
public sealed record ScreensManifestScenario(string Job, string? JobTitle, int Step, string? StepTitle, string? Person, string? Goal);

public sealed record ScreensManifestShot(
    string StoryId,
    string Viewport,
    int Width,
    int Height,
    string? Before,
    string? After,
    string? Diff,
    double DiffRatio,
    bool Changed,
    IReadOnlyList<ScreensManifestFinding>? Findings)
{
    /// <summary>GitHub #240: what the head screenshot shows, as text (headings, actions, counts), for scoring.</summary>
    public string? Outline { get; init; }

    /// <summary>GitHub #240: the same for the base screenshot.</summary>
    public string? BaseOutline { get; init; }
}

/// <summary>An overlapping (<c>overlap</c>) or clipped (<c>clipped</c>) control at the head; <see cref="Introduced"/> when the base had no such finding.</summary>
public sealed record ScreensManifestFinding(string Kind, string Element, string? Other, bool Introduced, ScreensRect? Rect);

public sealed record ScreensRect(double X, double Y, double Width, double Height);

/// <summary>
/// GitHub #238: starts the repo's screens command (screens.yaml <c>command</c>, read at the PR's base) in <c>workdir</c> of the checkout,
/// with the path of a JSON spec as its last argument, and stops it (and its children) at the timeout. The output goes to
/// <c>run.log</c> in the run folder.
/// </summary>
public sealed class ProcessScreensRunner(ILogger<ProcessScreensRunner> logger) : IScreensRunner
{
    private const int TailLines = 60;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public async Task<ScreensRunnerResult> RunAsync(ScreensJob job, CancellationToken ct)
    {
        var workdir = job.Config.Workdir is "" ? job.RepositoryPath : Path.Combine(job.RepositoryPath, job.Config.Workdir);
        if (!Directory.Exists(workdir))
            return new ScreensRunnerResult($"The checkout has no folder '{job.Config.Workdir}' ({workdir}).", null);
        Directory.CreateDirectory(job.OutputDirectory);
        var specPath = Path.Combine(job.OutputDirectory, "spec.json");
        await File.WriteAllTextAsync(specPath, JsonSerializer.Serialize(Spec(job), Json), ct);

        var parts = SplitCommand(job.Config.Command);
        if (parts.Count == 0)
            return new ScreensRunnerResult("screens.yaml has an empty command.", null);
        var start = new ProcessStartInfo(parts[0])
        {
            WorkingDirectory = workdir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in parts.Skip(1))
            start.ArgumentList.Add(arg);
        start.ArgumentList.Add(specPath);
        start.Environment["ANTIPHON_SCREENS_SPEC"] = specPath;

        var tail = new Queue<string>();
        var logPath = Path.Combine(job.OutputDirectory, "run.log");
        await using var log = new StreamWriter(logPath, append: false, Encoding.UTF8) { AutoFlush = true };
        var gate = new object();
        void Line(string? line)
        {
            if (line is null)
                return;
            lock (gate)
            {
                log.WriteLine(line);
                tail.Enqueue(line);
                while (tail.Count > TailLines)
                    tail.Dequeue();
            }
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("the process did not start");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new ScreensRunnerResult($"Could not start '{parts[0]}' in {workdir}: {ex.Message}", null);
        }

        using (process)
        {
            process.StandardInput.Close();
            process.OutputDataReceived += (_, e) => Line(e.Data);
            process.ErrorDataReceived += (_, e) => Line(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(job.Timeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                if (ct.IsCancellationRequested)
                    throw;
                return new ScreensRunnerResult($"The command did not finish within {job.Timeout.TotalMinutes:0} minutes and was stopped.", Tail());
            }

            process.WaitForExit();
            logger.LogInformation("Screens command for {Repo}#{Pr} at {Head} exited {Code}", job.Repo, job.PrNumber, job.HeadSha, process.ExitCode);
            return process.ExitCode == 0
                ? new ScreensRunnerResult(null, Tail())
                : new ScreensRunnerResult($"The command exited with code {process.ExitCode}.", Tail());
        }

        string Tail()
        {
            lock (gate)
                return string.Join('\n', tail);
        }
    }

    /// <summary>The spec the command reads (camelCase JSON).</summary>
    internal static object Spec(ScreensJob job) => new
    {
        version = 1,
        runId = job.RunId,
        repo = job.Repo,
        prNumber = job.PrNumber,
        baseSha = job.BaseSha,
        headSha = job.HeadSha,
        headRef = job.HeadRef,
        repositoryPath = job.RepositoryPath,
        workdir = job.Config.Workdir,
        stories = job.Config.Stories,
        maxStories = job.Config.MaxStories,
        viewports = job.Config.Viewports.Select(v => new { name = v.Name, width = v.Width, height = v.Height }),
        changedFiles = job.ChangedFiles,
        outputDirectory = job.OutputDirectory,
        mode = job.Mode,
        book = job.Config.Book,
    };

    /// <summary>Splits a one-line command on spaces, keeping double- or single-quoted parts together.</summary>
    internal static List<string> SplitCommand(string command)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        foreach (var c in command)
        {
            if (quote is { } q)
            {
                if (c == q)
                    quote = null;
                else
                    current.Append(c);
            }
            else if (c is '"' or '\'')
                quote = c;
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }
            }
            else
                current.Append(c);
        }

        if (current.Length > 0)
            parts.Add(current.ToString());
        return parts;
    }

    private void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            logger.LogWarning(ex, "Could not stop the screens command (pid {Pid})", process.Id);
        }
    }
}
