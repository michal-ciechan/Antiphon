using System.IO.Abstractions.TestingHelpers;
using System.Text.RegularExpressions;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// A Docker host and checkout for the verify-card0660-codex-image command, in process. docker answers as the fake of the retired
/// scripts/fixtures/c913-image-wrapper.ps1 did: version 27.5.1; the tag is absent until a build (unless the revision fault, with
/// --skip-build, or TagExists); the label is the checkout's SHA (forty c's on the tag under the revision fault); the identity is
/// sha256:b{64} ("not-an-image" under the image-id fault); the second volume create fails under partial-create; and every probe
/// prints "C660_ROW &lt;row&gt; ok native", except net9-offline under child-exit (exit 17), wrong-row and duplicate-row. git
/// answers rev-parse HEAD and status (" M owned-fixture" under the dirty fault) and nothing else. The volume owner token and the
/// nonce are Token; the clock stands at 2026-11-24T09:00:00Z.
/// </summary>
internal sealed class CodexImageWorld
{
    public const string Sha = "0123456789abcdef0123456789abcdef01234567";
    public const string Token = "abcdef0123456789abcdef0123456789";
    public const string Owner = "c660q-20261124T090000Z-abcdef";
    public static readonly string ImageId = "sha256:" + new string('b', 64);
    public static readonly string Checkout = OperatingSystem.IsWindows() ? @"C:\c660" : "/c660";
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\c660-results" : "/c660-results";

    private readonly List<NightlyLaunch> _launches = [];
    private int _creates;
    private int _inits;

    /// <summary>The fixture's fault: none, child-exit, wrong-row, duplicate-row, image-id, partial-create, revision or dirty.</summary>
    public string Fault { get; init; } = "none";
    public int DockerVersionExit { get; init; }
    public bool DockerMissing { get; init; }
    public bool TagExists { get; init; }
    public int BuildExit { get; init; }
    public string ImageLabel { get; init; } = Sha;
    public int CacheInitExit { get; init; }
    public int Init1Exit { get; init; }
    public int Init2Exit { get; init; }
    public string GitHead { get; init; } = Sha;
    public string GitStatus { get; init; } = "";
    public string GitStderr { get; init; } = "";

    /// <summary>A probe row's exit and output instead of the fixture's answer.</summary>
    public Dictionary<string, (int Exit, string Output)> RowAnswers { get; } = [];

    public MockFileSystem Files { get; } = new();
    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.Parse("2026-11-24T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    public string ResultsPath => Path.Combine(Root, Fault);
    private string _resultsRoot = "";

    public IReadOnlyList<NightlyLaunch> Launches => _launches;
    public IReadOnlyList<string[]> DockerCalls => _launches.Where(launch => launch.FileName == "docker").Select(launch => launch.Arguments.ToArray()).ToArray();
    public IReadOnlyList<NightlyLaunch> GitCalls => _launches.Where(launch => launch.FileName == "git").ToArray();
    public IReadOnlyList<string> Created => DockerCalls.Where(call => call[0] == "volume" && call[1] == "create").Select(call => call[^1]).ToArray();
    public IReadOnlyList<string> Removed => DockerCalls.Where(call => call[0] == "volume" && call[1] == "rm").Select(call => call[^1]).ToArray();

    /// <summary>The probe container of a row (the argument after /c660/verify-codex-image.sh).</summary>
    public string[] ProbeCall(string row) => DockerCalls.Single(call =>
    {
        var at = Array.IndexOf(call, "/c660/verify-codex-image.sh");
        return at >= 0 && at + 1 < call.Length && call[at + 1] == row;
    });

    /// <summary>The values after each --mount, in order.</summary>
    public static string[] Mounts(string[] call) =>
        call.Select((argument, at) => (argument, at)).Where(pair => pair.argument == "--mount" && pair.at + 1 < call.Length).Select(pair => call[pair.at + 1]).ToArray();

    public string Evidence(string name) => Files.File.ReadAllText(Path.Combine(_resultsRoot, name));

    public IReadOnlyList<string> EvidenceNames() =>
        Files.Directory.Exists(_resultsRoot)
            ? Files.Directory.GetFiles(_resultsRoot).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray()
            : [];

    public (int Exit, string Output, string[] Lines) Run(string target = "session-testing", bool skipBuild = false, string? resultsRoot = null,
        string? sourceRevision = null)
    {
        _launches.Clear();
        _creates = 0;
        _inits = 0;
        _resultsRoot = resultsRoot == null ? ResultsPath
            : Path.IsPathRooted(resultsRoot) ? resultsRoot : Path.Combine(Checkout, resultsRoot);
        using var output = new StringWriter();
        var host = new NightlyHost
        {
            Clock = Clock,
            Git = (_, arguments) => throw new NotSupportedException("the qualification runs git on the launcher: " + string.Join(" ", arguments)),
            Launcher = new RecordingLauncher(Answer),
            Processes = new FakeProcessTable(),
            Probe = new FakeHostProbe(),
            Out = output,
            Error = output,
            Trace = TextWriter.Null,
            Variables = _ => null,
            Sleep = Clock.Advance,
        };
        List<string> arguments = ["--target", target, "--image", "c913-test:" + Fault, "--source-revision", sourceRevision ?? Sha,
            "--results-root", resultsRoot ?? ResultsPath];
        if (skipBuild) arguments.Add("--skip-build");
        var exit = CodexImageQualification.Run(CodexImageOptions.Parse(arguments, Checkout), host, Files, new CodexImageSeams { Token = () => Token });
        var text = output.ToString().ReplaceLineEndings("\n");
        return (exit, text, text.TrimEnd('\n').Split('\n'));
    }

    private static NightlyLaunchResult Result(int exit, string text) => new() { ExitCode = exit, LogText = text, StandardOutputText = text };

    private NightlyLaunchResult Answer(NightlyLaunch launch)
    {
        _launches.Add(launch);
        var a = launch.Arguments.ToArray();
        if (launch.FileName == "git")
        {
            var command = string.Join(" ", a);
            var stdout = command switch
            {
                "rev-parse HEAD" => GitHead + "\n",
                "status --porcelain --untracked-files=no" => Fault == "dirty" ? " M owned-fixture\n" : GitStatus,
                _ => throw new NotSupportedException("Unexpected Git observation: " + command),
            };
            return new NightlyLaunchResult { ExitCode = 0, StandardOutputText = stdout, StandardErrorText = GitStderr, LogText = GitStderr + stdout };
        }
        if (launch.FileName != "docker") throw new NotSupportedException("Unexpected tool: " + launch.CommandText);
        if (DockerMissing) throw new System.ComponentModel.Win32Exception(2, "The system cannot find the file specified.");
        launch.CaptureOutput.ShouldBeTrue("docker's output is read, not shared with the console");
        if (a[0] == "version") return Result(DockerVersionExit, "27.5.1\n");
        if (a[0] == "image")
        {
            var tag = a[^1].StartsWith("c913-test:", StringComparison.Ordinal);
            if (tag && !TagExists && Fault != "revision" && !DockerCalls.Any(call => call[0] == "build")) return Result(1, "Error: No such image: " + a[^1] + "\n");
            if (string.Join(" ", a).Contains("org.opencontainers.image.revision", StringComparison.Ordinal))
                return Result(0, (Fault == "revision" && tag ? new string('c', 40) : ImageLabel) + "\n");
            return Result(0, (Fault == "image-id" ? "not-an-image" : ImageId) + "\n");
        }
        if (a[0] == "volume" && a[1] == "create")
        {
            _creates++;
            return Fault == "partial-create" && _creates == 2 ? Result(1, "Error response from daemon: create failed\n") : Result(0, a[^1] + "\n");
        }
        if (a[0] == "build") return Result(BuildExit, "#1 building\n");
        if (a[0] != "run") return Result(0, "");
        var at = Array.IndexOf(a, "/c660/verify-codex-image.sh");
        if (at >= 0)
        {
            var row = a[at + 1];
            if (RowAnswers.TryGetValue(row, out var answer)) return Result(answer.Exit, answer.Output);
            if (row == "net9-offline")
            {
                switch (Fault)
                {
                    case "child-exit": return Result(17, "C660_ROW " + row + " ok native\n");
                    case "wrong-row": return Result(0, "C660_ROW wrong ok native\n");
                    case "duplicate-row": return Result(0, "C660_ROW " + row + " ok native\nC660_ROW " + row + " ok native\n");
                }
            }
            return Result(0, "C660_ROW " + row + " ok native\n");
        }
        if (a[^1] == "/stack/init-state.sh") return Result(++_inits == 1 ? Init1Exit : Init2Exit, "state-init owned uid=1654\n");
        if (a[^1] == CodexImageQualification.CacheInitScript) return Result(CacheInitExit, "");
        return Result(0, "");
    }
}
