using System.Collections;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Scripts.QualificationTimingTests;

namespace Antiphon.Tests.Scripts;

// The qualification timing driver's Integration cases: the capture shell and the capture identity start real shells, and the
// release cut runs on a real candidate checkout. They were Integration methods of the Unit class QualificationTimingTests,
// whose [Category=Unit] lane picked them as well; the lane categories are per class (TestLaneCategoryAnalyzer, 2026-12-26).
// The helpers stay in QualificationTimingTests. Same NotInParallel key: the budget and read-log seams are process-wide.
[Category("Integration")]
[NotInParallel(nameof(QualificationTimingTests))]
public sealed class QualificationTimingCaptureTests
{
    // ---- the capture shell and the capture identity ---------------------------------------------------------------

    // The capture shell resolver (the driver's own helper, here as CaptureShell.Resolve): Git's sh.exe beside git or on
    // PATH, never a literal /bin/sh on a Windows-shaped PATH, nothing when there is none. On Linux the capture launcher
    // then starts the resolved (planted) shell, and with the phase environment stripped keeps every other variable.
    [Test]
    [Category("Integration")]
    [ParallelLimiter<ProcessSpawnLimit>]
    [Timeout(60_000)]
    public void Capture_shell_resolver_takes_git_sh_never_bin_sh(CancellationToken cancellationToken)
    {
        var rows = new NightlyCaseRows();
        var root = NewRoot();
        try
        {
            var gitCmd = Path.Combine(root, "Program Files", "Git", "cmd");
            var gitUsr = Path.Combine(root, "Program Files", "Git", "usr", "bin");
            var direct = Path.Combine(root, "direct");
            var empty = Path.Combine(root, "empty");
            var probeRoot = Path.Combine(root, "probe");
            var probeDir = Path.Combine(probeRoot, "cap");
            foreach (var dir in new[] { gitCmd, gitUsr, direct, empty, probeDir }) Directory.CreateDirectory(dir);
            var plant = Path.Combine(gitUsr, "sh.exe");
            File.WriteAllText(plant, "#!/bin/sh\nprintf '%s\\n' \"$0\" > \"$QTIMING_CAPTURE_SHELL_MARKER\"\nexec /bin/sh \"$@\"\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(plant, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
                    | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            File.WriteAllText(Path.Combine(gitCmd, "git.exe"), "git");
            File.WriteAllText(Path.Combine(direct, "sh.exe"), "direct");
            var marker = Path.Combine(root, "marker");

            var beside = CaptureShell.Resolve("windows", gitCmd) ?? "";
            var besideOk = beside.Length > 0 && beside != "/bin/sh" && Slashed(beside) == Slashed(Path.GetFullPath(plant));
            rows.Check(besideOk, "capture-shell-resolver-windows-shape", beside);
            rows.Check(Slashed(CaptureShell.Resolve("windows", direct) ?? "") == Slashed(Path.GetFullPath(Path.Combine(direct, "sh.exe"))), "capture-shell-resolver-path-sh-exe");
            var binRejected = string.IsNullOrWhiteSpace(CaptureShell.Resolve("windows", "/bin"));
            if (!OperatingSystem.IsWindows()) binRejected = binRejected && File.Exists("/bin/sh");
            rows.Check(binRejected, "capture-shell-resolver-skips-bin-sh");
            rows.Check(string.IsNullOrWhiteSpace(CaptureShell.Resolve("windows", empty)), "capture-shell-absent-skips");
            if (OperatingSystem.IsWindows() || !besideOk)
            {
                // The planted shell is a POSIX script (a shebang); Windows cannot start it.
                rows.ShouldAllPass(4);
                return;
            }

            var capture = new CaptureShell(beside, probeDir) { ChildExit = 0, Forward = true };
            rows.Check(capture.Shell == beside, "capture-shell-seam-embeds-resolved-shell");
            capture.Run(NightlyChunkRunner.OwnedLaunch("dotnet", ["--report-trx"], probeRoot, 10000,
                new Hashtable { [TestPhaseEnvironment.RootVariable] = probeRoot, ["QTIMING_CAPTURE_SHELL_MARKER"] = marker }, Path.Combine(probeRoot, "a.log")));
            var markerText = File.Exists(marker) ? File.ReadAllText(marker).Trim() : "";
            var started = markerText == beside && ReadOr(Path.Combine(probeDir, "stdout-0")) == "QUAL-OUT" && ReadOr(Path.Combine(probeDir, "stderr-0")) == "QUAL-ERR"
                && ReadOr(Path.Combine(probeDir, "exit-0")).Trim() == "0" && Directory.GetFiles(probeDir, "seen-*").Length >= 1;
            rows.Check(started, "capture-shell-seam-starts-resolved-shell", "marker=" + markerText);

            var inherited = TestPhaseEnvironment.VariableNames.ToDictionary(name => name, name => "inherited-" + name);
            var off = new CaptureShell(beside, probeDir) { ChildExit = 0, Forward = false, EnvWitness = true, Inherited = inherited };
            off.Run(NightlyChunkRunner.OwnedLaunch("dotnet", ["--report-trx"], probeRoot, 10000,
                new Hashtable { [TestPhaseEnvironment.RootVariable] = "forwarded-phase", ["QTIMING_KEEP"] = "kept-value", ["QTIMING_CAPTURE_SHELL_MARKER"] = marker },
                Path.Combine(probeRoot, "b.log")));
            var dump = Directory.GetFiles(probeDir, "env-*").Order(StringComparer.Ordinal).LastOrDefault();
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in (dump == null ? "" : File.ReadAllText(dump)).Split('\n'))
            {
                var trimmed = line.TrimEnd('\r');
                var eq = trimmed.IndexOf('=');
                if (eq > 0) values[trimmed[..eq]] = trimmed[(eq + 1)..];
            }
            var phaseHits = values.Keys.Count(k => k.StartsWith(PhasePrefix, StringComparison.Ordinal));
            var pathValue = values.TryGetValue("PATH", out var p) ? p : values.TryGetValue("Path", out var q) ? q : "";
            var kept = pathValue.Length > 0 && values.GetValueOrDefault("QTIMING_KEEP") == "kept-value" && phaseHits == 0;
            rows.Check(kept, "capture-seam-off-keeps-non-phase", "count=" + values.Count + " path=" + (pathValue.Length > 0 ? 1 : 0) + " phase=" + phaseHits);
        }
        finally { Cleanup(root); }
        rows.ShouldAllPass(7);
    }

    // Stdout, stderr and the chunk exit stay the same with the phase environment forwarded to the child or stripped:
    // two runs per child exit (0 and 1) through the capture launcher, which starts the resolved shell for the chunk.
    [Test]
    [Category("Integration")]
    [ParallelLimiter<ProcessSpawnLimit>]
    [Timeout(180_000)]
    public void Capture_identity_is_the_same_with_the_phase_environment_forwarded_or_stripped(CancellationToken cancellationToken)
    {
        var shell = CaptureShell.Resolve();
        if (string.IsNullOrWhiteSpace(shell))
            Skip.Test("capture-identity shell-absent: no sh.exe on PATH and no Git for Windows sh.exe beside git");
        Console.WriteLine("DIAG capture-identity shell=" + shell);
        var rows = new NightlyCaseRows();
        var root = NewRoot();
        try
        {
            foreach (var childExit in new[] { 0, 1 })
            {
                var runs = new List<CaptureRun>();
                foreach (var forward in new[] { true, false })
                {
                    var capDir = Path.Combine(root, "e" + childExit + "-f" + (forward ? 1 : 0), "cap");
                    Directory.CreateDirectory(capDir);
                    var capture = new CaptureShell(shell!, capDir) { ChildExit = childExit, Forward = forward };
                    using var run = TimingRun.Start("nightly", "cap-" + childExit + "-" + (forward ? 1 : 0), capture.Run);
                    run.Dispatch();
                    string[] Files(string pattern) => Directory.GetFiles(capDir, pattern).Order(StringComparer.Ordinal).ToArray();
                    var suites = run.State.SuiteResults.Where(r => Field(r, "id") == "antiphon" && !PsValue.IsTrue(FieldObject(r, "skipped")))
                        .Select(r => Field(r, "exitCode")).ToArray();
                    runs.Add(new CaptureRun(
                        run.ExitCode,
                        string.Join(",", suites),
                        string.Join("|", Files("stdout-*").Select(File.ReadAllText)),
                        string.Join("|", Files("stderr-*").Select(File.ReadAllText)),
                        string.Join(",", Files("exit-*").Select(f => File.ReadAllText(f).Trim())),
                        Files("seen-*").Length,
                        string.Join("|", Payloads(run.LogRoot))));
                    QualificationTiming.Reset();
                }
                var (on, offRun) = (runs[0], runs[1]);
                var outParts = on.StdOut.Split('|');
                var errParts = on.StdErr.Split('|');
                var exitParts = on.Exits.Split(',');
                var suiteParts = on.Suites.Split(',');
                var bytesOk = outParts.Length >= 1 && outParts.All(x => x == "QUAL-OUT") && errParts.All(x => x == "QUAL-ERR")
                    && exitParts.All(x => x == childExit.ToString(System.Globalization.CultureInfo.InvariantCulture)) && suiteParts.Length == exitParts.Length;
                var same = on.Wrapper == offRun.Wrapper && on.Wrapper == 1 && on.Suites == offRun.Suites && on.StdOut == offRun.StdOut && on.StdErr == offRun.StdErr
                    && on.Exits == offRun.Exits && on.Payload == offRun.Payload && on.Seen >= 1 && offRun.Seen == 0 && bytesOk;
                rows.Check(same, "capture-identity-exit-" + childExit, "on=" + on + " off=" + offRun + " bytesOk=" + bytesOk);
            }
        }
        finally
        {
            QualificationTiming.Reset();
            Cleanup(root);
        }
        rows.ShouldAllPass(2);
    }

    private sealed record CaptureRun(int Wrapper, string Suites, string StdOut, string StdErr, string Exits, int Seen, string Payload);

    // Get-QualificationCapturePayload: every *-tests.log under the run, without its C487_INVOCATION first line.
    private static string[] Payloads(string logRoot) =>
        Directory.GetFiles(logRoot, "*-tests.log", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(path =>
        {
            var lines = File.ReadAllText(path).Split('\n');
            return lines.Length > 0 && lines[0].StartsWith("C487_INVOCATION=", StringComparison.Ordinal) ? string.Join("\n", lines.Skip(1)) : string.Join("\n", lines);
        }).ToArray();

    // ---- F2: release-cut seals the timing root --------------------------------------------------------------------

    // Replaying a sealed blank timingRoot through the release cut keeps the seal; an explicit root is sealed; an absent one
    // defaults for a new attempt; another explicit root against a sealed attempt conflicts. Subject: ReleaseCut.Run (the
    // body of scripts/release-cut.ps1 until unit 15 of the 2026-11-22 plan) and the selection attempt it seals
    // (ReleaseSelectionAttempt.Create), in process on a real candidate checkout with its bare origin (ReleaseCutWorld.Real);
    // the rc run is a recorded green stand-in and nothing publishes (SkipPublish).
    [Test]
    [Category("Integration")]
    [ParallelLimiter<ProcessSpawnLimit>]
    [Timeout(600_000)]
    public void Release_cut_seals_the_timing_root(CancellationToken cancellationToken)
    {
        var rows = new NightlyCaseRows();
        using var world = ReleaseCutWorld.Real("qtiming-cut");
        var candidate = ReleaseGateCredit.Candidate(ReleaseCutWorld.Ref, world.Sha);
        var seed = ReleaseSelectionAttempt.Create(new ReleaseSelectionRequest
        {
            RepositoryRoot = world.Checkout, Repository = "michal-ciechan/Antiphon", ReleaseRoot = world.Release, CandidateSha = world.Sha,
            CandidateId = candidate.CandidateId, CandidateRef = candidate.Ref, Profile = "rc", RunId = "blank-replay", SelectionMode = "Full", Attempt = "1",
            BaselineSha = "", BaselineReceiptPath = "", QualificationPath = "", TimingRoot = "", TrainManifestPath = "", ReleaseIntentPath = "",
        });
        var blank = world.Cut(o =>
        {
            o.RunId = "blank-replay";
            o.TimingRoot = "";
            o.SkipPublish = true;
        });
        var sealedText = File.ReadAllText(seed.SelectionAttemptPath);
        rows.Check(NightlyPaths.FileSha256(seed.SelectionAttemptPath) == seed.SelectionAttemptDigest && sealedText.Contains("\"timingRoot\":\"\"", StringComparison.Ordinal)
            && blank.ExitCode == 0 && world.Runs[^1].TimingRoot == "", "blank-sealed-replay-preserves-attempt", "refusal=" + blank.Refusal + " timing=" + world.Runs.LastOrDefault()?.TimingRoot);

        var attempts = Path.Combine(world.CandidateRoot, "attempts");
        var explicitTiming = Path.Combine(world.Release, "explicit-timing");
        var explicitCut = world.Cut(o =>
        {
            o.RunId = "explicit-run";
            o.TimingRoot = explicitTiming;
            o.SkipPublish = true;
        });
        var explicitSealed = Sealed(ReleaseGateFixture.ReadObject(Path.Combine(attempts, "explicit-run", "selection-attempt.json")), "timingRoot");
        rows.Check(explicitCut.ExitCode == 0 && explicitSealed == explicitTiming && world.Runs[^1].TimingRoot == explicitTiming, "explicit-timing-root-is-sealed",
            "refusal=" + explicitCut.Refusal + " sealed=" + explicitSealed);

        var absentCut = world.Cut(o =>
        {
            o.RunId = "absent-run";
            o.TimingRoot = "";
            o.SkipPublish = true;
        });
        var absentExpected = NightlyPaths.TimingRoot("", Path.Combine(world.CandidateRoot, "logs"), "absent-run");
        var absentSealed = Sealed(ReleaseGateFixture.ReadObject(Path.Combine(attempts, "absent-run", "selection-attempt.json")), "timingRoot");
        rows.Check(absentCut.ExitCode == 0 && absentSealed == absentExpected && world.Runs[^1].TimingRoot == absentExpected, "absent-timing-root-defaults-for-new-attempt",
            "refusal=" + absentCut.Refusal + " sealed=" + absentSealed);

        var runs = world.Runs.Count;
        var conflict = world.Cut(o =>
        {
            o.RunId = "explicit-run";
            o.TimingRoot = Path.Combine(world.Release, "another-timing");
            o.SkipPublish = true;
        });
        rows.Check(conflict.ExitCode == 3 && conflict.Refusal == "selection-attempt-conflict" && world.Runs.Count == runs
            && Sealed(ReleaseGateFixture.ReadObject(Path.Combine(attempts, "explicit-run", "selection-attempt.json")), "timingRoot") == explicitTiming,
            "another-explicit-root-conflicts-with-the-seal", "refusal=" + conflict.Refusal);
        rows.ShouldAllPass(4);

        static string Sealed(System.Text.Json.Nodes.JsonObject document, string name) => ReleaseGateFixture.Str(document[name]);
    }
}
