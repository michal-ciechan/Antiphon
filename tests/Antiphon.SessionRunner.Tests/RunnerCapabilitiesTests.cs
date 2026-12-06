using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

public class RunnerCapabilitiesTests
{
    [Test]
    public void Phone_home_adapter_advertises_workspaceRepositoryV1() =>
        PhoneHomeRuntimeAdapter.StaticFeatures.ShouldContain(RunnerCapabilityFeatures.WorkspaceRepositoryV1);

    [Test]
    public void Phone_home_adapter_advertises_workspacePublishV1() =>
        PhoneHomeRuntimeAdapter.StaticFeatures.ShouldContain(RunnerCapabilityFeatures.WorkspacePublishV1);

    [Test]
    public void Conditional_input_fence_is_additive_on_the_runner_wire()
    {
        PhoneHomeRuntimeAdapter.StaticFeatures.ShouldContain("conditionalInputFenceV1");
        PhoneHomeRuntimeAdapter.StaticFeatures.ShouldContain("conditionalInputFenceAttributableReceiptsV1");
        ((int)PhoneHomeOperation.ConditionalInput).ShouldBe(10);
        ((int)PhoneHomeOperation.ConditionalInputFence).ShouldBe(54);
        var original = new RunnerConditionalInputRequest(DateTime.UnixEpoch, 2, "/remote-control");
        var wire = PhoneHomeFraming.Json;
        var legacy = JsonSerializer.SerializeToElement(original, wire);
        legacy.TryGetProperty("automaticArm", out _).ShouldBeFalse();
        legacy.Deserialize<RunnerConditionalInputRequest>(wire).ShouldBe(original);

        var tagged = original with { AutomaticArm = new(Guid.NewGuid(), 4) };
        JsonSerializer.SerializeToElement(tagged, wire).Deserialize<RunnerConditionalInputRequest>(wire)
            .ShouldBe(tagged);
        var fence = new RunnerConditionalInputFenceRequest(1, Guid.NewGuid(), DateTime.UnixEpoch,
            Guid.NewGuid(), tagged.AutomaticArm!.ArmId, tagged.AutomaticArm.ClaimInputRevision);
        JsonSerializer.SerializeToElement(fence, wire).Deserialize<RunnerConditionalInputFenceRequest>(wire)
            .ShouldBe(fence);
    }

    [Test]
    public void Declared_transcript_formats_match_the_formats_implemented_by_the_runner()
    {
        // The runtime's list is the gate used before its Grok/Codex/Claude dispatch branches and
        // is what /capabilities reports. The shared constants enumerate the contract's formats, so
        // this is the mechanical drift alarm: a newly named format needs a runner branch too.
        var dispatchFormats = Enum.GetValues<SessionRunnerRuntime.TranscriptTailerKind>()
            .Select(tailer => SessionRunnerRuntime.SupportedTranscriptFormats[(int)tailer])
            .ToArray();
        dispatchFormats.ShouldBe(SessionRunnerRuntime.SupportedTranscriptFormats);
        dispatchFormats.ShouldBe([TranscriptFormats.Claude, TranscriptFormats.Grok, TranscriptFormats.Codex]);
    }

    [Test]
    public void Capability_dto_round_trips_with_old_and_new_wire_shapes()
    {
        var oldShape = new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false);
        var oldRoundTrip = JsonSerializer.Deserialize<RunnerCapabilitiesDto>(JsonSerializer.Serialize(oldShape));
        oldRoundTrip!.TranscriptFormats.ShouldBeNull();
        oldRoundTrip.Build.ShouldBeNull();
        oldRoundTrip.Version.ShouldBeNull();
        oldRoundTrip.Features.ShouldBeNull();
        oldRoundTrip.PtyBackendDeprecated.ShouldBeNull();

        var build = new RunnerBuildDto("1.0.0+0123456789012345678901234567890123456789",
            "0123456789012345678901234567890123456789", DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(1));
        var current = oldShape with
        {
            TranscriptFormats = SessionRunnerRuntime.SupportedTranscriptFormats,
            Build = build,
            Version = build.CommitSha,
            Features = [RunnerCapabilityFeatures.HerdrAttach],
            PtyBackendDeprecated = true,
        };
        var currentRoundTrip = JsonSerializer.Deserialize<RunnerCapabilitiesDto>(JsonSerializer.Serialize(current));
        currentRoundTrip!.TranscriptFormats.ShouldBe(SessionRunnerRuntime.SupportedTranscriptFormats);
        currentRoundTrip.Build.ShouldBe(build);
        currentRoundTrip.Version.ShouldBe(build.CommitSha);
        currentRoundTrip.Features.ShouldBe([RunnerCapabilityFeatures.HerdrAttach]);
        currentRoundTrip.PtyBackendDeprecated.ShouldBe(true);
    }

    [Test]
    public void Build_identity_parses_the_sdk_sourcelink_shape_only()
    {
        RunnerBuildIdentity.TryParseCommitSha("1.0.0+0123456789012345678901234567890123456789")
            .ShouldBe("0123456789012345678901234567890123456789");
        RunnerBuildIdentity.TryParseCommitSha("1.0.0").ShouldBeNull();
        RunnerBuildIdentity.TryParseCommitSha("1.0.0+not-a-sha").ShouldBeNull();
    }

    [Test]
    public async Task Host_stats_feature_is_advertised_only_when_enabled()
    {
        var existing = new[] { "a", "b" };
        // HistoryEnabled defaults to true, so a sampling-on runner advertises both features.
        var enabled = HostStatsRoutes.CapabilityFeatures(existing, new HostStatsSettings { Enabled = true });
        enabled.ShouldBe(["a", "b", RunnerCapabilityFeatures.HostStatsV1, RunnerCapabilityFeatures.HostLoadHistoryV1]);
        var samplingOnly = HostStatsRoutes.CapabilityFeatures(
            existing, new HostStatsSettings { Enabled = true, HistoryEnabled = false });
        samplingOnly.ShouldBe(["a", "b", RunnerCapabilityFeatures.HostStatsV1]);
        var disabled = HostStatsRoutes.CapabilityFeatures(existing, new HostStatsSettings { Enabled = false });
        disabled.ShouldBe(existing);
        disabled.ShouldNotContain(RunnerCapabilityFeatures.HostStatsV1);
        disabled.ShouldNotContain(RunnerCapabilityFeatures.HostLoadHistoryV1);
        await Task.CompletedTask;
    }

    // Unit 30 (2026-11-22 plan): Daemon_build_script_covers_the_runner_project_reference_closure read
    // scripts/check-daemon-build.ps1's text; the daemon list is Antiphon.Nightly.DaemonBuildCheck.Daemons now, checked
    // against the same closure in Antiphon.Tests (DaemonBuildCheckTests).
}
