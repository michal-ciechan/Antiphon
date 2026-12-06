using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Agents.Pty;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

public class ClaudeDialogInputGuardTests
{
    private const string Clear = "────────────────────\n❯ \n────────────────────\n? for shortcuts";
    private const string Modal = "Do you want to proceed?\n❯ 1. Yes\n2. No\nEnter to confirm · Esc to cancel";
    private const string RemoteControl = "/remote-control";
    private const string NativeVersion = "2.1.327";
    private const string CommandTag = "<command-name>/remote-control</command-name>";
    private const string CommandWrapper = CommandTag + "\n            <command-message>remote-control</command-message>"
        + "\n            <command-args></command-args>";
    private const string StdoutWrapper = "<local-command-stdout></local-command-stdout>";
    private static readonly string ArmDraft = Clear.Replace("❯ ", "❯ " + RemoteControl, StringComparison.Ordinal);

    [Test, Timeout(10_000)]
    [Arguments("no-handoff")]
    [Arguments("busy-writer")]
    [Arguments("operator-erase")]
    [Arguments("unrelated-input")]
    [Arguments("enter-receipt")]
    [Arguments("enter-floor-unready")]
    [Arguments("later-page-receipt")]
    [Arguments("oversized-row-before-receipt")]
    [Arguments("oversized-row-native-pair")]
    [Arguments("receiptless-enter")]
    [Arguments("command-only")]
    [Arguments("stdout-only")]
    [Arguments("missing-parent")]
    [Arguments("wrong-parent")]
    [Arguments("invalid-uuid")]
    [Arguments("identical-uuids")]
    [Arguments("wrong-command-run")]
    [Arguments("missing-command-run")]
    [Arguments("wrong-subtype")]
    [Arguments("contradictory-command-name")]
    [Arguments("nonempty-command-args")]
    [Arguments("nonempty-stdout-args")]
    [Arguments("incomplete-command-wrapper")]
    [Arguments("incomplete-stdout-wrapper")]
    [Arguments("ambiguous-type")]
    [Arguments("reversed-pair")]
    [Arguments("prefloor-pair")]
    [Arguments("pair-crosses-floor")]
    [Arguments("replayed-prefloor-pair")]
    [Arguments("reused-stdout-uuid")]
    [Arguments("legacy-user-wrapper")]
    [Arguments("older-native-version")]
    [Arguments("unknown-native-version")]
    [Arguments("missing-native-version")]
    [Arguments("mixed-native-versions")]
    [Arguments("other-transcript-binding")]
    [Arguments("partial-suffix")]
    [Arguments("malformed-suffix")]
    [Arguments("command-candidate-overflow")]
    [Arguments("receipt-identity-overflow")]
    [Arguments("enter-uses-sequence-metadata")]
    [Arguments("replacement")]
    [Arguments("readoption")]
    public async Task C2292_ConditionalInputFenceRefusesEarlierWrite(string transition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        switch (transition)
        {
            case "no-handoff": await AssertNoHandoffAsync(ct); break;
            case "busy-writer": await AssertBusyFenceAsync(ct); break;
            case "operator-erase": await AssertOperatorInputAsync(ComposerInputProbe.KillLine, ct); break;
            case "unrelated-input": await AssertOperatorInputAsync("unrelated", ct); break;
            case "enter-floor-unready": await AssertEnterFloorAsync(ct); break;
            case "enter-uses-sequence-metadata": await AssertBoundedEnterAsync(ct); break;
            case "replacement": await AssertReplacementRefusesOldCustodyAsync(adopted: false, ct); break;
            case "readoption": await AssertReplacementRefusesOldCustodyAsync(adopted: true, ct); break;
            default: await AssertNativeReceiptAsync(transition, ct); break;
        }
    }

    [Test, Timeout(10_000)]
    public async Task C2292_ConditionalInputFenceHoldsOnLaunchVersionConflict()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await AssertNativeReceiptAsync("launch-version-conflict", deadline.Token);
    }

    private static async Task AssertNoHandoffAsync(CancellationToken ct)
    {
        await using var f = new Fixture();
        f.Session.AttachTailerForTest(new Tailer(f.Id));
        var (fence, delayed) = await CreateArmAsync(f, ct);
        (await f.Runtime.FenceConditionalInputAsync(f.Id, fence with { Version = 2 }, ct)).Outcome
            .ShouldBe(ConditionalInputFenceOutcomes.Unsupported);
        (await f.Runtime.FenceConditionalInputAsync(f.Id, fence with { SessionId = Guid.NewGuid() }, ct)).Outcome
            .ShouldBe(ConditionalInputFenceOutcomes.Stale);
        (await f.Runtime.GetSnapshotAsync(f.Id, ct)).Dialog!.InputRevision.ShouldBe(fence.ClaimInputRevision);
        var first = await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct);
        var observation = await f.Runtime.GetSnapshotAsync(f.Id, ct);
        observation.LastSequence.ShouldBe(delayed.ExpectedLastSequence, "the fence does not redraw the terminal");
        observation.Dialog!.InputRevision.ShouldBeGreaterThan(fence.ClaimInputRevision,
            "the runner must revoke pre-fence write authority even on the same output frame");
        first.Outcome.ShouldBe(ConditionalInputFenceOutcomes.Held);
        first.Reason.ShouldBe("composer-settling");
        first.FenceInputRevision.ShouldBeNull();
        foreach (var refused in new[]
        {
            delayed,
            delayed with { AutomaticArm = null, RequireClaudeDialogClear = false },
            delayed with { AutomaticArm = null, RequireClaudeDialogClear = false, ExpectedInputRevision = null },
            delayed with { AutomaticArm = null, RequireClaudeDialogClear = false,
                ExpectedInputRevision = observation.Dialog.InputRevision, ExpectedRuntimeEpoch = null },
            delayed with { ExpectedInputRevision = observation.Dialog.InputRevision },
            delayed with { ExpectedInputRevision = observation.Dialog.InputRevision,
                AutomaticArm = new(fence.ArmId, observation.Dialog.InputRevision) },
        })
            (await f.Runtime.SendConditionalInputAsync(f.Id, refused, ct)).Outcome
                .ShouldBe(ConditionalInputOutcomes.StaleObservation);
        f.Child.Inputs.ShouldBeEmpty();

        f.Clock.Now += TimeSpan.FromMilliseconds(500);
        var clear = await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct);
        clear.ShouldBe(new RunnerConditionalInputFenceResult(fence.Version, f.Id, f.Generation,
            fence.RuntimeEpoch, fence.ArmId, fence.ClaimInputRevision, ConditionalInputFenceOutcomes.Clear,
            null, observation.Dialog.InputRevision, observation.Dialog.InputRevision, observation.LastSequence));
        (await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct)).ShouldBe(clear);
        (await f.SendAsync("fresh ordinary input")).Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        f.Child.Inputs.ShouldBe(["fresh ordinary input"]);
        (await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct)).Outcome
            .ShouldNotBe(ConditionalInputFenceOutcomes.Clear, "later input invalidates the clear proof");

    }

    private static async Task<(RunnerConditionalInputFenceRequest Fence, RunnerConditionalInputRequest Body)>
        CreateArmAsync(Fixture fixture, CancellationToken ct)
    {
        var current = await fixture.Runtime.GetSnapshotAsync(fixture.Id, ct);
        var dialog = current.Dialog!;
        dialog.InputHistoryKnown.ShouldBeTrue();
        dialog.State.ShouldBe(ProviderDialogState.Clear);
        var arm = new RunnerAutomaticArmInput(Guid.NewGuid(), dialog.InputRevision);
        return (new(RunnerConditionalInputFenceRequest.CurrentVersion, fixture.Id, fixture.Generation,
            dialog.RuntimeEpoch, arm.ArmId, arm.ClaimInputRevision),
            new(fixture.Generation, current.LastSequence, RemoteControl, true,
                dialog.InputRevision, dialog.RuntimeEpoch, AutomaticArm: arm));
    }

    private static async Task AssertBusyFenceAsync(CancellationToken ct)
    {
        await using var f = new Fixture();
        f.Session.AttachTailerForTest(new Tailer(f.Id));
        var (fence, body) = await CreateArmAsync(f, ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Runtime.ConditionalInputBeforeWrite = async (_, _) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
        };
        var writer = f.Runtime.SendConditionalInputAsync(f.Id, body, ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            var snapshot = await f.Runtime.GetSnapshotAsync(f.Id, ct);
            snapshot.Dialog!.State.ShouldBe(ProviderDialogState.Clear);
            var busy = await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct);
            busy.Outcome.ShouldBe(ConditionalInputFenceOutcomes.Busy);
            busy.Reason.ShouldBe("write-gate-busy");
            busy.FenceInputRevision.ShouldBeNull();
        }
        finally
        {
            f.Session.RenderDialogScreenForTest(Modal);
            release.TrySetResult();
            await writer;
        }
        writer.Result.Outcome.ShouldBe(ConditionalInputOutcomes.StaleObservation);
        f.Child.Inputs.ShouldBeEmpty();
    }

    private static async Task AssertOperatorInputAsync(string input, CancellationToken ct)
    {
        await using var f = new Fixture();
        f.Session.AttachTailerForTest(new Tailer(f.Id));
        var (fence, body) = await CreateArmAsync(f, ct);
        (await f.Runtime.SendConditionalInputAsync(f.Id, body, ct)).Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        var held = await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct);
        held.Outcome.ShouldBe(ConditionalInputFenceOutcomes.Held);
        held.Reason.ShouldBe("arm-consumption-unproven");
        f.Clock.Now += TimeSpan.FromMilliseconds(500);
        var staleFrame = await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct);
        staleFrame.Outcome.ShouldBe(ConditionalInputFenceOutcomes.Held);
        staleFrame.Reason.ShouldBe("arm-consumption-unproven", "the original empty frame predates body consumption");
        f.Session.RenderDialogScreenForTest(ArmDraft);
        var observed = await f.Runtime.GetSnapshotAsync(f.Id, ct);
        await f.Runtime.SendInputAsync(f.Id, input, ct);
        f.Clock.Now += TimeSpan.FromMilliseconds(500);
        (await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct)).Outcome.ShouldBe(ConditionalInputFenceOutcomes.Held);
        f.Session.RenderDialogScreenForTest(Clear);
        f.Child.Inputs.ShouldBe([RemoteControl, input]);
        if (input != ComposerInputProbe.KillLine)
        {
            (await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct)).Reason.ShouldBe("input-history-unknown");
            f.Clock.Now += TimeSpan.FromMilliseconds(500);
            (await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct)).Reason.ShouldBe("input-history-unknown");
            return;
        }
        (await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct)).Reason.ShouldBe("composer-settling");
        f.Clock.Now += TimeSpan.FromMilliseconds(500);
        var clear = await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct);
        clear.Outcome.ShouldBe(ConditionalInputFenceOutcomes.Clear);
        clear.FenceInputRevision.ShouldBe(observed.Dialog!.InputRevision);
        clear.InputRevision.ShouldBe(observed.Dialog.InputRevision + 1);
    }

    private static async Task AssertEnterFloorAsync(CancellationToken ct)
    {
        await using var f = new Fixture();
        var tailer = new Tailer(f.Id);
        f.Session.AttachTailerForTest(tailer);
        var (_, enter) = await PrepareEnterAsync(f, ct);
        foreach (var status in new[] { "Behind", "Unknown" })
        {
            tailer.SetReadiness(status);
            (await f.Runtime.SendConditionalInputAsync(f.Id, enter, ct)).Outcome
                .ShouldBe(ConditionalInputOutcomes.ObservationUnknown, "Enter needs a current bound floor");
            f.Child.Inputs.ShouldBe([RemoteControl]);
            (await f.Runtime.GetSnapshotAsync(f.Id, ct)).Dialog!.InputRevision.ShouldBe(enter.ExpectedInputRevision!.Value);
        }
        tailer.SetReadiness("Ready");
        (await f.Runtime.SendConditionalInputAsync(f.Id, enter, ct)).Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        f.Child.Inputs.ShouldBe([RemoteControl, "\r"]);
    }

    private static async Task AssertBoundedEnterAsync(CancellationToken ct)
    {
        await using var f = new Fixture();
        var tailer = new Tailer(f.Id);
        f.Session.AttachTailerForTest(tailer);
        var (_, enter) = await PrepareEnterAsync(f, ct);
        var snapshots = tailer.SnapshotCount;
        var pages = tailer.PageReads;
        var sequenceReads = tailer.SequenceReads;
        var nativeReads = tailer.NativeReads;
        (await f.Runtime.SendConditionalInputAsync(f.Id, enter, ct)).Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        tailer.SnapshotCount.ShouldBe(snapshots, "Enter must reach the backend without a full transcript read");
        tailer.PageReads.ShouldBe(pages, "Enter must not read transcript pages");
        tailer.NativeReads.ShouldBe(nativeReads + 1, "Enter pins one bound receipt floor");
        tailer.SequenceReads.ShouldBe(sequenceReads + 1, "the common handoff must read the tailer sequence");
        f.Child.Inputs.ShouldBe([RemoteControl, "\r"]);
    }

    private static async Task<(RunnerConditionalInputFenceRequest Fence, RunnerConditionalInputRequest Enter)>
        PrepareEnterAsync(Fixture f, CancellationToken ct)
    {
        var (fence, body) = await CreateArmAsync(f, ct);
        (await f.Runtime.SendConditionalInputAsync(f.Id, body, ct)).Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        f.Session.RenderDialogScreenForTest(ArmDraft);
        var enter = (await f.RequestAsync("\r")) with { AutomaticArm = body.AutomaticArm };
        return (fence, enter);
    }

    private static async Task AssertNativeReceiptAsync(string transition, CancellationToken ct)
    {
        await using var f = new Fixture();
        if (transition == "launch-version-conflict")
            f.Session.RenderDialogScreenForTest(" ▐▛███▛█   Claude Code v2.1.280\n" + Clear);
        var commandId = Guid.NewGuid().ToString();
        var stdoutId = Guid.NewGuid().ToString();
        var command = NativeCommand(commandId);
        var stdout = NativeStdout(stdoutId, commandId);
        var pair = command + stdout;

        // This normalized row identifies the public wire floor. Native rows do not advance it.
        var before = UserTranscriptLine(Guid.NewGuid().ToString(), "earlier prompt");
        before += transition switch
        {
            "enter-receipt" or "prefloor-pair" or "replayed-prefloor-pair" or "reused-stdout-uuid" => pair,
            "pair-crosses-floor" => command,
            _ => "",
        };
        var path = f.WriteTranscript(before);
        var tailer = OpenTailer(f.Id, path);
        f.Session.AttachTailerForTest(tailer);
        var ready = await AwaitIngestionAsync(tailer, path, "Ready", ct);
        var wireFloor = tailer.LastSequence;
        wireFloor.ShouldBe(1);

        var (fence, enter) = await PrepareEnterAsync(f, ct);
        (await f.Runtime.SendConditionalInputAsync(f.Id, enter, ct)).Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        if (transition == "other-transcript-binding")
        {
            var otherPath = f.WriteTranscript(UserTranscriptLine(Guid.NewGuid().ToString(), "another conversation"),
                "other-conversation.jsonl");
            await using var other = OpenTailer(f.Id, otherPath);
            await AwaitIngestionAsync(other, otherPath, "Ready", ct);
            f.Session.AttachTailerForTest(other);
            try
            {
                await File.AppendAllTextAsync(otherPath, pair, ct);
                var otherReady = await AwaitIngestionAsync(other, otherPath, "Ready", ct);
                otherReady.BindingId.ShouldNotBe(ready.BindingId);
                await AssertHeldAcrossEmptyFramesAsync(f, fence, "input-history-unknown", ct);
            }
            finally
            {
                f.Session.AttachTailerForTest(tailer);
            }
            return;
        }

        if (transition == "enter-receipt")
            await AssertHeldAcrossEmptyFramesAsync(f, fence, "arm-consumption-unproven", ct);

        var rows = transition switch
        {
            "enter-receipt" => NativePair(),
            "later-page-receipt" => string.Concat(Enumerable.Range(0, TranscriptPage.MaxRows)
                .Select(_ => UserTranscriptLine(Guid.NewGuid().ToString(), "unrelated"))) + pair,
            "oversized-row-before-receipt" => OversizedRow()
                + UserTranscriptLine(Guid.NewGuid().ToString(), CommandTag + " is the tag I want to discuss."),
            "oversized-row-native-pair" => OversizedRow() + pair,
            "receiptless-enter" or "prefloor-pair" => "",
            "command-only" => command,
            "stdout-only" => stdout,
            "missing-parent" => command + NativeStdout(stdoutId, null),
            "wrong-parent" => command + NativeStdout(stdoutId, Guid.NewGuid().ToString()),
            "invalid-uuid" => command + NativeStdout("invalid", commandId),
            "identical-uuids" => command + NativeStdout(commandId, commandId),
            "wrong-command-run" => command + NativeStdout(stdoutId, commandId, command: "other"),
            "missing-command-run" => command + ChangeNativeRow(stdout, row => row.Remove("commandRun")),
            "wrong-subtype" => command + ChangeNativeRow(stdout, row => row["subtype"] = "other"),
            "contradictory-command-name" => ChangeNativeRow(command, row =>
                row["commandRun"] = new JsonObject { ["command"] = "other", ["args"] = "" }) + stdout,
            "nonempty-command-args" => ChangeNativeRow(command, row => row["content"] =
                CommandWrapper.Replace("<command-args></command-args>", "<command-args>extra</command-args>",
                    StringComparison.Ordinal)) + stdout,
            "nonempty-stdout-args" => command + ChangeNativeRow(stdout, row => row["commandRun"]!["args"] = "extra"),
            "incomplete-command-wrapper" => ChangeNativeRow(command, row => row["content"] = CommandTag) + stdout,
            "incomplete-stdout-wrapper" => command + ChangeNativeRow(stdout, row => row["content"] = "<local-command-stdout>"),
            "ambiguous-type" => command + stdout.Replace("\"type\":\"system\"", "\"type\":\"user\",\"type\":\"system\"", StringComparison.Ordinal),
            "reversed-pair" => stdout + command,
            "pair-crosses-floor" => stdout,
            "replayed-prefloor-pair" => pair,
            "reused-stdout-uuid" => PairWithReusedStdout(stdoutId),
            "legacy-user-wrapper" => UserTranscriptLine(Guid.NewGuid().ToString(), "local command caveat",
                    version: "2.1.228", isMeta: true)
                + UserTranscriptLine(commandId, CommandWrapper, version: "2.1.228")
                + UserTranscriptLine(stdoutId, StdoutWrapper, version: "2.1.228", parent: commandId),
            "older-native-version" => NativePair("2.1.280"),
            "unknown-native-version" => NativePair("2.1.999"),
            "missing-native-version" => NativePair(null),
            "mixed-native-versions" => command + NativeStdout(stdoutId, commandId, version: "2.1.280"),
            "launch-version-conflict" => pair,
            "partial-suffix" => pair + "{\"type\":",
            "malformed-suffix" => pair + "{bad json}\n",
            "command-candidate-overflow" => string.Concat(Enumerable.Range(0, 65)
                .Select(_ => NativeCommand(Guid.NewGuid().ToString()))) + pair,
            "receipt-identity-overflow" => string.Concat(Enumerable.Range(0, 129).Select(_ => NativePair())) + pair,
            _ => throw new ArgumentOutOfRangeException(nameof(transition), transition, null),
        };
        if (rows.Length > 0)
            await File.AppendAllTextAsync(path, rows, ct);
        var status = transition is "partial-suffix" or "malformed-suffix" ? "Unknown" : "Ready";
        var after = await AwaitIngestionAsync(tailer, path, status, ct);
        after.BindingId.ShouldBe(ready.BindingId);

        if (transition == "later-page-receipt")
            tailer.SnapshotPage(wireFloor, default).Entries.Count.ShouldBe(TranscriptPage.MaxRows);
        if (transition is "oversized-row-before-receipt" or "oversized-row-native-pair")
        {
            var wirePage = tailer.SnapshotPage(wireFloor, default);
            wirePage.PageRefusal.ShouldBe(TranscriptPage.TooLarge);
            wirePage.Entries.ShouldBeEmpty();
            var expectedSequence = wireFloor + (transition == "oversized-row-before-receipt" ? 2 : 1);
            tailer.LastSequence.ShouldBe(expectedSequence);
        }

        switch (transition)
        {
            case "enter-receipt":
            case "later-page-receipt":
            case "oversized-row-native-pair":
                // A receipt paired during ingestion still needs output after Enter.
                if (transition != "enter-receipt")
                    (await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct)).Reason.ShouldBe("arm-consumption-unproven");
                await AssertClearAfterFreshFramesAsync(f, fence, ct);
                break;
            case "oversized-row-before-receipt":
                await AssertHeldAcrossEmptyFramesAsync(f, fence, "arm-consumption-unproven", ct);
                await File.AppendAllTextAsync(path, pair, ct);
                await AwaitIngestionAsync(tailer, path, "Ready", ct);
                await AssertClearAfterFreshFramesAsync(f, fence, ct);
                break;
            case "partial-suffix":
                after.Reason.ShouldBe("partial_record");
                await AssertHeldAcrossEmptyFramesAsync(f, fence, "arm-consumption-unproven", ct);
                await File.AppendAllTextAsync(path, "\"unrelated\"}\n", ct);
                await AwaitIngestionAsync(tailer, path, "Ready", ct);
                await AssertClearAfterFreshFramesAsync(f, fence, ct);
                break;
            default:
                if (transition == "malformed-suffix") after.Reason.ShouldBe("parse_failed");
                await AssertHeldAcrossEmptyFramesAsync(f, fence, "arm-consumption-unproven", ct);
                break;
        }
        f.Child.Inputs.ShouldBe([RemoteControl, "\r"]);
    }

    private static async Task AssertHeldAcrossEmptyFramesAsync(Fixture f, RunnerConditionalInputFenceRequest fence,
        string reason, CancellationToken ct)
    {
        f.Session.RenderDialogScreenForTest(Clear);
        var first = await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct);
        f.Clock.Now += TimeSpan.FromMilliseconds(500);
        f.Session.RenderDialogScreenForTest(Clear);
        var second = await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct);
        second.Outcome.ShouldBe(ConditionalInputFenceOutcomes.Held,
            "the decision at 500 ms requires attributable arm consumption");
        second.Reason.ShouldBe(reason);
        first.Outcome.ShouldBe(ConditionalInputFenceOutcomes.Held);
        first.Reason.ShouldBe(reason);
        f.Clock.Now += TimeSpan.FromMilliseconds(501);
        f.Session.RenderDialogScreenForTest(Clear);
        var later = await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct);
        later.Outcome.ShouldBe(ConditionalInputFenceOutcomes.Held);
        later.Reason.ShouldBe(reason);
        later.FenceInputRevision.ShouldBeNull();
        f.Child.Inputs.ShouldBe([RemoteControl, "\r"]);
    }

    private static async Task AssertClearAfterFreshFramesAsync(Fixture f, RunnerConditionalInputFenceRequest fence,
        CancellationToken ct)
    {
        f.Session.RenderDialogScreenForTest(Clear);
        var first = await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct);
        first.Outcome.ShouldBe(ConditionalInputFenceOutcomes.Held);
        first.Reason.ShouldBe("composer-settling", "the linked native pair must qualify before a new settle interval");
        f.Clock.Now += TimeSpan.FromMilliseconds(499);
        (await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct)).Reason.ShouldBe("composer-settling");
        f.Clock.Now += TimeSpan.FromMilliseconds(1);
        f.Session.RenderDialogScreenForTest(Clear);
        var second = await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct);
        second.Outcome.ShouldBe(ConditionalInputFenceOutcomes.Clear);
        second.FenceInputRevision!.Value.ShouldBeGreaterThan(fence.ClaimInputRevision);
    }

    private static TranscriptTailer OpenTailer(Guid sessionId, string path)
    {
        var tailer = new TranscriptTailer(sessionId, Path.GetDirectoryName(path)!, new SessionRunnerEventHub(),
            NullLogger.Instance, knownTranscriptPath: path);
        tailer.Start();
        return tailer;
    }

    private static async Task<RunnerTranscriptReadiness> AwaitIngestionAsync(TranscriptTailer tailer, string path,
        string status, CancellationToken ct)
    {
        var length = new FileInfo(path).Length;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var readiness = tailer.ObserveNativeArmTranscript().Readiness;
            if (readiness.Status == status && readiness.ParsedThrough == length && readiness.ObservedLength == length)
                return readiness;
            await Task.Delay(20, ct);
        }
    }

    private static string OversizedRow() =>
        UserTranscriptLine(Guid.NewGuid().ToString(), new string('x', TranscriptPage.MaxBytes + 1));

    private static string UserTranscriptLine(string uuid, string text, string? version = null,
        string? parent = null, bool isMeta = false) =>
        JsonSerializer.Serialize(new
        {
            type = "user", uuid, version, parentUuid = parent, isMeta,
            message = new { role = "user", content = text },
        }) + "\n";

    private static string NativePair(string? version = NativeVersion)
    {
        var commandId = Guid.NewGuid().ToString();
        return NativeCommand(commandId, version) + NativeStdout(Guid.NewGuid().ToString(), commandId, version);
    }

    private static string PairWithReusedStdout(string stdoutId)
    {
        var commandId = Guid.NewGuid().ToString();
        return NativeCommand(commandId) + NativeStdout(stdoutId, commandId);
    }

    private static string ChangeNativeRow(string json, Action<JsonObject> change)
    {
        var row = JsonNode.Parse(json)!.AsObject();
        change(row);
        return row.ToJsonString() + "\n";
    }

    private static string NativeCommand(string uuid, string? version = NativeVersion) =>
        NativeRow(uuid, CommandWrapper, version).ToJsonString() + "\n";

    private static string NativeStdout(string uuid, string? parent, string? version = NativeVersion,
        string command = "remote-control")
    {
        var row = NativeRow(uuid, StdoutWrapper, version);
        if (parent is not null) row["parentUuid"] = parent;
        row["commandRun"] = new JsonObject { ["command"] = command, ["args"] = "" };
        return row.ToJsonString() + "\n";
    }

    private static JsonObject NativeRow(string uuid, string content, string? version)
    {
        var row = new JsonObject
        {
            ["type"] = "system", ["subtype"] = "local_command", ["uuid"] = uuid,
            ["level"] = "info", ["isMeta"] = false, ["content"] = content,
        };
        if (version is not null) row["version"] = version;
        return row;
    }

    private static async Task AssertReplacementRefusesOldCustodyAsync(bool adopted, CancellationToken ct)
    {
        await using var f = new Fixture();
        f.Session.AttachTailerForTest(new Tailer(f.Id));
        var (fence, body) = await CreateArmAsync(f, ct);
        var replacementChild = new Child();
        var replacement = new SessionRunnerRuntime.RunnerSession(f.Id,
            f.Settings, new SessionRunnerEventHub(), NullLogger.Instance);
        replacement.BindDialogChildForTest(replacementChild, f.Generation, Clear, adopted);
        replacement.AttachTailerForTest(new Tailer(f.Id));
        f.Runtime.ReplaceTrackedSessionForTest(f.Session, replacement);
        await f.Session.DisposeAsync();
        var current = await f.Runtime.GetSnapshotAsync(f.Id, ct);
        current.LastSequence.ShouldBe(body.ExpectedLastSequence);
        current.Dialog!.InputRevision.ShouldBe(fence.ClaimInputRevision);
        (await f.Runtime.FenceConditionalInputAsync(f.Id, fence, ct)).Outcome.ShouldBe(ConditionalInputFenceOutcomes.Stale);
        (await f.Runtime.SendConditionalInputAsync(f.Id, body with { RequireClaudeDialogClear = false }, ct))
            .Outcome.ShouldBe(ConditionalInputOutcomes.StaleObservation);
        var untagged = body with { AutomaticArm = null, RequireClaudeDialogClear = false };
        (await f.Runtime.SendConditionalInputAsync(f.Id, untagged, ct)).Outcome
            .ShouldBe(ConditionalInputOutcomes.StaleObservation, "explicit epoch survives replacement even for untagged input");
        replacementChild.Inputs.ShouldBeEmpty();
        if (adopted)
        {
            var freshArm = body with { ExpectedRuntimeEpoch = current.Dialog.RuntimeEpoch };
            (await f.Runtime.SendConditionalInputAsync(f.Id, freshArm, ct)).Outcome
                .ShouldBe(ConditionalInputOutcomes.ObservationUnknown);
            replacementChild.Inputs.ShouldBeEmpty();
        }
        var legacy = untagged with { Input = "legacy", ExpectedRuntimeEpoch = null, ExpectedInputRevision = null };
        (await f.Runtime.SendConditionalInputAsync(f.Id, legacy, ct)).Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        (await f.Runtime.SendConditionalInputAsync(f.Id, untagged with
        { ExpectedRuntimeEpoch = current.Dialog.RuntimeEpoch }, ct)).Outcome.ShouldBe(ConditionalInputOutcomes.StaleObservation);
        replacementChild.Inputs.ShouldBe(["legacy"]);
    }

    [Test]
    public async Task C680_EveryWriteRechecksTheCurrentDialog()
    {
        await using var f = new Fixture();
        f.Session.RenderDialogScreenForTest(Modal);
        (await f.SendAsync("body")).Outcome.ShouldBe(ConditionalInputOutcomes.ModalBlocked);
        f.Child.Inputs.ShouldBeEmpty();
        f.Session.RenderDialogScreenForTest(Clear);
        (await f.SendAsync("body")).Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        f.Child.Inputs.ShouldBe(["body"]);
        await using var late = new Fixture();
        var raceTailer = new Tailer(late.Id) { BeforeObservation = () => late.Session.RenderDialogScreenForTest(Modal) };
        late.Session.BindChildForTest(late.Child, raceTailer, late.Generation);
        (await late.SendAsync("late evidence read race")).Outcome.ShouldBe(ConditionalInputOutcomes.StaleObservation);
        late.Child.Inputs.ShouldBeEmpty();
        await using var replacement = new Fixture();
        var replacementChild = new Child();
        var replacementSession = new SessionRunnerRuntime.RunnerSession(replacement.Id,
            replacement.Settings, new SessionRunnerEventHub(), NullLogger.Instance);
        replacementSession.BindDialogChildForTest(replacementChild, replacement.Generation, Clear);
        replacement.Runtime.ConditionalInputBeforeWrite = (_, _) =>
        {
            replacement.Runtime.ReplaceTrackedSessionForTest(replacement.Session, replacementSession);
            return Task.CompletedTask;
        };
        (await replacement.SendAsync("replaced-object")).Outcome.ShouldBe(ConditionalInputOutcomes.StaleObservation);
        replacement.Child.Inputs.ShouldBeEmpty();
        replacementChild.Inputs.ShouldBeEmpty();
        await replacement.Session.DisposeAsync();
        await using var startup = new Fixture();
        startup.Session.RenderDialogScreenForTest("Quick safety check: Is this a project you created or one you trust?\n❯ 1. Yes, I trust this folder\n2. No, exit\nEnter to confirm · Esc to cancel");
        var trust = await startup.RequestAsync("1");
        (await startup.Runtime.SendConditionalInputAsync(startup.Id, trust, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.ModalBlocked);
        (await startup.Runtime.SendConditionalInputAsync(startup.Id, trust with { DialogIntent = ClaudeDialogInputIntent.StartupTrust }, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        var arbitrary = await startup.RequestAsync("arbitrary task text");
        (await startup.Runtime.SendConditionalInputAsync(startup.Id, arbitrary with { DialogIntent = ClaudeDialogInputIntent.StartupTrust }, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.ModalBlocked);
        startup.Child.Inputs.ShouldBe(["1"]);
        startup.Session.RenderDialogScreenForTest("Use Fable 5.1 at high effort by default?\n> Keep xhigh\nSwitch Fable 5.1 to high effort");
        var effort = await startup.RequestAsync("\r");
        (await startup.Runtime.SendConditionalInputAsync(startup.Id, effort with { DialogIntent = ClaudeDialogInputIntent.StartupEffortSwitch }, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.ModalBlocked);
        (await startup.Runtime.SendConditionalInputAsync(startup.Id, effort with { DialogIntent = ClaudeDialogInputIntent.StartupEffortKeep }, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        startup.Child.Inputs.ShouldBe(["1", "\r"]);
        f.Session.RenderDialogScreenForTest(Clear);
        var epochRequest = await f.RequestAsync("wrong-epoch");
        (await f.Runtime.SendConditionalInputAsync(f.Id, epochRequest with
        { ExpectedRuntimeEpoch = Guid.NewGuid() }, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.StaleObservation);
        (await f.Runtime.SendConditionalInputAsync(f.Id, epochRequest with
        { ExpectedInputRevision = null }, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.StaleObservation);
        f.Child.Inputs.ShouldBe(["body"]);
        f.Session.RenderDialogScreenForTest(Modal);
        (await f.SendAsync("\r")).Outcome.ShouldBe(ConditionalInputOutcomes.ModalBlocked);
        f.Child.Inputs.ShouldBe(["body"], "the Enter and retry must leave zero bytes");
        (await f.SendAsync("\r")).Outcome.ShouldBe(ConditionalInputOutcomes.ModalBlocked);
        f.Session.RenderDialogScreenForTest(Clear);
        f.Runtime.ConditionalInputBeforeWrite = (_, _) =>
        {
            f.Session.RenderDialogScreenForTest(Modal);
            return Task.CompletedTask;
        };
        (await f.SendAsync("race")).Outcome.ShouldBe(ConditionalInputOutcomes.StaleObservation);
        f.Child.Inputs.ShouldBe(["body"]);
        f.Runtime.ConditionalInputBeforeWrite = null;
        f.Session.RenderDialogScreenForTest("partial");
        (await f.SendAsync("unknown")).Outcome.ShouldBe(ConditionalInputOutcomes.ObservationUnknown);
        var request = await f.RequestAsync("old-generation");
        (await f.Runtime.SendConditionalInputAsync(f.Id, request with
        { ExpectedAcceptedStartedAt = f.Generation.AddSeconds(-1) }, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.GenerationMismatch);
        f.Child.Inputs.ShouldBe(["body"]);
    }

    [Test]
    public async Task C680_InputProofInvalidatesOnWriteFailureAndAdoption()
    {
        await using var f = new Fixture();
        var before = await f.RequestAsync("stale-after-interactive");
        await f.Runtime.SendInputAsync(f.Id, "interactive", CancellationToken.None);
        (await f.Runtime.SendConditionalInputAsync(f.Id, before, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.StaleObservation);
        f.Child.Inputs.ShouldBe(["interactive"]);
        var snapshot = await f.Runtime.GetSnapshotAsync(f.Id, CancellationToken.None);
        snapshot.Dialog.ShouldNotBeNull();
        var revision = snapshot.Dialog.InputRevision;
        f.Child.Fail = true;
        await Should.ThrowAsync<IOException>(() => f.Runtime.SendInputAsync(f.Id, "failed", CancellationToken.None));
        snapshot = await f.Runtime.GetSnapshotAsync(f.Id, CancellationToken.None);
        snapshot.Dialog!.InputRevision.ShouldBeGreaterThan(revision);
        snapshot.Dialog.InputHistoryKnown.ShouldBeFalse();
        f.Child.Fail = false;
        (await f.SendAsync("after-failed")).Outcome.ShouldBe(ConditionalInputOutcomes.ObservationUnknown);
        await using var adopted = new Fixture(adopted: true);
        (await adopted.SendAsync("after-adoption")).Outcome.ShouldBe(ConditionalInputOutcomes.ObservationUnknown);
        adopted.Child.Inputs.ShouldBeEmpty();

        await using var proof = new Fixture();
        var tailer = new Tailer(proof.Id);
        proof.Session.BindChildForTest(proof.Child, tailer, proof.Generation);
        await proof.Runtime.GetSnapshotAsync(proof.Id, CancellationToken.None);
        proof.Clock.Now += TimeSpan.FromMilliseconds(500);
        await proof.Runtime.GetSnapshotAsync(proof.Id, CancellationToken.None);
        var body = new string('a', 220) + " required complete tail";
        (await proof.SendAsync(body)).Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        (await proof.SendAsync("\r")).Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        tailer.Prompt(body[..200]);
        (await proof.Runtime.GetSnapshotAsync(proof.Id, CancellationToken.None)).Dialog!.SubmittedInput.ShouldBeNull();
        tailer.Prompt(body);
        var matched = (await proof.Runtime.GetSnapshotAsync(proof.Id, CancellationToken.None)).Dialog!;
        matched.SubmittedInput.ShouldNotBeNull();
        matched.SubmittedInput.SubmitRevision.ShouldBe(matched.InputRevision);
        matched.SubmittedInput.TranscriptFloor.ShouldBe(0);
        await proof.Runtime.SendInputAsync(proof.Id, "later draft", CancellationToken.None);
        (await proof.Runtime.GetSnapshotAsync(proof.Id, CancellationToken.None)).Dialog!.SubmittedInput.ShouldBeNull();

        // A single empty frame never arms positive custody, even with a complete receipt.
        await using var single = new Fixture();
        var singleTailer = new Tailer(single.Id);
        single.Session.BindChildForTest(single.Child, singleTailer, single.Generation);
        await single.SendAsync(body);
        await single.SendAsync("\r");
        singleTailer.Prompt(body);
        (await single.Runtime.GetSnapshotAsync(single.Id, CancellationToken.None)).Dialog!.SubmittedInput.ShouldBeNull();
    }

    [Test]
    public async Task C1591_AdoptedIdleDraftDialogAndWorkingWriteNothing()
    {
        const string draft = "────────────────────\n❯ Try \"ship the note\"\n────────────────────\n? for shortcuts";
        const string working = "Reading files…\n✻ Working… (esc to interrupt)";
        await using var adopted = new Fixture(adopted: true);
        foreach (var (screen, screenState) in new (string Screen, ProviderDialogState State)[]
        {
            (Clear, ProviderDialogState.Clear),
            (draft, ProviderDialogState.Clear),
            (working, ProviderDialogState.Clear),
            (Modal, ProviderDialogState.Blocked),
        })
        {
            adopted.Session.RenderDialogScreenForTest(screen);
            (await adopted.SendAsync("adopted-" + screenState)).Outcome
                .ShouldBe(ConditionalInputOutcomes.ObservationUnknown);
            var dialog = (await adopted.Runtime.GetSnapshotAsync(adopted.Id, CancellationToken.None)).Dialog!;
            dialog.Adopted.ShouldBeTrue();
            dialog.InputHistoryKnown.ShouldBeFalse();
            dialog.InputUncertain.ShouldBeFalse();
            dialog.State.ShouldBe(ProviderDialogState.Unknown);
            dialog.ScreenState.ShouldBe(screenState);
        }
        adopted.Child.Inputs.ShouldBeEmpty();

        await using var known = new Fixture();
        known.Session.RenderDialogScreenForTest(working);
        (await known.SendAsync("known-working")).Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        known.Child.Inputs.ShouldBe(["known-working"]);
        var workingDialog = (await known.Runtime.GetSnapshotAsync(known.Id, CancellationToken.None)).Dialog!;
        workingDialog.Adopted.ShouldBeFalse();
        workingDialog.InputHistoryKnown.ShouldBeTrue();
        workingDialog.State.ShouldBe(ProviderDialogState.Clear);
        workingDialog.ScreenState.ShouldBe(ProviderDialogState.Clear);

        known.Session.RenderDialogScreenForTest(Modal);
        (await known.SendAsync("known-dialog")).Outcome.ShouldBe(ConditionalInputOutcomes.ModalBlocked);
        known.Child.Inputs.ShouldBe(["known-working"]);
        var blocked = (await known.Runtime.GetSnapshotAsync(known.Id, CancellationToken.None)).Dialog!;
        blocked.State.ShouldBe(ProviderDialogState.Blocked);
        blocked.ScreenState.ShouldBe(ProviderDialogState.Blocked);
        blocked.InputHistoryKnown.ShouldBeTrue();
    }

    // Captured runner-rendered screen of Review 87596cc5, 2026-11-13. The command
    // scrolled the Bash heading off the 30-row terminal; the warning and choices remain.
    [Test]
    public async Task C566_ScrolledUnsafeDeleteDialogOnlyAcceptsNo()
    {
        const string screen = """

               │ S=/tmp/claude-1654/-work-worktrees-task-87596cc5/2e9a8fdb-f4aa-47d6-b0ab-fae74c5ebdfa/scratchpad; cd $S && for m
               │ in m1 m2 m3 m4 m5 m6 m7; do rm -rf $S/$m; cp -r $S/orig $S/$m; done; C=scripts/lib/rc-historical-stream.cs
               │ node -e '
               │ const fs=require("fs");const S=process.argv[1];const C="scripts/lib/rc-historical-stream.cs";
               │ function mut(m,a,b){const p=S+"/"+m+"/"+C;let s=fs.readFileSync(p,"utf8");if(!s.includes(a))throw new Error(m+"
               │ missing");s=s.replace(a,()=>b);fs.writeFileSync(p,s);}
               │ mut("m1","Want(\x27\"\x27); var s = capture ? new StringBuilder() : null;","Want(\x27\"\x27); capture = true;
               │ var s = new StringBuilder();");
               │ mut("m1","if (s.Length >= ScalarLimit / 2) throw Refuse(\"evidence-scalar\");","");
               │ mut("m2","if (s.Length >= ScalarLimit / 2) throw Refuse(\"evidence-scalar\");","");
               │ mut("m3","if (actual.sha256 != entry.sha256 || actual.length != entry.length) throw
               │ Refuse(\"evidence-digest\");","");
               │ mut("m4","if (before != after || before != Inspect(current, root, path) || length != (long)before.Size)","if
               │ (length != (long)before.Size)");
               │ mut("m5","private string? Reason() => stopped ||","private string? Reason() => false && stopped ||");
               │ mut("m6","if (depth > 64) throw Refuse(\"evidence-depth\");","");
               │ mut("m7","DtdProcessing = DtdProcessing.Prohibit","DtdProcessing = DtdProcessing.Parse");
               │ ' $S; for m in m1 m2 m3 m4 m5 m6 m7; do echo "$m: $(diff $S/orig/$C $S/$m/$C | grep -c '^>')"; done
               Run shell command

             │ Dangerous rm operation on possibly-empty variable path: $S/$m in `rm -rf $S/$m` (rewrite it as "${S:?}"/"${m:?}" or
             │ use a literal path)

             Do you want to proceed?
             ❯ 1. Yes
               2. No

             Esc to cancel · Tab to amend
            """;
        await using var f = new Fixture();
        f.Session.RenderDialogScreenForTest(screen);
        var request = await f.RequestAsync("2");
        (await f.Runtime.SendConditionalInputAsync(f.Id, request, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.ModalBlocked, "ordinary input stays blocked");
        foreach (var key in new[] { "1", "2\r", "\r", "task text" })
        {
            request = await f.RequestAsync(key);
            (await f.Runtime.SendConditionalInputAsync(f.Id,
                request with { DialogIntent = ClaudeDialogInputIntent.UnsafeDeleteNo }, CancellationToken.None))
                .Outcome.ShouldBe(ConditionalInputOutcomes.ModalBlocked, key);
        }
        f.Child.Inputs.ShouldBeEmpty();
        request = await f.RequestAsync("2");
        (await f.Runtime.SendConditionalInputAsync(f.Id,
            request with { DialogIntent = ClaudeDialogInputIntent.UnsafeDeleteNo }, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.Written, "exact No with the heading scrolled away");
        f.Child.Inputs.ShouldBe(["2"], "No is one byte with no Enter");

        foreach (var changed in new[]
        {
            screen + "\n" + Clear,
            screen.Replace("Dangerous rm operation on possibly-empty variable path:", "Approve command:"),
            screen.Replace("❯ 1. Yes", "❯ 1. No").Replace("2. No", "2. Yes"),
            screen.Replace("Esc to cancel · Tab to amend", "Enter to confirm"),
            screen.Replace("│ use a literal path)", "unrelated prose"),
        })
        {
            f.Session.RenderDialogScreenForTest(changed);
            request = await f.RequestAsync("2");
            (await f.Runtime.SendConditionalInputAsync(f.Id,
                request with { DialogIntent = ClaudeDialogInputIntent.UnsafeDeleteNo }, CancellationToken.None))
                .Outcome.ShouldBe(ConditionalInputOutcomes.ModalBlocked, "changed or historical modal");
        }
        f.Child.Inputs.ShouldBe(["2"]);
        await using var adopted = new Fixture(adopted: true);
        adopted.Session.RenderDialogScreenForTest(screen);
        request = await adopted.RequestAsync("2");
        (await adopted.Runtime.SendConditionalInputAsync(adopted.Id,
            request with { DialogIntent = ClaudeDialogInputIntent.UnsafeDeleteNo }, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.ObservationUnknown);
        adopted.Child.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C1875_CommandPreviewWarningDoesNotAuthorizeNo()
    {
        // Review b2cb1533: the heading and description have both scrolled away.
        // These last command-preview rows contain the warning text, two columns
        // to the right of the real question. There is no non-box separator.
        var screen = string.Join("\n", Enumerable.Repeat("    │ printf 'command preview'", 24)) + "\n"
            + "    │ Dangerous rm operation on possibly-empty variable path: $S/$m in `rm -rf\n"
            + "    │ $S/$m`\n"
            + "  Do you want to proceed?\n  ❯ 1. Yes\n    2. No\n  Esc to cancel · Tab to amend";
        await using var f = new Fixture();
        f.Session.RenderDialogScreenForTest(screen);
        var request = await f.RequestAsync("2");
        (await f.Runtime.SendConditionalInputAsync(f.Id,
            request with { DialogIntent = ClaudeDialogInputIntent.UnsafeDeleteNo }, CancellationToken.None))
            .Outcome.ShouldBe(ConditionalInputOutcomes.ModalBlocked, "command text is not a warning box");
        f.Child.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C1875_AlignedWarningsAndOtherDialogsRemainDistinct()
    {
        const string warning = "│ Dangerous rm operation on possibly-empty variable path: $S/$m in `rm -rf\n"
            + "│ $S/$m`\n";
        const string choices = "Do you want to proceed?\n❯ 1. Yes\n  2. No\nEsc to cancel · Tab to amend";
        var aligned = "  │ printf 'command preview'\n" + warning + choices;
        foreach (var column in new[] { 0, 2, 5 })
        {
            await using var f = new Fixture();
            var indent = new string(' ', column);
            var screen = string.Join("\n", aligned.Split('\n').Select(line => indent + line));
            f.Session.RenderDialogScreenForTest(screen);
            var request = await f.RequestAsync("2");
            (await f.Runtime.SendConditionalInputAsync(f.Id,
                request with { DialogIntent = ClaudeDialogInputIntent.UnsafeDeleteNo }, CancellationToken.None))
                .Outcome.ShouldBe(ConditionalInputOutcomes.Written, "aligned warning without heading or description");
            f.Child.Inputs.ShouldBe(["2"], "No remains one byte without Enter");
        }

        var cases = new (string Name, string Screen)[]
        {
            ("trust", "Quick safety check: Is this a project you created or one you trust?\n❯ 1. Yes, I trust this folder\n2. No, exit\nEnter to confirm · Esc to cancel"),
            ("plan approval", "Ready to code?\n❯ 1. Yes, clear context and auto-accept edits\n2. Yes, and manually approve edits\n3. No, keep planning\nEsc to cancel"),
            ("login", "Login expired · Please run /login"),
            ("two-option Bash", "Bash command\n  │ pwd\nRun shell command\n│ Compound command contains cd\n" + choices),
            ("three-option Bash", "Bash command\n  │ pwd\nRun shell command\n" + choices.Replace("Esc to cancel", "  3. No, and tell Claude what to do differently\nEsc to cancel")),
            ("three-option unsafe delete", aligned.Replace("Esc to cancel", "  3. No, and tell Claude what to do differently\nEsc to cancel")),
            ("unboxed warning", aligned.Replace("│ Dangerous", "Dangerous")),
            ("command contains warning with description", "Bash command\n  " + warning.Replace("\n│", "\n  │") + "Run shell command\n" + choices),
            ("warning left of question", aligned.Replace("Do you want to proceed?", "  Do you want to proceed?")),
        };
        foreach (var row in cases)
        {
            await using var f = new Fixture();
            f.Session.RenderDialogScreenForTest(row.Screen);
            var request = await f.RequestAsync("2");
            (await f.Runtime.SendConditionalInputAsync(f.Id,
                request with { DialogIntent = ClaudeDialogInputIntent.UnsafeDeleteNo }, CancellationToken.None))
                .Outcome.ShouldBe(ConditionalInputOutcomes.ModalBlocked, row.Name);
            f.Child.Inputs.ShouldBeEmpty(row.Name);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "c680-" + Guid.NewGuid().ToString("N"));
        public Guid Id { get; } = Guid.NewGuid();
        public DateTime Generation { get; } = SessionGeneration.Normalize(DateTime.UtcNow);
        public SessionRunnerRuntime Runtime { get; }
        public SessionRunnerRuntime.RunnerSession Session { get; }
        public Child Child { get; } = new();
        public SessionRunnerSettings Settings { get; }
        public Clock Clock { get; } = new();
        public Fixture(bool adopted = false)
        {
            var settings = new SessionRunnerSettings { SessionLogPath = _root, CpuWatchdogEnabled = false };
            Settings = settings;
            Runtime = new(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance, timeProvider: Clock);
            Session = new(Id, settings, new SessionRunnerEventHub(), NullLogger.Instance);
            Session.BindDialogChildForTest(Child, Generation, Clear, adopted);
            Runtime.Track(Session);
        }
        public async Task<RunnerConditionalInputRequest> RequestAsync(string input)
        {
            var s = await Runtime.GetSnapshotAsync(Id, CancellationToken.None);
            return new(Generation, s.LastSequence, input, true, s.Dialog?.InputRevision ?? 0, s.Dialog?.RuntimeEpoch);
        }
        public async Task<RunnerConditionalInputResult> SendAsync(string input) =>
            await Runtime.SendConditionalInputAsync(Id, await RequestAsync(input), CancellationToken.None);
        public string WriteTranscript(string content, string name = "transcript.jsonl")
        {
            Directory.CreateDirectory(_root);
            var path = Path.Combine(_root, name);
            File.WriteAllText(path, content);
            return path;
        }
        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Tailer(Guid id) : ITranscriptTailer
    {
        public Action? BeforeObservation { get; init; }
        public Task<TerminalTranscriptObservation> ObserveTerminalSeatAsync(CancellationToken ct)
        {
            BeforeObservation?.Invoke();
            return Task.FromResult(new TerminalTranscriptObservation(TerminalTranscriptReadStatus.Unbound, TerminalTranscriptVerdict.Unknown));
        }
        private RunnerTranscriptDto _snapshot = new(id, [], 0,
            Readiness: new("Ready", "fixture-bound-file", 0, 0));
        public string? BoundTranscriptPath => "/owned/conversation.jsonl";
        public string? NativeBindingIdentity => "native-file-conversation";
        public string? BindHow => "exact";
        public string? UnboundReason => null;
        public void Prompt(string text) =>
            _snapshot = _snapshot with { Entries = [CreatePrompt(1, text)], LastSequence = 1 };
        public void SetReadiness(string status) =>
            _snapshot = _snapshot with { Readiness = _snapshot.Readiness! with { Status = status } };
        private RunnerTranscriptEvent CreatePrompt(long sequence, string text) =>
            new(id, sequence, TranscriptKinds.UserPrompt, Guid.NewGuid().ToString("N"), null, DateTimeOffset.UtcNow,
                "user", text, null, null, null, null, null);
        public int SnapshotCount { get; private set; }
        public int SequenceReads { get; private set; }
        public int PageReads { get; private set; }
        public int NativeReads { get; private set; }
        public long LastSequence
        {
            get
            {
                SequenceReads++;
                return _snapshot.LastSequence;
            }
        }
        public NativeArmTranscriptObservation ObserveNativeArmTranscript(NativeArmReceiptBinding? enterBinding = null)
        {
            NativeReads++;
            return new(id, _snapshot.LastSequence, null, _snapshot.Readiness!);
        }
        public RunnerTranscriptDto Snapshot()
        {
            SnapshotCount++;
            return _snapshot;
        }
        public RunnerTranscriptDto SnapshotPage(long since, TranscriptPageFormat format)
        {
            PageReads++;
            return TranscriptEntries.Page(_snapshot, _snapshot.Entries, since, format);
        }
        public void Start() { }
        public void NotifyChildExited() { }
        public void NotifyClaimRevoked(string path, Guid newOwner) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Child : ISessionChild
    {
        public List<string> Inputs { get; } = [];
        public bool Fail { get; set; }
        public Task WriteAsync(string input, CancellationToken ct)
        {
            if (Fail) throw new IOException("controlled backend failure");
            Inputs.Add(input);
            return Task.CompletedTask;
        }
        public Task<ChildStarted> LaunchAsync(RunnerLaunchRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task ResizeAsync(int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> KillAsync(CancellationToken ct) => Task.FromResult(false);
        public Task<ChildScreen?> ReadScreenAsync(CancellationToken ct) => Task.FromResult<ChildScreen?>(null);
        public event Action<ChildExit>? Exited { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
