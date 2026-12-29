using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public class AttentionKindWireTests
{
    private static readonly JsonSerializerOptions ServerJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) },
    };

    [Test]
    public void Every_attention_kind_has_a_distinct_wire_value()
    {
        var values = Enum.GetNames<AttentionKind>()
            .Select(name => (Name: name, Value: (int)Enum.Parse<AttentionKind>(name)))
            .ToList();
        var duplicate = values.GroupBy(entry => entry.Value)
            .FirstOrDefault(group => group.Count() > 1);

        duplicate.ShouldBeNull($"duplicate-attention-kind-value: {string.Join(", ", duplicate?.Select(entry => entry.Name) ?? [])}");
    }

    [Test]
    public void Runner_and_task_input_kinds_keep_their_server_json_names()
    {
        JsonSerializer.Serialize(AttentionKind.RunnerUnavailable, ServerJson)
            .ShouldBe("\"RunnerUnavailable\"", "runner-unavailable-wire-name");
        JsonSerializer.Deserialize<AttentionKind>("\"RunnerUnavailable\"", ServerJson)
            .ShouldBe(AttentionKind.RunnerUnavailable, "runner-unavailable-round-trip");
        JsonSerializer.Serialize(AttentionKind.TaskInputUnreadable, ServerJson)
            .ShouldBe("\"TaskInputUnreadable\"", "task-input-unreadable-wire-name");
        JsonSerializer.Deserialize<AttentionKind>("\"TaskInputUnreadable\"", ServerJson)
            .ShouldBe(AttentionKind.TaskInputUnreadable, "task-input-unreadable-round-trip");
    }
    [Test]
    public void Host_cleanup_kinds_have_distinct_appended_values_and_json_names()
    {
        var kinds = new[]
        {
            AttentionKind.HostCleanupSummary,
            AttentionKind.HostCleanupDiskPressure,
            AttentionKind.HostCleanupHoldExpired,
            AttentionKind.WorktreeCleanupBacklog,
        };
        kinds.Select(kind => (int)kind).ShouldBe(new[] { 53, 54, 55, 56 }, "cleanup-appended-wire-values");
        foreach (var kind in kinds)
        {
            Enum.GetNames<AttentionKind>().Count(name => Enum.Parse<AttentionKind>(name) == kind)
                .ShouldBe(1, "cleanup-distinct-wire-value");
            var json = JsonSerializer.Serialize(kind, ServerJson);
            json.ShouldBe($"\"{kind}\"", "cleanup-json-name");
            JsonSerializer.Deserialize<AttentionKind>(json, ServerJson).ShouldBe(kind, "cleanup-json-round-trip");
        }
    }

    [Test]
    public void Seat_occupancy_kinds_keep_appended_values_57_through_59()
    {
        // S3 review: the cleanup pin stops at 56, so a renumber of the seat kinds would be silent.
        var kinds = new[]
        {
            AttentionKind.SeatIdle,
            AttentionKind.OccupancyDivergence,
            AttentionKind.SlotOrphan,
        };
        kinds.Select(kind => (int)kind).ShouldBe(new[] { 57, 58, 59 }, "seat-appended-wire-values");
        foreach (var kind in kinds)
        {
            var json = JsonSerializer.Serialize(kind, ServerJson);
            json.ShouldBe($"\"{kind}\"", "seat-json-name");
            JsonSerializer.Deserialize<AttentionKind>(json, ServerJson).ShouldBe(kind, "seat-json-round-trip");
        }
    }

    [Test]
    public void Operator_runner_reset_keeps_appended_value_67_and_json_name()
    {
        // CARD-2436 D-3: appended after HostIoWaitSustained = 66; parsed by name so a missing member fails here, not the build.
        Enum.TryParse<AttentionKind>("OperatorRunnerReset", out var kind).ShouldBeTrue("operator-runner-reset-member");
        ((int)kind).ShouldBe(67, "operator-runner-reset-wire-value");
        ((int)AttentionKind.HostIoWaitSustained).ShouldBe(66, "host-iowait-not-renumbered");
        Enum.GetValues<AttentionKind>().Count(value => (int)value == 67).ShouldBe(1, "operator-runner-reset-distinct");
        var json = JsonSerializer.Serialize(kind, ServerJson);
        json.ShouldBe("\"OperatorRunnerReset\"", "operator-runner-reset-json-name");
        JsonSerializer.Deserialize<AttentionKind>(json, ServerJson).ShouldBe(kind, "operator-runner-reset-round-trip");
    }

    [Test]
    public void Workspace_disk_low_keeps_appended_value_65_and_json_name()
    {
        // CARD-1677 S3 (R-4).
        ((int)AttentionKind.WorkspaceDiskLow).ShouldBe(65, "workspace-disk-low-wire-value");
        Enum.GetValues<AttentionKind>().Count(kind => (int)kind == 65).ShouldBe(1, "workspace-disk-low-distinct");
        var json = JsonSerializer.Serialize(AttentionKind.WorkspaceDiskLow, ServerJson);
        json.ShouldBe("\"WorkspaceDiskLow\"", "workspace-disk-low-json-name");
        JsonSerializer.Deserialize<AttentionKind>(json, ServerJson)
            .ShouldBe(AttentionKind.WorkspaceDiskLow, "workspace-disk-low-round-trip");
    }

    [Test]
    public void Workspace_slot_transition_stuck_takes_next_free_value_70_and_json_name()
    {
        // CARD-2546 integration: master published WorkspaceSlotPoolDegraded = 68 (CARD-2440) and
        // ReviewEvidenceUnbound = 69 (CARD-2441) first; the append-only enum gives CARD-2546 the next free value.
        Enum.TryParse<AttentionKind>("WorkspaceSlotTransitionStuck", out var kind).ShouldBeTrue("workspace-slot-transition-stuck-member");
        ((int)kind).ShouldBe(70, "workspace-slot-transition-stuck-wire-value");
        ((int)AttentionKind.WorkspaceSlotPoolDegraded).ShouldBe(68, "workspace-slot-pool-degraded-not-renumbered");
        ((int)AttentionKind.ReviewEvidenceUnbound).ShouldBe(69, "review-evidence-unbound-not-renumbered");
        Enum.GetNames<AttentionKind>().Count(name => (int)Enum.Parse<AttentionKind>(name) == (int)kind)
            .ShouldBe(1, "workspace-slot-transition-stuck-distinct");
        var json = JsonSerializer.Serialize(kind, ServerJson);
        json.ShouldBe("\"WorkspaceSlotTransitionStuck\"", "workspace-slot-transition-stuck-json-name");
        JsonSerializer.Deserialize<AttentionKind>(json, ServerJson).ShouldBe(kind, "workspace-slot-transition-stuck-round-trip");
    }

    [Test]
    public void Master_ci_failed_keeps_appended_value_77_and_json_name()
    {
        // CARD-2736. Appended after RepositoryMaintenanceNeeded = 76.
        ((int)AttentionKind.MasterCiFailed).ShouldBe(77, "master-ci-failed-wire-value");
        Enum.GetValues<AttentionKind>().Count(kind => (int)kind == 77).ShouldBe(1, "master-ci-failed-distinct");
        var json = JsonSerializer.Serialize(AttentionKind.MasterCiFailed, ServerJson);
        json.ShouldBe("\"MasterCiFailed\"", "master-ci-failed-json-name");
        JsonSerializer.Deserialize<AttentionKind>(json, ServerJson)
            .ShouldBe(AttentionKind.MasterCiFailed, "master-ci-failed-round-trip");
    }

    [Test]
    public void Tracker_push_refused_keeps_appended_values_and_json_names()
    {
        // CARD-2879. The kind is appended after MasterCiFailed = 77, the action after AbandonMessage = 12.
        ((int)AttentionKind.TrackerPushRefused).ShouldBe(78, "tracker-push-refused-wire-value");
        ((int)AttentionAction.PushAgain).ShouldBe(13, "push-again-wire-value");
        JsonSerializer.Serialize(AttentionKind.TrackerPushRefused, ServerJson).ShouldBe("\"TrackerPushRefused\"");
        JsonSerializer.Serialize(AttentionAction.PushAgain, ServerJson).ShouldBe("\"PushAgain\"");
    }
}
