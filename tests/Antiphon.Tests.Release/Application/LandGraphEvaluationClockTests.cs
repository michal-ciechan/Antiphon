using System.Diagnostics;
using System.Text.RegularExpressions;
using Antiphon.LandGraphAudit;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class LandGraphEvaluationTests
{
    // A busy pool can start the timer callback after the worker returns.
    private sealed class LateTimerClock : FakeTimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime + TimeSpan.FromSeconds(1), period);
    }

    [Test]
    public void C2897_LateTimerCannotApproveOverduePass()
    {
        var time = new LateTimerClock();
        var output = new StringWriter();
        var budget = TimeSpan.FromSeconds(10);
        var timeouts = 0;
        var code = AuditPhases.Run("Antiphon.sln", output, new WallClock(timeProvider: time), budget, budget,
            () => { time.Advance(budget); return 0; },
            () => { time.Advance(budget); return 0; },
            () => { time.Advance(TimeSpan.FromMilliseconds(10_400)); return 0; },
            () => timeouts++);

        code.ShouldBe(2, output.ToString());
        timeouts.ShouldBe(1);
        ApprovedLines(output).ShouldBe(0);
        output.ToString().ShouldContain("could not evaluate (time), graph not judged: evaluating Antiphon.sln pass 2 exceeded 10 s (elapsed 10.4 s)");
    }

    [Test]
    public void C2897_SupervisorTimeoutDiscardsLateApproval()
    {
        var second = TimeSpan.FromSeconds(1);
        var completed = RunTimedPhases(second, second, second);
        completed.Text.ShouldContain("approved");
        LandGraphAuditGate.TimedOutOutput(completed.Text, 1000).ShouldBe(
            "could not evaluate (time), graph not judged: evaluating Antiphon.sln exceeded 1 s");

        var late = RunTimedPhases(second, second, TimeSpan.FromSeconds(12));
        LandGraphAuditGate.TimedOutOutput(late.Text, 1000).Trim().ShouldBe(
            "could not evaluate (time), graph not judged: evaluating Antiphon.sln pass 2 exceeded 10 s (elapsed 12.0 s)");
    }

    [Test]
    public void PerPassClocksApproveWhenEachPassUsesItsWholeBudget()
    {
        var clock = new ManualPhaseClock();
        var output = new StringWriter();
        var pass = TimeSpan.FromSeconds(10);
        var timeouts = 0;
        var copy = TimeSpan.FromSeconds(5);
        var code = AuditPhases.Run("Antiphon.sln", output, clock, pass, copy,
            () => { clock.Advance(pass); return 0; },
            () => { clock.Advance(copy); return 0; },
            () => { clock.Advance(pass); return 0; },
            () => timeouts++);
        code.ShouldBe(0);
        timeouts.ShouldBe(0);
        ApprovedLines(output).ShouldBe(1);
        output.ToString().ShouldContain("pass 2 elapsed 10.0 s of 10 s");
    }

    [Test]
    public void Pass1TimeoutExits2AndNamesThePass()
    {
        var observed = RunTimedPhases(pass1: TimeSpan.FromSeconds(11), copy: TimeSpan.FromSeconds(1), pass2: TimeSpan.FromSeconds(1));
        observed.Code.ShouldBe(2);
        observed.Text.ShouldContain("could not evaluate (time), graph not judged: evaluating Antiphon.sln pass 1 exceeded 10 s", Case.Sensitive);
        observed.Text.ShouldNotContain("approved", Case.Sensitive);
        observed.Text.ShouldNotContain("pass 2", Case.Sensitive);
        observed.Timeouts.ShouldBe(1);
        observed.Pass2Ran.ShouldBeFalse();
    }

    // CARD-2498: the refusal states how long the phase ran and its budget, so a loaded-host timeout reads as a measurement.
    [Test]
    public void PhaseTimeoutStatesElapsedAndBudget()
    {
        var observed = RunTimedPhases(pass1: TimeSpan.FromMilliseconds(11_400), copy: TimeSpan.FromSeconds(1), pass2: TimeSpan.FromSeconds(1));
        observed.Code.ShouldBe(2);
        observed.Text.Trim().ShouldBe("could not evaluate (time), graph not judged: evaluating Antiphon.sln pass 1 exceeded 10 s (elapsed 11.4 s)");
        observed.Text.ShouldNotContain("approved", Case.Sensitive);
    }

    // CARD-2498: an approved run records each phase's elapsed time against its budget (the Windows pass floor is
    // provisional until such a duration is recorded), and the timing lines never replace the single approval.
    [Test]
    public void ApprovedRunStatesEachPhaseElapsedAndBudget()
    {
        var clock = new ManualPhaseClock();
        var output = new StringWriter();
        var code = AuditPhases.Run("Antiphon.sln", output, clock, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5),
            () => { clock.Advance(TimeSpan.FromMilliseconds(7_260)); return 0; },
            () => { clock.Advance(TimeSpan.FromSeconds(3)); return 0; },
            () => { clock.Advance(TimeSpan.FromMilliseconds(8_040)); return 0; });
        code.ShouldBe(0, output.ToString());
        var lines = output.ToString().Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).ToArray();
        lines.ShouldBe([
            "timing: Antiphon.sln pass 1 elapsed 7.3 s of 10 s",
            "timing: Antiphon.sln copy elapsed 3.0 s of 5 s",
            "timing: Antiphon.sln pass 2 elapsed 8.0 s of 10 s",
            "approved",
        ]);
    }

    // CARD-2498: on the production clock the stated elapsed time is the wait itself, not a constant or the budget text.
    [Test]
    public async Task WallClockTimeoutStatesTheMeasuredWait()
    {
        var time = new FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new StringWriter();
        var clock = new WallClock(() => release.TrySetResult(), time);
        var result = Task.Run(() => PhaseClock.Bound(clock, TimeSpan.FromSeconds(10), "Antiphon.sln", "pass 1",
            () =>
            {
                entered.SetResult();
                release.Task.GetAwaiter().GetResult();
                finished.SetResult();
                return 0;
            }, output));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            finished.Task.IsCompleted.ShouldBeFalse();
            time.Advance(TimeSpan.FromSeconds(11));
            (await result.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(2);
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
            output.ToString().Trim().ShouldBe("could not evaluate (time), graph not judged: evaluating Antiphon.sln pass 1 exceeded 10 s (elapsed 11.0 s)");
        }
        finally
        {
            release.TrySetResult();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public void Pass2TimeoutExits2NamesThePassAndRemovesCanary()
    {
        var observed = RunTimedPhases(pass1: TimeSpan.FromSeconds(1), copy: TimeSpan.FromSeconds(1), pass2: TimeSpan.FromSeconds(11));
        observed.Code.ShouldBe(2);
        observed.Text.ShouldContain("could not evaluate (time), graph not judged: evaluating Antiphon.sln pass 2 exceeded 10 s", Case.Sensitive);
        observed.Text.ShouldNotContain("approved", Case.Sensitive);
        observed.Timeouts.ShouldBe(1);
        observed.Pass2Ran.ShouldBeTrue();
    }

    [Test]
    public void CopyTimeoutExits2NamesTheCopyAndRemovesCanary()
    {
        var copyBudget = EvaluationBudget.CopyTimeout;
        var observed = RunTimedPhases(TimeSpan.FromSeconds(1), copyBudget + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), copyBudget);
        observed.Code.ShouldBe(2);
        observed.Text.ShouldContain($"could not evaluate (time), graph not judged: evaluating Antiphon.sln copy exceeded {copyBudget.TotalSeconds:0} s", Case.Sensitive);
        observed.Text.ShouldNotContain("approved", Case.Sensitive);
        observed.Timeouts.ShouldBe(1);
        observed.Pass2Ran.ShouldBeFalse();
    }

    // CARD-1991: an unchanged graph still evaluates after a copy at the prior 8 s deadline.
    [Test]
    public void UnchangedDigestEightSecondCopyStaysApproved()
    {
        var clock = new ManualPhaseClock();
        var output = new StringWriter();
        var timeouts = 0;
        var pass2Ran = false;
        var code = AuditPhases.Run("Antiphon.sln", output, clock, TimeSpan.FromSeconds(45), EvaluationBudget.CopyTimeout,
            () => { clock.Advance(TimeSpan.FromSeconds(1)); return 0; },
            () => { clock.Advance(TimeSpan.FromSeconds(8)); return 0; },
            () => { pass2Ran = true; clock.Advance(TimeSpan.FromSeconds(1)); return 0; },
            () => timeouts++);
        code.ShouldBe(0, output.ToString());
        timeouts.ShouldBe(0);
        pass2Ran.ShouldBeTrue(output.ToString());
        ApprovedLines(output).ShouldBe(1);
        output.ToString().ShouldNotContain("exceeded", Case.Sensitive);
    }

    [Test]
    public void LoadedCanaryCopyCanCompleteBeforeTheProductionDeadline()
    {
        var observed = RunTimedPhases(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(1),
            EvaluationBudget.CopyTimeout);
        observed.Code.ShouldBe(0, observed.Text);
        observed.Pass2Ran.ShouldBeTrue();
        observed.Timeouts.ShouldBe(0);
        observed.Text.ShouldContain("approved", Case.Sensitive);
    }

    [Test]
    [Timeout(180_000)]
    public async Task RealGraphChangeStillRefusesCheck()
    {
        await using var repo = await UpdatedScriptRepoAsync(new() { ["App/App.csproj"] = SdkProject("") });
        await File.AppendAllTextAsync(repo.Full("App/App.csproj"), "<!-- CARD-1991 -->\n");
        await AuditRepo.GitAsync(repo.Root, "add", "App/App.csproj");
        await AuditRepo.GitAsync(repo.Root, "-c", "user.name=c1991", "-c", "user.email=c1991@antiphon.test", "commit", "-qm", "change the project");
        var check = await RunScriptAsync(repo.Root, "-Check");
        check.ExitCode.ShouldBe(1, check.Text);
        check.Text.ShouldContain("manifest does not match the selected graph", Case.Sensitive);
        check.Text.ShouldNotContain("approved", Case.Sensitive);
    }

    [Test]
    public void RefusingEvaluatorIsNotApproved()
    {
        var clock = new ManualPhaseClock();
        var output = new StringWriter();
        var timeouts = 0;
        var code = AuditPhases.Run("Antiphon.sln", output, clock, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10),
            () => 1, () => 0, () => 0, () => timeouts++);
        code.ShouldBe(1);
        timeouts.ShouldBe(0);
        output.ToString().ShouldNotContain("approved", Case.Sensitive);
    }

    [Test]
    [Arguments("--witness-clocks")]
    [Arguments("--pass-budget-ms")]
    [Arguments("--copy-budget-ms")]
    [Arguments("--hold-pass1-ms")]
    [Arguments("--hold-copy-ms")]
    [Arguments("--hold-pass2-ms")]
    [Arguments("--touch-canary")]
    [Timeout(60_000)]
    public async Task RemovedWitnessArgumentsCannotApprove(string flag)
    {
        var dll = ToolDll();
        File.Exists(dll).ShouldBeTrue(dll);
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(dll);
        psi.ArgumentList.Add(flag);
        using var process = Process.Start(psi)!;
        var text = await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.ShouldBe(2, flag + ": " + text);
        text.ShouldContain("unknown or incomplete argument", Case.Sensitive);
        text.ShouldNotContain("approved", Case.Sensitive);
    }

    [Test]
    public async Task ProductionSurfaceHasNoWitnessClock()
    {
        var root = RepoRoot();
        var files = Directory.GetFiles(Path.Combine(root, "tools", "Antiphon.LandGraphAudit"), "*.cs")
            .Concat(Directory.GetFiles(Path.Combine(root, "tools", "Antiphon.LandGraphAudit.Core"), "*.cs"))
            // The land-graph commands that resolve and run the tool (the former audit-land-verification-graph.ps1 and the
            // land refresh) carry no witness clock either.
            .Append(Path.Combine(root, "scripts", "lib", "Antiphon.Nightly", "LandGraphAuditRun.cs"))
            .Append(Path.Combine(root, "scripts", "lib", "Antiphon.Nightly", "LandGraphLandRefresh.cs"))
            .Append(Path.Combine(root, "scripts", "lib", "Antiphon.Nightly", "LandAuditTool.cs"));
        foreach (var file in files)
        {
            var text = await File.ReadAllTextAsync(file);
            text.ShouldNotContain("WitnessClock", Case.Sensitive, file);
            text.ShouldNotContain("witness-clocks", Case.Sensitive, file);
            text.ShouldNotContain("--touch-canary", Case.Sensitive, file);
            text.ShouldNotContain("--pass-budget-ms", Case.Sensitive, file);
            text.ShouldNotContain("--copy-budget-ms", Case.Sensitive, file);
            text.ShouldNotContain("--hold-pass1-ms", Case.Sensitive, file);
            text.ShouldNotContain("--hold-copy-ms", Case.Sensitive, file);
            text.ShouldNotContain("--hold-pass2-ms", Case.Sensitive, file);
        }

        var names = new SortedSet<string>(StringComparer.Ordinal);
        var pattern = new Regex(@"GetEnvironmentVariable\(\s*""([^""]+)""\s*\)", RegexOptions.CultureInvariant);
        foreach (var file in Directory.GetFiles(Path.Combine(root, "tools", "Antiphon.LandGraphAudit"), "*.cs"))
        {
            foreach (Match match in pattern.Matches(await File.ReadAllTextAsync(file)))
                names.Add(match.Groups[1].Value);
        }

        names.Count.ShouldBe(1);
        names.Single().ShouldBe("NUGET_PACKAGES");
    }

    [Test]
    public void ClockThatSkipsWorkCannotApprove()
    {
        var output = new StringWriter();
        var code = PhaseClock.Bound(new SkippingClock(), TimeSpan.FromSeconds(1), "Antiphon.sln", "pass 1", () => 0, output);
        code.ShouldBe(PhaseClock.Refusal);
        output.ToString().ShouldNotContain("approved", Case.Sensitive);
    }

    [Test]
    public void ProductionWallClockApprovesOnlyFinishedWork()
    {
        var finished = new WallClock();
        var ran = 0;
        finished.TryComplete(TimeSpan.FromSeconds(2), () => ran++).ShouldBeTrue();
        ran.ShouldBe(1);

        var output = new StringWriter();
        var approved = PhaseClock.Bound(new WallClock(), TimeSpan.FromSeconds(2), "Antiphon.sln", "pass 1", () => 0, output);
        approved.ShouldBe(0);
        ApprovedLines(output).ShouldBe(0);
    }

    private static int ApprovedLines(StringWriter output) =>
        output.ToString().Split('\n').Count(line => line.Trim() == "approved");

    private static PhaseOutcome RunTimedPhases(TimeSpan pass1, TimeSpan copy, TimeSpan pass2, TimeSpan? copyBudget = null)
    {
        var clock = new ManualPhaseClock();
        var output = new StringWriter();
        var budget = TimeSpan.FromSeconds(10);
        var timeouts = 0;
        var pass2Ran = false;
        var code = AuditPhases.Run("Antiphon.sln", output, clock, budget, copyBudget ?? budget,
            () => { clock.Advance(pass1); return 0; },
            () => { clock.Advance(copy); return 0; },
            () => { pass2Ran = true; clock.Advance(pass2); return 0; },
            () => timeouts++);
        return new PhaseOutcome(code, output.ToString(), timeouts, pass2Ran);
    }

    private readonly record struct PhaseOutcome(int Code, string Text, int Timeouts, bool Pass2Ran);

    /// <summary>Reports completion without running the work. Approval must stay refused.</summary>
    private sealed class SkippingClock : IPhaseClock
    {
        public bool TryComplete(TimeSpan budget, Action work) => true;

        public TimeSpan Elapsed => TimeSpan.Zero;
    }

    /// <summary>Elapsed time moves only when the fake evaluator advances it. This clock cannot approve.</summary>
    private sealed class ManualPhaseClock : IPhaseClock
    {
        private TimeSpan _elapsed;

        public void Advance(TimeSpan by) => _elapsed += by;

        public TimeSpan Elapsed => _elapsed;

        public bool TryComplete(TimeSpan budget, Action work)
        {
            var start = _elapsed;
            work();
            return _elapsed - start <= budget;
        }
    }
}
