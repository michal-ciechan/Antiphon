using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.TestSupport;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

// CARD-1609. Production volume deletion stays off until the operator names this
// operation. The token is enabled-<operation id>, so a leftover shell value from
// an earlier rollout cannot authorize a new one. Resume repeats the same id.
[Timeout(600_000)]
[Category("Unit")]
public sealed class VolumeRetirementApplyGateTests
{
    private const string EnabledTypo = "enabled";
    private const string WrongOperation = "c100800000000000000000000000000000099";

    [Test]
    public void Apply_gate_is_checked_before_every_volume_removal()
    {
        var remote = Read("scripts/c590-remote.sh");
        Count(remote, "docker volume rm --").ShouldBe(1,
            "apply-gate: retirement has one volume-rm statement, and it takes the -- form");
        var recycle = Function(remote, "c1008_recycle");
        const string earlyGate = """
            if [ "${C1008_DRY_RUN:-0}" != 1 ]; then
                c1609_apply_gate
            fi
        """;
        recycle.ShouldContain(SourceLines(earlyGate), Case.Sensitive,
            "apply-gate: a non-dry-run entry calls the gate once, immediately after context validation");
        Count(recycle, "c1609_apply_gate").ShouldBe(1,
            "apply-gate: c1008_recycle has one gate call, so a later copy cannot authorize deletion");
        var gate = recycle.IndexOf("c1609_apply_gate", StringComparison.Ordinal);
        var removal = recycle.IndexOf("docker volume rm --", StringComparison.Ordinal);
        var stop = recycle.IndexOf("docker stop --time", StringComparison.Ordinal);
        var containerRm = recycle.IndexOf("docker rm --", StringComparison.Ordinal);
        var lockCall = recycle.IndexOf("\n        c1008_lock\n", StringComparison.Ordinal);
        var previewUse = recycle.IndexOf("c1609_require_ready_preview", StringComparison.Ordinal);
        var protectedCall = recycle.IndexOf("c1609_refuse_protected_targets", StringComparison.Ordinal);
        (gate >= 0 && protectedCall > gate && lockCall > protectedCall && stop > gate &&
            containerRm > gate && previewUse > gate && removal > gate).ShouldBeTrue(
            "apply-gate: the gate and the protected-name refusal precede the lock, preview consume, stop, rm, and volume rm");
        var gateBody = Function(remote, "c1609_apply_gate");
        gateBody.ShouldContain("write_result false 'apply-gate-off' 2", Case.Sensitive);
        gateBody.ShouldContain("enabled-${C1008_OPERATION}", Case.Sensitive);
        gateBody.ShouldNotContain("c1008_refuse", Case.Sensitive);
        gateBody.ShouldNotContain("docker volume rm", Case.Sensitive);

        Function(remote, "case_retire_temp_runner").ShouldContain("c1008_recycle \"$TEMP_PROJECT\"", Case.Sensitive);
        Function(remote, "case_deploy_parent").ShouldContain("c1008_recycle \"$HOST_PROJECT\"", Case.Sensitive);
        remote.ShouldContain("retire-temp-runner) case_retire_temp_runner", Case.Sensitive);
        // Dry-run skips the gate with the C1008_DRY_RUN guard. Resume and manual are
        // modes of the same function, so they reach the same statement.
        remote.ShouldContain("deploy-parent) c1008_recycle \"$HOST_PROJECT\"", Case.Sensitive);
        remote.ShouldContain("retire-temp-runner)", Case.Sensitive);

        // c590 leftovers remove only ^c590[0-9a-f]{12}_ volumes. That statement is not
        // the retirement apply loop and stays outside the gate.
        var leftovers = Function(remote, "retire_c590_leftovers");
        leftovers.ShouldContain("docker volume rm ", Case.Sensitive);
        leftovers.ShouldNotContain("docker volume rm --", Case.Sensitive);
        leftovers.ShouldNotContain("c1609_apply_gate", Case.Sensitive);

        var bridge = Read("scripts/lib/Antiphon.Nightly/C590Bridge.cs");
        bridge.ShouldContain("^enabled-c1008[0-9a-f]{32}$", Case.Sensitive);
        bridge.ShouldContain("\"export ANTIPHON_VOLUME_RETIREMENT_APPLY='\" + applyGate + \"'\"", Case.Sensitive);
        Read("scripts/lib/Antiphon.Nightly/Server2RollingDeploy.cs").ShouldContain("InvokeHostCase(\"retire-temp-runner\"", Case.Sensitive);
        // Unit 67: the public manual entry is RetireRunnerVolumes (scripts/c1609-manual.ps1 before); it hands the same case to the verifier.
        Read("scripts/lib/Antiphon.Nightly/RetireRunnerVolumes.cs").ShouldContain("_world.Verify(\"retire-temp-runner\", manifestPath)", Case.Sensitive);

        var runbook = Read("docs/docker-stack.md");
        var upgrade = runbook.Split('\n').Single(line => line.StartsWith("| 6. Upgrade old |", StringComparison.Ordinal));
        foreach (var pin in new[]
                 {
                     "C1008_RECYCLE skipped=redeploy-old reason=not-requested", "--recycle-volumes",
                     "apply-gate-off", "before any stop, remove, journal write, or preview consume"
                 })
            upgrade.ShouldContain(pin, Case.Sensitive, "apply-gate: gate 6 " + pin);
        var gateRow = runbook.Split('\n').Single(line => line.StartsWith("| 9. Retire temp |", StringComparison.Ordinal));
        var preview = gateRow.IndexOf("--phase retire-temp --dry-run", StringComparison.Ordinal);
        var enabled = gateRow.IndexOf("--retirement-proof <operation-id>", StringComparison.Ordinal);
        (preview >= 0 && enabled > preview).ShouldBeTrue("apply-gate: gate 9 previews before the enabled second rollout");
        foreach (var pin in new[]
                 {
                     "Apply is off by default", "including already-absent cleanup", "apply-gate-off",
                     "ANTIPHON_VOLUME_RETIREMENT_APPLY", "enabled-<operation-id>", "exit 2",
                     "expires after 900 s", "within 15 minutes"
                 })
            gateRow.ShouldContain(pin, Case.Sensitive, "apply-gate: " + pin);
    }

    [Test]
    public void Apply_gate_crlf_copy_of_the_expected_block_matches_the_lf_script()
    {
        var remote = Read("scripts/c590-remote.sh");
        var recycle = Function(remote, "c1008_recycle");
        const string expected = """
            if [ "${C1008_DRY_RUN:-0}" != 1 ]; then
                c1609_apply_gate
            fi
        """;
        // A Windows checkout of this file embeds CR in the raw literal. The
        // production assertion normalises those bytes before comparing them
        // with the LF script.
        var crlf = CrlfCopy(expected);
        crlf.Contains('\r').ShouldBeTrue("the Windows checkout embeds CR in this raw literal");
        recycle.Contains(crlf, StringComparison.Ordinal).ShouldBeFalse(
            "the CRLF copy is not present in the LF script until newlines are normalised");
        recycle.ShouldContain(SourceLines(crlf), Case.Sensitive,
            "apply-gate: a CRLF copy of the expected block matches the LF script");
    }

    [Test]
    public void Crlf_copy_of_an_already_crlf_literal_matches_the_lf_copy()
    {
        // On a Windows checkout the raw literal is already CRLF. Its CRLF copy must
        // be the same as an LF checkout's, not CR CR LF (one blank line per line).
        const string lf = "    if [ \"${C1008_DRY_RUN:-0}\" != 1 ]; then\n        c1609_apply_gate\n    fi";
        var windows = lf.Replace("\n", "\r\n", StringComparison.Ordinal);
        CrlfCopy(windows).ShouldBe(CrlfCopy(lf), "a CRLF literal gives the same CRLF copy as an LF literal");
        CrlfCopy(windows).ShouldNotContain("\r\r", Case.Sensitive);
        SourceLines(CrlfCopy(windows)).ShouldBe(lf, "the CRLF copy normalises back to the LF block");
        SourceLines("a\rb\r\nc\n").ShouldBe("a\nb\nc\n", "a lone CR and a CRLF each become one LF");
        var recycle = Function(Read("scripts/c590-remote.sh"), "c1008_recycle");
        recycle.ShouldContain(SourceLines(CrlfCopy(windows)), Case.Sensitive);
        recycle.ShouldNotContain(SourceLines(CrlfCopy(windows.Replace("!= 1", "= 1", StringComparison.Ordinal))), Case.Sensitive,
            "a different block still does not match after normalisation");
    }

    [Test]
    public void Multiline_raw_source_needles_are_newline_normalised()
    {
        var root = Path.Combine(DockerStackDocuments.RepoRoot, "tests");
        var failures = new List<string>();
        foreach (var path in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            if (path.Contains($"{Path.DirectorySeparatorChar}bin", StringComparison.Ordinal) ||
                path.Contains($"{Path.DirectorySeparatorChar}obj", StringComparison.Ordinal))
                continue;
            var text = File.ReadAllText(path);
            foreach (Match match in MultilineRawNeedle.Matches(text))
            {
                if (!match.Groups["body"].Value.Contains('\n'))
                    continue;
                var name = match.Groups["name"].Value;
                var tailStart = match.Index + match.Length;
                var after = text.Substring(tailStart, Math.Min(800, text.Length - tailStart));
                if (!Regex.IsMatch(after, @"\b(?:ShouldContain|Contains|IndexOf)\(\s*" + Regex.Escape(name) + @"\b"))
                    continue;
                var normalised = after.Contains("SourceLines(" + name, StringComparison.Ordinal)
                    || after.Contains(name + ".Replace(", StringComparison.Ordinal);
                if (!normalised)
                    failures.Add(Path.GetRelativePath(root, path) + ":" + name);
            }
        }

        failures.ShouldBeEmpty("a multi-line raw literal compared as a source needle must normalise newlines");
    }

    [Test]
    [NativeLinuxOnly("CARD-1050: C1008 host contracts require native Linux (bash, flock and POSIX filesystem semantics); Windows PowerShell wrapper contracts run separately.")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Scripted_apply_refuses_until_the_operation_token_matches()
    {
        C1008HostFixture.RequireNativeLinux();
        var readyPreviews = 0;
        async Task PreparePreview(C1008HostFixture fixture)
        {
            await Preview(fixture);
            readyPreviews++;
        }

        using (var host = new C1008HostFixture())
        {
            var blocked = await host.Run("deploy-parent", "C1609_FIXTURE_APPLY_GATE=off");
            blocked.Exit.ShouldBe(2, "apply-gate: host apply is off; " + blocked.Output);
            blocked.Output.ShouldContain("DIAGNOSIS=apply-gate-off", Case.Sensitive);
            AssertNoVolumeRemoval(host, "host apply off");
            AssertNoContainerStop(host, "host apply off");
            File.Exists(Journal(host)).ShouldBeFalse("apply-gate: host apply off writes no recycle journal");
            Directory.Exists(Path.Combine(host.Root, "server", "recycle"))
                .ShouldBeFalse("apply-gate: host apply off writes no journal directory");
        }

        using var temp = new C1008HostFixture(main: false);
        await PreparePreview(temp);
        temp.ReloadDocker();
        var receipt = ReadyReceipt(temp);
        var before = await File.ReadAllBytesAsync(receipt);
        foreach (var token in new[] { null, EnabledTypo, "1", "true", "enabled-" + WrongOperation })
        {
            await RefuseTemp(temp, token);
            (await File.ReadAllBytesAsync(receipt)).ShouldBe(before,
                "apply-gate: a refused token leaves the shared Ready receipt intact");
        }

        var applied = await temp.Run("retire-temp-runner", EnabledToken);
        applied.Exit.ShouldBe(0, "apply-gate: the matching operation token deletes; " + applied.Output);
        CountRemoved(temp).ShouldBe(4, "apply-gate: the matching token deletes the four temp volumes");
        readyPreviews.ShouldBe(1, "apply-gate: all scripted temp attempts reuse one real Ready preview");
    }

    [Test]
    [NativeLinuxOnly("CARD-1050: C1008 host contracts require native Linux (bash, flock and POSIX filesystem semantics); Windows PowerShell wrapper contracts run separately.")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Resume_refuses_until_the_operation_token_matches()
    {
        C1008HostFixture.RequireNativeLinux();
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        // Consume the Ready preview, then stop before any volume removal. The
        // temp fixture has no containers, so that stop loop records an empty
        // removal without calling docker stop. Gate-off resume must leave this
        // journal unchanged and add no stop. The matching token then deletes
        // the four volumes.
        var interrupted = await fixture.Run("retire-temp-runner", EnabledToken, sourceTransform: CutAfterPreviewConsume);
        interrupted.Exit.ShouldBe(2, "apply-gate: the journal cut still fails closed; " + interrupted.Output);
        interrupted.Output.ShouldContain("DIAGNOSIS=setup-cut", Case.Sensitive);
        AssertNoVolumeRemoval(fixture, "resume setup");
        AssertNoContainerStop(fixture, "resume setup");
        fixture.ReloadDocker();
        var journalBefore = await File.ReadAllBytesAsync(Journal(fixture));
        var traceBefore = fixture.Trace.Length;

        var blocked = await fixture.Run("retire-temp-runner", "C1008_RESUME=1\nC1609_FIXTURE_APPLY_GATE=off");
        blocked.Exit.ShouldBe(2, "apply-gate: resume is off; " + blocked.Output);
        blocked.Output.ShouldContain("DIAGNOSIS=apply-gate-off", Case.Sensitive);
        AssertNoVolumeRemoval(fixture, "resume off");
        AssertNoNewContainerStop(fixture, traceBefore, "resume off");
        (await File.ReadAllBytesAsync(Journal(fixture))).ShouldBe(journalBefore,
            "apply-gate: resume off does not rewrite the journal");
        fixture.ReloadDocker();

        var resumed = await fixture.Run("retire-temp-runner", "C1008_RESUME=1\n" + EnabledToken);
        resumed.Exit.ShouldBe(0, "apply-gate: resume with the same operation token finishes; " + resumed.Output);
        CountRemoved(fixture).ShouldBe(4, "apply-gate: resume deletes the four temp volumes once");
    }

    [Test]
    [NativeLinuxOnly("CARD-1050: C1008 host contracts require native Linux (bash, flock and POSIX filesystem semantics); Windows PowerShell wrapper contracts run separately.")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Manual_apply_refuses_until_the_operation_token_matches()
    {
        C1008HostFixture.RequireNativeLinux();
        using var fixture = new C1008HostFixture(main: false);
        var context = await ManualApplyContext(fixture);
        var receipt = ReadyReceipt(fixture);
        var before = await File.ReadAllBytesAsync(receipt);
        var blocked = await fixture.Run("retire-temp-runner", context + "\nC1609_FIXTURE_APPLY_GATE=off");
        blocked.Exit.ShouldBe(2, "apply-gate: manual apply is off; " + blocked.Output);
        blocked.Output.ShouldContain("DIAGNOSIS=apply-gate-off", Case.Sensitive);
        AssertNoVolumeRemoval(fixture, "manual off");
        AssertNoContainerStop(fixture, "manual off");
        File.Exists(Journal(fixture)).ShouldBeFalse("apply-gate: manual apply off writes no journal");
        (await File.ReadAllBytesAsync(receipt)).ShouldBe(before,
            "apply-gate: manual apply off leaves the Ready receipt intact");

        fixture.ReloadDocker();
        var applied = await fixture.Run("retire-temp-runner", context + "\n" + EnabledToken);
        applied.Exit.ShouldBe(0, "apply-gate: manual apply with the operation token deletes; " + applied.Output);
        CountRemoved(fixture).ShouldBe(4, "apply-gate: manual apply deletes the four temp volumes");
    }

    [Test]
    [NativeLinuxOnly("CARD-1050: C1008 host contracts require native Linux (bash, flock and POSIX filesystem semantics); Windows PowerShell wrapper contracts run separately.")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Refused_apply_keeps_the_ready_preview()
    {
        C1008HostFixture.RequireNativeLinux();
        using var fixture = new C1008HostFixture(main: false);
        await Preview(fixture);
        var receiptPath = ReadyReceipt(fixture);
        var before = await File.ReadAllTextAsync(receiptPath);
        var blocked = await fixture.Run("retire-temp-runner", "C1609_FIXTURE_APPLY_GATE=off");
        blocked.Exit.ShouldBe(2, "apply-gate: a refused apply stays off; " + blocked.Output);
        blocked.Output.ShouldContain("DIAGNOSIS=apply-gate-off", Case.Sensitive);
        AssertNoVolumeRemoval(fixture, "refused apply");
        AssertNoContainerStop(fixture, "refused apply");
        File.Exists(Journal(fixture)).ShouldBeFalse("apply-gate: a refused apply writes no recycle journal");
        (await File.ReadAllTextAsync(receiptPath)).ShouldBe(before,
            "apply-gate: a refused apply does not consume the Ready preview");
        var receipt = JsonNode.Parse(before)!;
        receipt["consumed"]!.GetValue<bool>().ShouldBeFalse();
        receipt["state"]!.GetValue<string>().ShouldBe("Ready");

        fixture.ReloadDocker();
        var applied = await fixture.Run("retire-temp-runner", EnabledToken);
        applied.Exit.ShouldBe(0, "apply-gate: the same Ready preview still authorizes the matching token; " + applied.Output);
        CountRemoved(fixture).ShouldBe(4, "apply-gate: the token apply deletes the four temp volumes");
    }

    [Test]
    [NativeLinuxOnly("CARD-1050: C1008 host contracts require native Linux (bash, flock and POSIX filesystem semantics); Windows PowerShell wrapper contracts run separately.")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task State_volume_named_in_the_plan_is_refused_before_delete()
    {
        C1008HostFixture.RequireNativeLinux();
        using var fixture = new C1008HostFixture();
        var run = await fixture.Run("deploy-parent", sourceTransform: source => source.Replace(
            "C1008_TARGETS=(\"${C1008_PROJECT}_work\" \"${C1008_PROJECT}_runner-tmp\" \"${C1008_PROJECT}_dind-data\")",
            "C1008_TARGETS=(\"${C1008_PROJECT}_work\" \"${C1008_PROJECT}_runner-state\" \"${C1008_PROJECT}_runner-tmp\" \"${C1008_PROJECT}_dind-data\")",
            StringComparison.Ordinal));
        run.Exit.ShouldBe(2, "apply-gate: a state volume in the plan refuses; " + run.Output);
        run.Output.ShouldContain("DIAGNOSIS=RecycleProtectedVolume", Case.Sensitive);
        AssertNoVolumeRemoval(fixture, "protected plan");
        AssertNoContainerStop(fixture, "protected plan");
        File.Exists(Journal(fixture)).ShouldBeFalse("apply-gate: a protected-name refusal writes no journal");
    }

    [Test]
    [NativeLinuxOnly("CARD-1050: C1008 host contracts require native Linux (bash, flock and POSIX filesystem semantics); Windows PowerShell wrapper contracts run separately.")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Valid_token_refuses_protected_names_and_keeps_host_state()
    {
        C1008HostFixture.RequireNativeLinux();
        using (var host = new C1008HostFixture())
        {
            var applied = await host.Run("deploy-parent", EnabledToken);
            applied.Exit.ShouldBe(0, "apply-gate: a valid token removes the host recycle volumes; " + applied.Output);
            host.Removed.ShouldBe(new[]
            {
                "antiphon-runner_work", "antiphon-runner_runner-tmp", "antiphon-runner_dind-data"
            }, "apply-gate: a valid token removes only the three host recycle volumes, in target order");
            host.ReloadDocker();
            (host.Docker["volumes"]?["antiphon-runner_runner-state"] is not null).ShouldBeTrue(
                "apply-gate: host runner-state is not a removal target");
        }

        using var refused = new C1008HostFixture();
        var blocked = await refused.Run("deploy-parent", EnabledToken, sourceTransform: AppendProtectedTargets);
        blocked.Exit.ShouldBe(2, "apply-gate: a valid token still refuses a protected name; " + blocked.Output);
        blocked.Output.ShouldContain("DIAGNOSIS=RecycleProtectedVolume", Case.Sensitive);
        blocked.Output.ShouldNotContain("DIAGNOSIS=apply-gate-off", Case.Sensitive);
        AssertNoVolumeRemoval(refused, "protected names with a valid token");
        AssertNoContainerStop(refused, "protected names with a valid token");
        File.Exists(Journal(refused)).ShouldBeFalse("apply-gate: a protected-name refusal writes no journal");
    }

    // CARD-2436 S2. Every production Postgres volume name is refused before any
    // lock, stop or delete, and the temp target builder emits none of them.
    [Test]
    [NativeLinuxOnly("CARD-1050: C1008 host contracts require native Linux (bash, flock and POSIX filesystem semantics); Windows PowerShell wrapper contracts run separately.")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Protected_targets_refuse_postgres_volumes()
    {
        C1008HostFixture.RequireNativeLinux();
        foreach (var hostile in new[] { "antiphon-server2-postgres_pgdata", "pgdata", "antiphon_pgdata" })
        {
            using var fixture = new C1008HostFixture(main: false);
            var run = await fixture.Run("retire-temp-runner", dryRun: true, sourceTransform: source => AppendTempTarget(source, hostile));
            run.Exit.ShouldBe(2, "c2436: an injected " + hostile + " target refuses; " + run.Output);
            run.Output.ShouldContain("DIAGNOSIS=RecycleProtectedVolume", Case.Sensitive, "c2436: " + hostile + " is a protected volume");
            run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker, Case.Sensitive);
            AssertNoVolumeRemoval(fixture, "protected " + hostile);
            AssertNoContainerStop(fixture, "protected " + hostile);
            File.Exists(ReadyReceipt(fixture)).ShouldBeFalse("c2436: a protected-name refusal writes no Ready receipt");
        }

        var temp = new[]
        {
            "antiphon-runner-temp_runner-state", "antiphon-runner-temp_dind-data", "antiphon-runner-temp_runner-tmp", "antiphon-runner-temp_work"
        };
        var recycle = Function(Read("scripts/c590-remote.sh"), "c1008_recycle");
        recycle.ShouldContain(
            "C1008_TARGETS=(\"${C1008_PROJECT}_runner-state\" \"${C1008_PROJECT}_dind-data\" \"${C1008_PROJECT}_runner-tmp\" \"${C1008_PROJECT}_work\")",
            Case.Sensitive, "c2436: the temp target builder is the four temp roles");
        foreach (var name in Antiphon.Nightly.PostgresSnapshot.ProductionVolumes)
            recycle.ShouldNotContain(name, Case.Sensitive, "c2436: the target builder never names " + name);

        using var clean = new C1008HostFixture(main: false);
        var preview = await clean.Run("retire-temp-runner", dryRun: true);
        preview.Exit.ShouldBe(0, "c2436: the plain temp preview is Ready; " + preview.Output);
        var names = preview.Output.Split('\n').Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith("C1008_PREVIEW remove=", StringComparison.Ordinal))
            .Select(line => line["C1008_PREVIEW remove=".Length..]).ToArray();
        names.ShouldBe(temp, "c2436: the temp destroy set is exactly the four temp volumes, in order");
        names.Intersect(Antiphon.Nightly.PostgresSnapshot.ProductionVolumes).ShouldBeEmpty("c2436: no postgres volume is a temp target");
        names.Any(name => name.Contains('/') || name.Contains("secret", StringComparison.OrdinalIgnoreCase))
            .ShouldBeFalse("c2436: a secrets path is never a target");
        preview.Output.ShouldContain("would delete: " + string.Join(' ', temp), Case.Sensitive);
        clean.Removed.ShouldBeEmpty("c2436: the preview removes nothing");
    }

    // CARD-2436 S2. ANTIPHON_VOLUME_RETIREMENT_ACCEPT_LOSS=enabled-<operation id>
    // lets an audit exit 3 (unpublished) or 4 (dirty) reach Ready with the finding
    // written on the Ready record. Apply re-audits and deletes only when the
    // fresh finding is the listed one. Any other audit exit still refuses.
    [Test]
    [NativeLinuxOnly("CARD-1050: C1008 host contracts require native Linux (bash, flock and POSIX filesystem semantics); Windows PowerShell wrapper contracts run separately.")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Accept_listed_loss_still_refuses_an_unknown_audit()
    {
        C1008HostFixture.RequireNativeLinux();
        const string unpublished = "audit check=history status=6 repo=repos/outer";
        const string dirty = "audit check=worktree status=1 repo=repos/outer";
        using (var fixture = new C1008HostFixture(main: false))
        {
            var refused = await fixture.Run("retire-temp-runner", AuditOverride(3, unpublished), dryRun: true);
            refused.Exit.ShouldBe(2, "c2436: exit 3 without the accept variable refuses; " + refused.Output);
            refused.Output.ShouldContain("DIAGNOSIS=RecycleUnpublishedWork " + unpublished, Case.Sensitive);
            refused.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker, Case.Sensitive,
                "c2436: exit 3 reaches Ready only with the accept variable");
            refused.Output.ShouldNotContain("C1609_ACCEPTED_LOSS", Case.Sensitive);
            AssertNoVolumeRemoval(fixture, "exit 3 without accept");

            var unknown = await fixture.Run("retire-temp-runner", AuditOverride(2, "audit check=unclassified status=2 repo=repos/outer") + "\n" + AcceptToken, dryRun: true);
            unknown.Exit.ShouldBe(2, "c2436: an unknown audit exit refuses even with the accept variable; " + unknown.Output);
            unknown.Output.ShouldContain("DIAGNOSIS=RecycleGitAuditUnknown", Case.Sensitive);
            unknown.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker, Case.Sensitive,
                "c2436: RecycleGitAuditUnknown never reaches Ready");
            unknown.Output.ShouldNotContain("C1609_ACCEPTED_LOSS", Case.Sensitive);
            AssertNoVolumeRemoval(fixture, "unknown audit with accept");

            var foreign = await fixture.Run("retire-temp-runner",
                AuditOverride(3, unpublished) + "\nexport ANTIPHON_VOLUME_RETIREMENT_ACCEPT_LOSS=enabled-" + WrongOperation, dryRun: true);
            foreign.Exit.ShouldBe(2, "c2436: an accept token for another operation refuses; " + foreign.Output);
            foreign.Output.ShouldContain("DIAGNOSIS=RecycleUnpublishedWork", Case.Sensitive);
            AssertNoVolumeRemoval(fixture, "foreign accept token");

            fixture.ReloadDocker();
            var ready = await fixture.Run("retire-temp-runner", AuditOverride(3, unpublished) + "\n" + AcceptToken, dryRun: true);
            ready.Exit.ShouldBe(0, "c2436: exit 3 with the accept variable reaches Ready; " + ready.Output);
            ready.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker, Case.Sensitive);
            ready.Output.ShouldContain("C1609_ACCEPTED_LOSS finding=RecycleUnpublishedWork " + unpublished, Case.Sensitive);
            ready.Output.ShouldContain("would delete: ", Case.Sensitive);
            AcceptedLoss(fixture).ShouldBe("RecycleUnpublishedWork " + unpublished, "c2436: the finding is on the Ready record");
            AssertNoVolumeRemoval(fixture, "accepted preview");
            AssertNoContainerStop(fixture, "accepted preview");

            fixture.ReloadDocker();
            var changed = await fixture.Run("retire-temp-runner", AuditOverride(4, dirty) + "\n" + AcceptToken + "\n" + EnabledToken);
            changed.Exit.ShouldBe(2, "c2436: an apply whose re-audit is not the listed finding refuses; " + changed.Output);
            changed.Output.ShouldContain("DIAGNOSIS=RecycleWorktreeDirty " + dirty, Case.Sensitive);
            changed.Output.ShouldContain("reason=accepted-loss-unlisted", Case.Sensitive, "c2436: the refusal asks for a fresh preview");
            AssertNoVolumeRemoval(fixture, "unlisted re-audit");
        }

        using (var fixture = new C1008HostFixture(main: false))
        {
            var ready = await fixture.Run("retire-temp-runner", AuditOverride(4, dirty) + "\n" + AcceptToken, dryRun: true);
            ready.Exit.ShouldBe(0, "c2436: exit 4 with the accept variable reaches Ready; " + ready.Output);
            ready.Output.ShouldContain("C1609_ACCEPTED_LOSS finding=RecycleWorktreeDirty " + dirty, Case.Sensitive);
            AcceptedLoss(fixture).ShouldBe("RecycleWorktreeDirty " + dirty);
            AssertNoVolumeRemoval(fixture, "accepted dirty preview");

            fixture.ReloadDocker();
            var noAccept = await fixture.Run("retire-temp-runner", AuditOverride(4, dirty) + "\n" + EnabledToken);
            noAccept.Exit.ShouldBe(2, "c2436: apply without the accept variable still refuses the listed finding; " + noAccept.Output);
            noAccept.Output.ShouldContain("DIAGNOSIS=RecycleWorktreeDirty " + dirty, Case.Sensitive);
            noAccept.Output.ShouldNotContain("reason=accepted-loss-unlisted", Case.Sensitive);
            AssertNoVolumeRemoval(fixture, "listed finding without accept");
        }

        using (var fixture = new C1008HostFixture(main: false))
        {
            var ready = await fixture.Run("retire-temp-runner", AuditOverride(4, dirty) + "\n" + AcceptToken, dryRun: true);
            ready.Exit.ShouldBe(0, "c2436: a fresh dirty preview reaches Ready; " + ready.Output);
            fixture.ReloadDocker();
            var applied = await fixture.Run("retire-temp-runner", AuditOverride(4, dirty) + "\n" + AcceptToken + "\n" + EnabledToken);
            applied.Exit.ShouldBe(0, "c2436: both tokens and the listed re-audit delete; " + applied.Output);
            CountRemoved(fixture).ShouldBe(4, "c2436: the accepted apply deletes the four temp volumes");
            var journal = JsonNode.Parse(await File.ReadAllTextAsync(Journal(fixture)))!;
            journal["acceptedLoss"]!.GetValue<string>().ShouldBe("RecycleWorktreeDirty " + dirty,
                "c2436: the apply journal records the accepted loss");
        }
    }

    private const string AcceptToken = "export ANTIPHON_VOLUME_RETIREMENT_ACCEPT_LOSS=\"enabled-${C1008_OPERATION}\"";

    // Fixture-only audit result: the finding line comes first, then the real
    // read-only audit runs in the current shell (its helper traps and owned-id
    // globals stay live), then the override returns the chosen exit code.
    private static string AuditOverride(int code, string finding) =>
        "eval \"$(declare -f c1008_audit_readonly | sed '1s/^c1008_audit_readonly /c2436_fixture_real_audit /')\"\n" +
        "c1008_audit_readonly() { local c2436_code=0; printf '%s\\n' " + VolumeRetirementFixture.Quote(finding) + "; " +
        "c2436_fixture_real_audit \"$@\" || c2436_code=$?; [ \"$c2436_code\" = 0 ] || return \"$c2436_code\"; return " + code + "; }";

    private static string? AcceptedLoss(C1008HostFixture fixture) =>
        JsonNode.Parse(File.ReadAllText(ReadyReceipt(fixture)))!["acceptedLoss"]?.GetValue<string>();

    private static string AppendTempTarget(string source, string name)
    {
        const string builder =
            "        C1008_TARGETS=(\"${C1008_PROJECT}_runner-state\" \"${C1008_PROJECT}_dind-data\" \"${C1008_PROJECT}_runner-tmp\" \"${C1008_PROJECT}_work\")\n";
        source.Contains(builder, StringComparison.Ordinal).ShouldBeTrue("c2436: the temp target builder is present");
        return source.Replace(builder, builder + "        C1008_TARGETS+=(" + name + ")\n", StringComparison.Ordinal);
    }

    private static string AppendProtectedTargets(string source)
    {
        const string call = "\n    c1609_refuse_protected_targets\n";
        const string appended =
            "\n    C1008_TARGETS+=(\"${HOST_PROJECT}_runner-state\" antiphon_pgdata)\n    c1609_refuse_protected_targets\n";
        var at = source.IndexOf(call, StringComparison.Ordinal);
        at.ShouldBeGreaterThanOrEqualTo(0, "apply-gate: protected-target refusal is present");
        source.IndexOf(call, at + call.Length, StringComparison.Ordinal).ShouldBe(-1,
            "apply-gate: protected-target refusal is one call");
        return source.Replace(call, appended, StringComparison.Ordinal);
    }

    [Test]
    [NativeLinuxOnly("CARD-1050: C1008 host contracts require native Linux (bash, flock and POSIX filesystem semantics); Windows PowerShell wrapper contracts run separately.")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Recheck_target_refuses_a_changed_fingerprint()
    {
        C1008HostFixture.RequireNativeLinux();
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        var unchanged = await Recheck(fixture, "");
        unchanged.Exit.ShouldBe(0, "apply-gate: an unchanged target passes recheck; " + unchanged.Output);
        var changed = await Recheck(fixture,
            "jq -cS '.volumes[\"antiphon-runner-temp_work\"].CreatedAt=\"replacement\"' \"$C1008_FIXTURE_ROOT/docker.json\" > \"$root/docker-next\"\n" +
            "mv \"$root/docker-next\" \"$C1008_FIXTURE_ROOT/docker.json\"");
        changed.Exit.ShouldNotBe(0, "apply-gate: recheck refuses a fingerprint that changed after the preview; " + changed.Output);
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Redeploy_old_without_switch_skips_recycle()
    {
        using var drifted = new C1008WrapperFixture();
        drifted.MainDrained();
        drifted.State["allowClear"] = true;
        var run = await drifted.Run("redeploy-old");
        run.Exit.ShouldBe(0, "apply-gate: default redeploy-old leaves the old runner up; " + run.Output);
        run.Output.ShouldContain("C1008_RECYCLE skipped=redeploy-old reason=not-requested", Case.Sensitive);
        var parent = run.Trace.Single(row => row["kind"]?.GetValue<string>() == "case" &&
            row["name"]?.GetValue<string>() == "deploy-parent");
        var recycle = parent["recycle"];
        (recycle is null || recycle.GetValueKind() == JsonValueKind.Null).ShouldBeTrue(
            "apply-gate: default redeploy-old passes no recycle context; " + parent.ToJsonString());
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Redeploy_old_with_switch_requests_recycle()
    {
        using var drifted = new C1008WrapperFixture();
        drifted.MainDrained();
        drifted.State["allowClear"] = true;
        var run = await drifted.Run("redeploy-old", "--recycle-volumes");
        run.Exit.ShouldBe(0, "apply-gate: an explicit recycle still reaches deploy-parent; " + run.Output);
        run.Output.ShouldNotContain("skipped=redeploy-old");
        var parent = run.Trace.Single(row => row["kind"]?.GetValue<string>() == "case" &&
            row["name"]?.GetValue<string>() == "deploy-parent");
        parent["recycle"]!["dryRun"]!.GetValue<bool>().ShouldBeFalse("apply-gate: --recycle-volumes is an apply, not a preview");
        parent["recycle"]!["operationId"]!.GetValue<string>().ShouldMatch(@"^c1008[0-9a-f]{32}$");
    }

    private const string EnabledToken = "export ANTIPHON_VOLUME_RETIREMENT_APPLY=\"enabled-${C1008_OPERATION}\"";

    private static async Task RefuseTemp(C1008HostFixture fixture, string? token)
    {
        var extra = token is null
            ? "C1609_FIXTURE_APPLY_GATE=off"
            : "export ANTIPHON_VOLUME_RETIREMENT_APPLY=" + VolumeRetirementFixture.Quote(token);
        var applied = await fixture.Run("retire-temp-runner", extra);
        var label = token ?? "off";
        applied.Exit.ShouldBe(2, "apply-gate: " + label + "; " + applied.Output);
        applied.Output.ShouldContain("DIAGNOSIS=apply-gate-off", Case.Sensitive);
        AssertNoVolumeRemoval(fixture, label);
        AssertNoContainerStop(fixture, label);
        File.Exists(Journal(fixture)).ShouldBeFalse("apply-gate: a refused token writes no recycle journal");
    }

    private static async Task Preview(C1008HostFixture fixture)
    {
        var preview = await fixture.Run("retire-temp-runner", dryRun: true);
        preview.Exit.ShouldBe(0, "apply-gate: preview stays available; " + preview.Output);
        preview.Output.ShouldNotContain("DIAGNOSIS=apply-gate-off", Case.Sensitive, "apply-gate: preview is not an apply");
        preview.Output.ShouldContain("C1609_RETIREMENT state=Ready", Case.Sensitive);
        var names = preview.Output.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith("C1008_PREVIEW remove=", StringComparison.Ordinal))
            .Select(line => line["C1008_PREVIEW remove=".Length..])
            .ToArray();
        names.Length.ShouldBe(4, "apply-gate: preview names the four temp volumes");
        preview.Output.ShouldContain("would delete: " + string.Join(' ', names), Case.Sensitive);
        fixture.Removed.ShouldBeEmpty("apply-gate: preview removes nothing");
    }

    private static void AssertNoVolumeRemoval(C1008HostFixture fixture, string label)
    {
        fixture.Removed.ShouldBeEmpty("apply-gate: " + label + " calls no volume rm");
        fixture.Trace.Any(row => row.Length >= 2 && row[0] == "volume" && row[1] == "rm")
            .ShouldBeFalse("apply-gate: " + label + " trace has no volume rm");
    }

    private static void AssertNoContainerStop(C1008HostFixture fixture, string label) =>
        AssertNoNewContainerStop(fixture, 0, label);

    private static void AssertNoNewContainerStop(C1008HostFixture fixture, int traceStart, string label)
    {
        fixture.Trace.Skip(traceStart).Any(row => row.Length > 0 && (row[0] == "stop" || row[0] == "rm"))
            .ShouldBeFalse("apply-gate: " + label + " trace has no container stop or rm");
    }

    private static string Journal(C1008HostFixture fixture) =>
        Path.Combine(fixture.Root, "server", "recycle", VolumeRetirementFixture.Operation + ".json");

    private static string ReadyReceipt(C1008HostFixture fixture) =>
        Path.Combine(fixture.Root, "server", "retirement", VolumeRetirementFixture.Operation, "receipt.json");

    private static string CutAfterPreviewConsume(string source)
    {
        const string save =
            "        if [ \"${C1008_RESUME:-0}\" != 1 ]; then\n" +
            "            c1609_require_ready_preview || c1008_refuse 'RecycleGitAuditUnknown reason=preview-required'\n" +
            "        fi\n";
        const string cut =
            "        if [ \"${C1008_RESUME:-0}\" != 1 ]; then\n" +
            "            c1609_require_ready_preview || c1008_refuse 'RecycleGitAuditUnknown reason=preview-required'\n" +
            "            write_result false setup-cut 2\n" +
            "        fi\n";
        source.Contains(save, StringComparison.Ordinal).ShouldBeTrue("apply-gate: preview consume is the resume cut point");
        return source.Replace(save, cut, StringComparison.Ordinal);
    }

    private static Task<(int Exit, string Output)> Recheck(C1008HostFixture fixture, string mutation)
    {
        var root = Path.Combine(fixture.Root, "server", "retirement", VolumeRetirementFixture.Operation);
        return VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            C1008_FIXTURE_ROOT={{VolumeRetirementFixture.Quote(fixture.Root)}}; export C1008_FIXTURE_ROOT
            SERVER2_ROOT="$C1008_FIXTURE_ROOT/server"
            C1008_OPERATION={{VolumeRetirementFixture.Operation}}
            C1008_PROJECT=antiphon-runner-temp
            C1008_PROJECT_ID=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1
            C1008_RETIRED_AT=2026-10-03T09:30:00Z
            C1008_TARGETS=(antiphon-runner-temp_work antiphon-runner-temp_runner-tmp antiphon-runner-temp_dind-data antiphon-runner-temp_runner-state)
            root={{VolumeRetirementFixture.Quote(root)}}
            docker() { bash {{VolumeRetirementFixture.Quote(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/fixtures/c1008-fake-docker.sh"))}} "$@"; }
            sudo() { [ "$1" = -n ] && shift; "$@"; }
            c1008_volume() { docker volume inspect "$1" | jq -c '.[0]'; }
            source {{VolumeRetirementFixture.Quote(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c1008-retirement.sh"))}}
            {{mutation}}
            c1609_recheck_target antiphon-runner-temp_work
            """);
    }

    private static int CountRemoved(C1008HostFixture fixture) =>
        fixture.Removed.Count(name => name.StartsWith("antiphon-runner-temp_", StringComparison.Ordinal));

    private static async Task<string> ManualApplyContext(C1008HostFixture fixture)
    {
        await VolumeRetirementFixture.ReadyPreview(fixture);
        var receipt = ReadyReceipt(fixture);
        var scripted = JsonNode.Parse(await File.ReadAllTextAsync(receipt))!;
        var grantPath = Path.Combine(fixture.Root, "server", "manual-authority", VolumeRetirementFixture.Operation + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(grantPath)!);
        var now = DateTimeOffset.UtcNow;
        var stamp = now.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var grant = new JsonObject
        {
            ["actor"] = "commissioned-fixture-delegate",
            ["authorityRef"] = "fixture-task-apply-gate",
            ["expiresAt"] = now.AddMinutes(15).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["issuedAt"] = stamp,
            ["operationId"] = VolumeRetirementFixture.Operation,
            ["schema"] = 1,
            ["targets"] = scripted["targets"]!.DeepClone()
        };
        await WriteCanonical(grantPath, grant);
        var attestation = Path.Combine(fixture.Root, "manual.json");
        var intent = new JsonObject
        {
            ["schema"] = 1, ["mode"] = "manual", ["actor"] = "commissioned-fixture-delegate",
            ["authorityRef"] = "fixture-task-apply-gate", ["reason"] = "exercise the apply gate",
            ["utc"] = stamp, ["operationId"] = VolumeRetirementFixture.Operation, ["phase"] = "Preview",
            ["targets"] = scripted["targets"]!.DeepClone(), ["previewDigest"] = null,
            ["fingerprints"] = scripted["fingerprints"]!.DeepClone()
        };
        await WriteCanonical(attestation, intent);
        var context = "C1008_MODE=manual\nC1008_MANUAL_AUTHORITY_FILE=" + VolumeRetirementFixture.Quote(grantPath) +
            "\nC1008_ATTESTATION_FILE=" + VolumeRetirementFixture.Quote(attestation);
        await VolumeRetirementFixture.ReadyPreview(fixture, context);
        intent["phase"] = "Apply";
        intent["previewDigest"] = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(receipt))).ToLowerInvariant();
        await WriteCanonical(attestation, intent);
        return context;
    }

    private static Task WriteCanonical(string path, JsonNode value)
    {
        JsonNode Sort(JsonNode node) => node switch
        {
            JsonObject obj => new JsonObject(obj.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value is null ? null : Sort(pair.Value)))),
            JsonArray array => new JsonArray(array.Select(item => item is null ? null : Sort(item)).ToArray()),
            _ => node.DeepClone()
        };
        return File.WriteAllTextAsync(path, Sort(value).ToJsonString(new JsonSerializerOptions
        { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
    }

    private static readonly Regex MultilineRawNeedle = new(
        "(?m)^[ \\t]*(?:const\\s+string|string|var)\\s+(?<name>\\w+)\\s*=\\s*\"\"\"\\r?\\n(?<body>.*?)\\r?\\n[ \\t]*\"\"\";",
        RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A Windows checkout stores this test as CRLF, so a raw literal's newlines
    // are not the LF bytes of an eol=lf script. Compare one newline form.
    private static string SourceLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    // Normalise first: a CRLF literal converted again would be CR CR LF.
    private static string CrlfCopy(string text) =>
        SourceLines(text).Replace("\n", "\r\n", StringComparison.Ordinal);

    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot, relative));

    private static int Count(string text, string token)
    {
        var count = 0;
        var from = 0;
        while ((from = text.IndexOf(token, from, StringComparison.Ordinal)) >= 0)
        {
            count++;
            from += token.Length;
        }
        return count;
    }

    private static string Function(string text, string name)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = Array.FindIndex(lines, line => line.StartsWith(name + "() {", StringComparison.Ordinal));
        start.ShouldBeGreaterThanOrEqualTo(0, "function " + name + " is missing");
        var end = Array.FindIndex(lines, start + 1, line => line == "}");
        end.ShouldBeGreaterThan(start, "function " + name + " never closes");
        return string.Join('\n', lines[start..(end + 1)]);
    }
}
