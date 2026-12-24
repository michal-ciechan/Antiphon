using System.Reflection;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>CARD-2164: a rebased instance overlay is a three-way merge, not a blind re-apply.</summary>
[Category("Unit")]
public class ReviewWorkflowOverlayReMergeTests
{
    [Test]
    public void C2164_Override_both_sides_is_a_conflict()
    {
        var graph = ReviewWorkflowYaml.LoadDefault();
        var oldBase = WithDescription(graph, "publish", "old upstream");
        var newBase = WithDescription(graph, "publish", "new upstream");
        var prefix = oldBase.Hash()[..12];

        var result = ReviewWorkflowOverlayReMerge.Classify(oldBase, newBase, Override(prefix, "instance"));
        result.Conflicts.ShouldContain("override: 'publish.description' changed on the default and in the overlay");
        result.Effective.ShouldBeNull();

        var set = ReviewWorkflowOverlayReMerge.Classify(oldBase, newBase,
            $"extends: pr-review@{prefix}\nset:\n  \"publish.description\": instance\n");
        set.Conflicts.ShouldContain("set: 'publish.description' changed on the default and in the overlay");
        set.Effective.ShouldBeNull();

        var missing = ReviewWorkflowOverlayReMerge.Classify(null, newBase, Override(prefix, "instance"));
        missing.Conflicts.ShouldContain(NotStored(prefix));
        missing.Effective.ShouldBeNull();

        var twoRows = new StoredWorkflowDefault[]
        {
            new(graph.Name, prefix + new string('1', 52), oldBase),
            new(graph.Name, prefix + new string('2', 52), oldBase),
        };
        var two = ReviewWorkflowOverlayReMerge.Classify(
            ReviewWorkflowOverlayReMerge.StoredOldBase(prefix, graph.Name, twoRows), newBase, Override(prefix, "instance"));
        two.Conflicts.ShouldContain(NotStored(prefix));
        two.Effective.ShouldBeNull();

        const string ShortPrefix = "abc";
        var shortRows = new StoredWorkflowDefault[] { new(graph.Name, ShortPrefix + new string('a', 61), oldBase) };
        var shortResult = ReviewWorkflowOverlayReMerge.Classify(
            ReviewWorkflowOverlayReMerge.StoredOldBase(ShortPrefix, graph.Name, shortRows), newBase, Override(ShortPrefix, "instance"));
        shortResult.Conflicts.ShouldContain(NotStored(ShortPrefix));
        shortResult.Effective.ShouldBeNull();

        const string MixedPrefix = "0123456789ag";
        var mixedRows = new StoredWorkflowDefault[] { new(graph.Name, MixedPrefix + new string('a', 52), oldBase) };
        var mixed = ReviewWorkflowOverlayReMerge.Classify(
            ReviewWorkflowOverlayReMerge.StoredOldBase(MixedPrefix, graph.Name, mixedRows), newBase, Override(MixedPrefix, "instance"));
        mixed.Conflicts.ShouldContain(NotStored(MixedPrefix));
        mixed.Effective.ShouldBeNull();

        var description = graph.Node("publish")!.Description;
        var oldRun = WithRun(graph, "publish", "Publish");
        var newRun = WithRun(graph, "publish", "RecordBaseDrift");
        var runOnly = ReviewWorkflowOverlayReMerge.Classify(oldRun, newRun,
            $"extends: pr-review@{oldRun.Hash()[..12]}\noverride:\n  publish: {{ description: \"{description}\" }}\n");
        runOnly.Conflicts.ShouldBeEmpty();
        runOnly.Effective.ShouldNotBeNull();
        runOnly.Effective!.Node("publish")!.Run.ShouldBe("RecordBaseDrift");

        var replaced = ReviewWorkflowOverlayReMerge.Classify(oldBase, newBase,
            $"extends: pr-review@{prefix}\nreplace:\n  publish: {{ kind: code, run: Publish, description: replaced }}\n");
        replaced.Conflicts.ShouldNotContain(conflict => conflict.Contains("changed on the default and in the overlay", StringComparison.Ordinal));
        replaced.Effective.ShouldNotBeNull();
    }

    /// <summary>CARD-2164: the gate records method, confidence and approver, and a second intake of the same key does not apply again.</summary>
    [Test]
    public async Task C2164_ReMerge_gate_records_method_confidence_and_approver()
    {
        var mechanical = Harness.Open();
        var first = await mechanical.Gate.IntakeAsync(mechanical.RunOnly(), null, CancellationToken.None);
        first.Graph.ShouldNotBeNull();
        mechanical.Agent.Calls.ShouldBe(0);
        var mechanicalPin = mechanical.Ledger.Pins.ShouldHaveSingleItem();
        mechanicalPin.Action.ShouldBe("Accepted");
        mechanicalPin.MergeMethod.ShouldBe("mechanical");
        mechanicalPin.MergeConfidence.ShouldBe(1d);
        mechanicalPin.Actor.ShouldBe("antiphon:workflow-overlay");
        mechanicalPin.SourceName.ShouldBe("workflow-overlay");
        mechanicalPin.NewHash.ShouldNotBeNullOrWhiteSpace();
        var again = await mechanical.Gate.IntakeAsync(mechanical.RunOnly(), null, CancellationToken.None);
        mechanical.Ledger.Pins.Count.ShouldBe(1);
        mechanical.Ledger.Revisions.ShouldBe(1);
        mechanical.Agent.Calls.ShouldBe(0);
        again.Graph.ShouldNotBeNull();
        again.Graph!.Hash().ShouldBe(mechanicalPin.NewHash);

        var low = Harness.Open();
        low.Agent.Confidence = 0.5;
        low.Agent.Conflicts = [];
        low.Agent.Files = new Dictionary<string, string> { ["workflow-overlay.yaml"] = Applying("agent low") };
        var lowResult = await low.Gate.IntakeAsync(low.BothSides(), null, CancellationToken.None);
        lowResult.Graph.ShouldBeNull();
        var lowPin = low.Ledger.Pins.ShouldHaveSingleItem();
        lowPin.Action.ShouldBe("Pending");
        lowPin.NewHash.ShouldBeNull();
        lowPin.Actor.ShouldBeNullOrWhiteSpace();
        lowPin.MergeMethod.ShouldBe("agent");
        // CARD-2423: a proposal held pending for low confidence names the confidence and the bar, beside the conflict list.
        lowPin.MergeConfidence.ShouldBe(0.5);
        lowPin.Note.ShouldNotBeNull().ShouldContain("confidence 0.50 < 0.80 (Review:Layers:MergeMinConfidence)");
        lowPin.Note.ShouldContain("'publish.description' changed on the default and in the overlay");

        var high = Harness.Open();
        high.Agent.Confidence = 0.95;
        high.Agent.Conflicts = [];
        high.Agent.Files = new Dictionary<string, string> { ["workflow-overlay.yaml"] = Applying("agent tune") };
        var highResult = await high.Gate.IntakeAsync(high.BothSides(), null, CancellationToken.None);
        highResult.Graph.ShouldNotBeNull();
        var highPin = high.Ledger.Pins.ShouldHaveSingleItem();
        highPin.Action.ShouldBe("Accepted");
        highPin.Actor.ShouldBe("antiphon:agent-remerge");
        highPin.NewHash.ShouldNotBeNullOrWhiteSpace();
        highPin.MergeMethod.ShouldBe("agent");
        highPin.DraftOrigin.ShouldBe("agent-remerge");

        var copy = Harness.Open();
        copy.Agent.Confidence = 0.99;
        copy.Agent.Conflicts = [];
        copy.Agent.Files = new Dictionary<string, string> { ["pr-review.yaml"] = "name: pr-review\n" };
        var copyResult = await copy.Gate.IntakeAsync(copy.BothSides(), null, CancellationToken.None);
        copyResult.Graph.ShouldBeNull();
        var copyPin = copy.Ledger.Pins.ShouldHaveSingleItem();
        copyPin.Action.ShouldBe("Pending");
        copyPin.Note.ShouldNotBeNull();
        copyPin.Note.ShouldContain("the proposal must be an overlay, not a copy of the default");
        copyPin.Note.ShouldNotContain("MergeMinConfidence");

        var edited = Harness.Open();
        edited.Agent.Confidence = 0.5;
        edited.Agent.Conflicts = [];
        edited.Agent.Files = new Dictionary<string, string> { ["workflow-overlay.yaml"] = Applying("agent low") };
        await edited.Gate.IntakeAsync(edited.BothSides(), null, CancellationToken.None);
        await edited.Gate.AcceptAsync(new ReviewSourceDecisionRequest(edited.Current.Hash(), Draft: Applying("person tune")), CancellationToken.None);
        var editedPin = edited.Ledger.Pins.ShouldHaveSingleItem();
        editedPin.Action.ShouldBe("Accepted");
        editedPin.DraftOrigin.ShouldBe("edited");
        editedPin.Actor.ShouldBe("ops");

        var rejected = Harness.Open();
        var opened = await rejected.Gate.IntakeAsync(rejected.BothSides(), null, CancellationToken.None);
        opened.Graph.ShouldBeNull();
        rejected.Agent.Calls.ShouldBe(1);
        var invalid = await Should.ThrowAsync<ValidationException>(() => rejected.Gate.AcceptAsync(
            new ReviewSourceDecisionRequest(rejected.Current.Hash(), Draft: "extends: pr-review\noverride:\n  renamed-upstream: { description: x }\n"),
            CancellationToken.None));
        invalid.Code.ShouldBe("review_overlay_remerge_invalid");
        rejected.Ledger.Pins.ShouldHaveSingleItem().Action.ShouldBe("Pending");
        await rejected.Gate.RejectAsync(new ReviewSourceDecisionRequest(rejected.Current.Hash()), CancellationToken.None);
        var afterReject = await rejected.Gate.IntakeAsync(rejected.BothSides(), null, CancellationToken.None);
        afterReject.Graph.ShouldBeNull();
        rejected.Agent.Calls.ShouldBe(1);
        rejected.Ledger.Pins.Count.ShouldBe(1);
        rejected.Ledger.Pins[0].Action.ShouldBe("Rejected");

        var anchor = Harness.Open();
        var anchorResult = await anchor.Gate.IntakeAsync(
            "extends: pr-review\noverride:\n  renamed-upstream: { description: x }\n", null, CancellationToken.None);
        anchorResult.Graph.ShouldBeNull();
        anchor.Ledger.Pins.Count.ShouldBe(0);
        anchor.Ledger.Revisions.ShouldBe(0);

        var matched = Harness.Open();
        var matchedYaml = $"extends: pr-review@{matched.Current.Hash()}\noverride:\n  publish: {{ description: matched }}\n";
        await matched.Gate.IntakeAsync(matchedYaml, null, CancellationToken.None);
        matched.Ledger.Pins.Count.ShouldBe(0);
        matched.Ledger.Revisions.ShouldBe(1);
        await matched.Gate.IntakeAsync(matchedYaml, null, CancellationToken.None);
        matched.Ledger.Pins.Count.ShouldBe(0);
        matched.Ledger.Revisions.ShouldBe(1);

        var unknown = Harness.Open();
        var unknownResult = await unknown.Gate.IntakeAsync(
            $"extends: pr-review@{unknown.Old.Hash()[..12]}\noverride:\n  publish: {{ run: NotARegisteredStep }}\n", null, CancellationToken.None);
        unknownResult.Graph.ShouldBeNull();
        var unknownPin = unknown.Ledger.Pins.ShouldHaveSingleItem();
        unknownPin.Action.ShouldBe("Pending");
        unknownPin.NewHash.ShouldBeNull();

        var thrown = Harness.Open();
        thrown.Agent.Throw = new InvalidOperationException("merge failed");
        await Should.NotThrowAsync(() => thrown.Gate.IntakeAsync(thrown.BothSides(), null, CancellationToken.None));
        var thrownPin = thrown.Ledger.Pins.ShouldHaveSingleItem();
        thrownPin.Action.ShouldBe("Pending");
        thrownPin.MergeMethod.ShouldBe("agent");

        var nobody = Harness.Open(withAgent: false);
        await Should.NotThrowAsync(() => nobody.Gate.IntakeAsync(nobody.BothSides(), null, CancellationToken.None));
        var nobodyPin = nobody.Ledger.Pins.ShouldHaveSingleItem();
        nobodyPin.Action.ShouldBe("Pending");
        nobodyPin.MergeMethod.ShouldBeNull();
        nobody.Agent.Calls.ShouldBe(0);

        var moved = Harness.Open();
        await moved.Gate.IntakeAsync(moved.BothSides(), null, CancellationToken.None);
        var toSha = moved.Current.Hash();
        moved.Ledger.Move(new string('a', 64));
        var movedError = await Should.ThrowAsync<ConflictException>(() => moved.Gate.AcceptAsync(
            new ReviewSourceDecisionRequest(toSha, Draft: moved.BothSides()), CancellationToken.None));
        movedError.Code.ShouldBe("review_overlay_remerge_base_moved");
        moved.Ledger.Pins.ShouldHaveSingleItem().Action.ShouldBe("Pending");

        var closed = Harness.Open();
        var closedError = await Should.ThrowAsync<ConflictException>(() => closed.Gate.AcceptAsync(
            new ReviewSourceDecisionRequest(closed.Current.Hash(), Draft: "extends: pr-review\n"), CancellationToken.None));
        closedError.Code.ShouldBe("review_overlay_remerge_not_open");

        var overlap = Harness.Open();
        var overlapYaml = overlap.BothSides();
        await Task.WhenAll(
            overlap.Gate.IntakeAsync(overlapYaml, null, CancellationToken.None),
            overlap.Gate.IntakeAsync(overlapYaml, null, CancellationToken.None));
        overlap.Ledger.Pins.Count.ShouldBe(1);
        overlap.Admission.Entries.ShouldBe(2);
        overlap.Ledger.OutsideReads.ShouldBe(0);
        overlap.Agent.Calls.ShouldBe(1);

        // A proposal that edits a gate's decisions still validates, so only the gate rule keeps it pending.
        var gateEdit = Harness.Open();
        gateEdit.Agent.Confidence = 0.95;
        gateEdit.Agent.Conflicts = [];
        gateEdit.Agent.Files = new Dictionary<string, string> { ["workflow-overlay.yaml"] = GateDecisions(null) };
        var gateEditResult = await gateEdit.Gate.IntakeAsync(gateEdit.BothSides(), null, CancellationToken.None);
        gateEditResult.Graph.ShouldBeNull();
        var gateEditPin = gateEdit.Ledger.Pins.ShouldHaveSingleItem();
        gateEditPin.Action.ShouldBe("Pending");
        gateEditPin.Note.ShouldNotBeNull().ShouldContain("human-approve");

        var lockedEdit = Harness.Open(lockNodes: ["human-approve"]);
        lockedEdit.Agent.Confidence = 0.95;
        lockedEdit.Agent.Conflicts = [];
        lockedEdit.Agent.Files = new Dictionary<string, string> { ["workflow-overlay.yaml"] = GateDecisions(null) };
        var lockedEditResult = await lockedEdit.Gate.IntakeAsync(lockedEdit.BothSides(), null, CancellationToken.None);
        lockedEditResult.Graph.ShouldBeNull();
        var lockedEditPin = lockedEdit.Ledger.Pins.ShouldHaveSingleItem();
        lockedEditPin.Action.ShouldBe("Pending");
        lockedEditPin.Note.ShouldNotBeNull().ShouldContain("human-approve");
        lockedEditPin.Note.ShouldContain("locked");

        var acceptGate = Harness.Open();
        await acceptGate.Gate.IntakeAsync(acceptGate.BothSides(), null, CancellationToken.None);
        var acceptGateError = await Should.ThrowAsync<ValidationException>(() => acceptGate.Gate.AcceptAsync(
            new ReviewSourceDecisionRequest(acceptGate.Current.Hash(), Draft: GateDecisions(null)), CancellationToken.None));
        acceptGateError.Code.ShouldBe("review_overlay_remerge_invalid");
        acceptGate.Ledger.Pins.ShouldHaveSingleItem().Action.ShouldBe("Pending");

        var acceptLock = Harness.Open(lockNodes: ["publish"]);
        await acceptLock.Gate.IntakeAsync(acceptLock.BothSides(), null, CancellationToken.None);
        var acceptLockError = await Should.ThrowAsync<ValidationException>(() => acceptLock.Gate.AcceptAsync(
            new ReviewSourceDecisionRequest(acceptLock.Current.Hash(), Draft: Applying("locked tune")), CancellationToken.None));
        acceptLockError.Code.ShouldBe("review_overlay_remerge_invalid");
        acceptLock.Ledger.Pins.ShouldHaveSingleItem().Action.ShouldBe("Pending");

        var mechanicalGate = Harness.Open();
        var mechanicalGateResult = await mechanicalGate.Gate.IntakeAsync(
            GateDecisions(mechanicalGate.Old.Hash()[..12]), null, CancellationToken.None);
        mechanicalGateResult.Graph.ShouldBeNull();
        var mechanicalGatePin = mechanicalGate.Ledger.Pins.ShouldHaveSingleItem();
        mechanicalGatePin.Action.ShouldBe("Pending");
        mechanicalGatePin.Note.ShouldNotBeNull().ShouldContain("human-approve");

        var mechanicalLock = Harness.Open(lockNodes: ["publish"]);
        var mechanicalLockResult = await mechanicalLock.Gate.IntakeAsync(mechanicalLock.RunOnly(), null, CancellationToken.None);
        mechanicalLockResult.Graph.ShouldBeNull();
        var mechanicalLockPin = mechanicalLock.Ledger.Pins.ShouldHaveSingleItem();
        mechanicalLockPin.Action.ShouldBe("Pending");
        mechanicalLockPin.Note.ShouldNotBeNull().ShouldContain("publish");
        mechanicalLockPin.Note.ShouldContain("locked");

        // Added gate, inserted gate, and a retargeted gate edge still validate. The note names the node or the edge ends, not the overlay text.
        await AssertGateChangeStaysPending(AddedGate, "side-gate");
        await AssertGateChangeStaysPending(InsertedGate, "hop-gate");
        await AssertGateChangeStaysPending(RetargetedGate, "human-approve", "merge-gate");
        // A new label between the same gate ends is a different edge. A description on that edge is not named.
        await AssertGateChangeStaysPending(RelabelledGate, "human-approve", "merge-gate");
        // A node that is not a gate on the base and is a gate once applied.
        await AssertGateChangeStaysPending(KindBecomesGate, "record-drift");

        var described = Harness.Open();
        var describedResult = await described.Gate.IntakeAsync(DescriptionOnlyGateEdge(described.Old.Hash()[..12]), null, CancellationToken.None);
        describedResult.Graph.ShouldNotBeNull();
        described.Ledger.Pins.ShouldHaveSingleItem().Action.ShouldBe("Accepted");

        var nongate = Harness.Open();
        var nongateResult = await nongate.Gate.IntakeAsync(NonGateLimit(nongate.Old.Hash()[..12]), null, CancellationToken.None);
        nongateResult.Graph.ShouldNotBeNull();
        nongate.Ledger.Pins.ShouldHaveSingleItem().Action.ShouldBe("Accepted");

        var removed = Harness.Open();
        var removedResult = await removed.Gate.IntakeAsync(RemovedGate(removed.Old.Hash()[..12]), null, CancellationToken.None);
        removedResult.Graph.ShouldBeNull();
        var removedPin = removed.Ledger.Pins.ShouldHaveSingleItem();
        removedPin.Action.ShouldBe("Pending");
        removedPin.NewHash.ShouldBeNull();
        removedPin.Note.ShouldNotBeNull().ShouldContain("gate node 'human-review'");
        removedPin.Note.ShouldNotContain("extra");
    }

    /// <summary>Guard the optional ReviewService parameters through CARD-2554's poller and the getting-started guidance.</summary>
    [Test]
    public void C2164_ReviewService_trailing_parameters_and_getting_started_sentences()
    {
        var parameters = typeof(ReviewService).GetConstructors().Single().GetParameters();
        var trailing = parameters[^10..];
        // GitHub #333: the polling settings (the behind-run checks throttle); GitHub #344: then the ignore store and the queue settings;
        // GitHub #346: then the author resolver; then the visits ("since you were here").
        trailing.Select(parameter => parameter.Name).ShouldBe(
            ["overlayMergeAgent", "overlayLayers", "activation", "activationInputs", "poller", "polling", "ignores", "queueSettings", "authors", "visits"]);
        var completions = parameters.Single(parameter => parameter.Name == "completions");
        completions.Position.ShouldBeLessThan(trailing[0].Position);
        foreach (var optional in trailing.Prepend(completions))
        {
            optional.IsOptional.ShouldBeTrue();
            optional.HasDefaultValue.ShouldBeTrue();
            optional.DefaultValue.ShouldBeNull();
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        dir.ShouldNotBeNull();
        var text = File.ReadAllText(Path.Combine(dir!.FullName, "docs", "features", "012-review-engine", "getting-started.md"));
        text.ShouldContain("bundle is read when `Review:Layers` is on");
        text.ShouldContain("a conflict or a low-confidence agent merge opens a gate (approve, edit, or reject)");
        text.ShouldContain("ReviewSourcePinEvent");
        text.ShouldContain("and there is no pull request");
        text.ShouldContain(ReviewCommandAdmissionTests.GettingStartedSentence);
        text.ShouldNotContain("custom command node is still not built");
        text.ShouldContain("Saving workflow edits from the UI");
        text.ShouldNotContain("only checks/ is read");
        text.ShouldNotContain("only `checks/` is read");
    }

    private static string Applying(string description) =>
        $"extends: pr-review\noverride:\n  publish: {{ description: \"{description}\" }}\n";

    /// <summary>Drops <c>close</c> from <c>human-approve</c>. The remaining decisions still match its edges, so the graph validates.</summary>
    private static string GateDecisions(string? prefix)
    {
        var extends = prefix is null ? "extends: pr-review" : $"extends: pr-review@{prefix}";
        return $"{extends}\nset:\n  \"human-approve.decisions\": [approve, another-round]\n";
    }

    private static string Extends(string? prefix) =>
        prefix is null ? "extends: pr-review" : $"extends: pr-review@{prefix}";

    /// <summary>A gate the base does not have. <c>close</c> is terminal, so the node needs no edge.</summary>
    private static string AddedGate(string? prefix) =>
        $$"""
        {{Extends(prefix)}}
        add:
          nodes:
            side-gate: { kind: gate, queue: owning-team, decisions: [close], description: "extra" }
        """;

    /// <summary>A gate on the approve hop. The unlabelled continuation is the approve route.</summary>
    private static string InsertedGate(string? prefix) =>
        $$"""
        {{Extends(prefix)}}
        insert:
          - node: hop-gate
            between: "human-approve[approve] -> merge-gate"
            definition: { kind: gate, queue: owning-team, decisions: [approve, close], description: "extra" }
        """;

    /// <summary>
    /// The approve route skips <c>merge-gate</c> and goes to <c>base-moved</c>, which already follows that gate.
    /// <c>publish</c> does not validate here: collate must precede it on every path.
    /// </summary>
    private static string RetargetedGate(string? prefix) =>
        $$"""
        {{Extends(prefix)}}
        removeEdges: ["human-approve[approve] -> merge-gate"]
        add:
          edges:
            - { edge: "human-approve[approve] -> base-moved", description: "extra" }
        """;

    /// <summary>The same two gate ends, with a different label. Approve still has that route.</summary>
    private static string RelabelledGate(string? prefix) =>
        $$"""
        {{Extends(prefix)}}
        removeEdges: ["human-approve[approve] -> merge-gate"]
        add:
          edges:
            - { edge: "human-approve[approve|close] -> merge-gate", description: "extra" }
        """;

    /// <summary>The same gate edge, with only its description changed.</summary>
    private static string DescriptionOnlyGateEdge(string? prefix) =>
        $$"""
        {{Extends(prefix)}}
        removeEdges: ["human-approve[approve] -> merge-gate"]
        add:
          edges:
            - { edge: "human-approve[approve] -> merge-gate", description: "extra" }
        """;

    /// <summary>A wait-to-code edge whose only change is its iteration limit.</summary>
    private static string NonGateLimit(string? prefix) =>
        $$"""
        {{Extends(prefix)}}
        removeEdges: ["await-fixes[push|recheck] -> intake"]
        add:
          edges:
            - { edge: "await-fixes[push|recheck] -> intake", maxIterations: 21 }
        """;

    /// <summary><c>human-review</c> leaves the graph. <c>route</c> keeps its round-limit hop.</summary>
    private static string RemovedGate(string? prefix) =>
        $$"""
        {{Extends(prefix)}}
        remove: [human-review]
        add:
          edges: ["route[bot-round-limit] -> human-approve"]
        """;

    /// <summary>A code node becomes a gate. Its edges stay.</summary>
    private static string KindBecomesGate(string? prefix) =>
        $$"""
        {{Extends(prefix)}}
        replace:
          record-drift: { kind: gate, queue: owning-team, decisions: [close], description: "extra" }
        """;

    private static async Task AssertGateChangeStaysPending(Func<string?, string> overlay, params string[] named)
    {
        var proposed = Harness.Open();
        proposed.Agent.Confidence = 0.95;
        proposed.Agent.Conflicts = [];
        proposed.Agent.Files = new Dictionary<string, string> { ["workflow-overlay.yaml"] = overlay(null) };
        var proposedResult = await proposed.Gate.IntakeAsync(proposed.BothSides(), null, CancellationToken.None);
        proposedResult.Graph.ShouldBeNull();
        proposed.Ledger.Revisions.ShouldBe(0);
        var proposedPin = proposed.Ledger.Pins.ShouldHaveSingleItem();
        proposedPin.Action.ShouldBe("Pending");
        proposedPin.NewHash.ShouldBeNull();
        AssertGateSentence(proposedPin.Note, named);

        var mechanical = Harness.Open();
        var mechanicalResult = await mechanical.Gate.IntakeAsync(overlay(mechanical.Old.Hash()[..12]), null, CancellationToken.None);
        mechanicalResult.Graph.ShouldBeNull();
        mechanical.Ledger.Revisions.ShouldBe(0);
        var mechanicalPin = mechanical.Ledger.Pins.ShouldHaveSingleItem();
        mechanicalPin.Action.ShouldBe("Pending");
        mechanicalPin.NewHash.ShouldBeNull();
        AssertGateSentence(mechanicalPin.Note, named);

        var accept = Harness.Open();
        await accept.Gate.IntakeAsync(accept.BothSides(), null, CancellationToken.None);
        var error = await Should.ThrowAsync<ValidationException>(() => accept.Gate.AcceptAsync(
            new ReviewSourceDecisionRequest(accept.Current.Hash(), Draft: overlay(null)), CancellationToken.None));
        error.Code.ShouldBe("review_overlay_remerge_invalid");
        // The 3-argument ValidationException keeps the generic Message and puts the sentence on the field.
        var field = error.Errors["draft"].ShouldHaveSingleItem();
        AssertGateSentence(field, named);
        var acceptPin = accept.Ledger.Pins.ShouldHaveSingleItem();
        acceptPin.Action.ShouldBe("Pending");
        accept.Ledger.Revisions.ShouldBe(0);
    }

    private static void AssertGateSentence(string? note, IReadOnlyList<string> named)
    {
        note.ShouldNotBeNull();
        note!.Length.ShouldBeLessThanOrEqualTo(2000);
        note.ShouldNotContain("extra");
        foreach (var name in named)
            note.ShouldContain(name);
    }

    private static string Override(string prefix, string description) =>
        $"extends: pr-review@{prefix}\noverride:\n  publish: {{ description: {description} }}\n";

    private static string NotStored(string prefix) =>
        $"The overlay extends pr-review@{prefix} and that default is not stored, so the re-merge cannot see the old base.";

    private static WorkflowDefinition WithDescription(WorkflowDefinition graph, string nodeId, string description) =>
        graph with { Nodes = graph.Nodes.Select(node => node.Id == nodeId ? node with { Description = description } : node).ToList() };

    private static WorkflowDefinition WithRun(WorkflowDefinition graph, string nodeId, string run) =>
        graph with { Nodes = graph.Nodes.Select(node => node.Id == nodeId ? node with { Run = run } : node).ToList() };

    private sealed class Harness
    {
        private Harness(WorkflowDefinition oldBase, WorkflowDefinition current, MemoryLedger ledger, FakeAgent agent, RecordingAdmission admission, ReviewWorkflowOverlayReMerge gate)
        {
            Old = oldBase;
            Current = current;
            Ledger = ledger;
            Agent = agent;
            Admission = admission;
            Gate = gate;
        }

        public WorkflowDefinition Old { get; }

        public WorkflowDefinition Current { get; }

        public MemoryLedger Ledger { get; }

        public FakeAgent Agent { get; }

        public RecordingAdmission Admission { get; }

        public ReviewWorkflowOverlayReMerge Gate { get; }

        public static Harness Open(bool withAgent = true, IReadOnlyList<string>? lockNodes = null)
        {
            var graph = ReviewWorkflowYaml.LoadDefault();
            var oldBase = WithDescription(graph, "publish", "old upstream");
            var current = WithDescription(graph, "publish", "new upstream");
            var agent = new FakeAgent();
            var admission = new RecordingAdmission();
            var ledger = new MemoryLedger(current, admission);
            ledger.Seed(oldBase);
            var layers = new ReviewLayerSettings();
            if (lockNodes is { Count: > 0 })
                layers.Guards.LockNodes.AddRange(lockNodes);
            var gate = new ReviewWorkflowOverlayReMerge(
                ledger, withAgent ? agent : null, layers, new ReviewViewer("ops", null, []),
                new StepClock(), admission: admission);
            return new Harness(oldBase, current, ledger, agent, admission, gate);
        }

        public string BothSides() =>
            $"extends: pr-review@{Old.Hash()[..12]}\noverride:\n  publish: {{ description: \"instance tune\" }}\n";

        public string RunOnly() =>
            $"extends: pr-review@{Old.Hash()[..12]}\nset:\n  \"publish.run\": Publish\n";
    }

    private sealed class FakeAgent : IReviewLayerMergeAgent
    {
        public int Calls;

        public double Confidence;

        public IReadOnlyDictionary<string, string> Files = new Dictionary<string, string>();

        public IReadOnlyList<string> Conflicts = ["unresolved"];

        public Exception? Throw;

        public Task<ReviewLayerMergeProposal> MergeAsync(ReviewLayerMergeRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Throw is not null)
                throw Throw;
            return Task.FromResult(new ReviewLayerMergeProposal(Files, Confidence, Conflicts, "summary"));
        }
    }

    private sealed class RecordingAdmission : IWorkflowOverlayAdmission
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private int _inside;

        public int Entries;

        public bool Inside => Volatile.Read(ref _inside) > 0;

        public async Task WaitAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Entries);
            await _gate.WaitAsync(ct);
            Interlocked.Increment(ref _inside);
        }

        public void Release()
        {
            Interlocked.Decrement(ref _inside);
            _gate.Release();
        }
    }

    private sealed class MemoryLedger(WorkflowDefinition current, RecordingAdmission admission) : IWorkflowOverlayLedger
    {
        private readonly List<StoredWorkflowDefault> _defaults = [];
        private readonly List<ReviewSourcePinEvent> _pins = [];
        private readonly List<(string Name, string Hash, WorkflowDefinition Graph)> _graphs = [];
        private int _outsideReads;

        public WorkflowDefinition CurrentBase { get; } = current;

        public string CurrentDefaultHash { get; private set; } = current.Hash();

        public List<ReviewSourcePinEvent> Pins => _pins;

        public int Revisions => _graphs.Count;

        public int OutsideReads => Volatile.Read(ref _outsideReads);

        public void Seed(WorkflowDefinition old) => _defaults.Add(new StoredWorkflowDefault(old.Name, old.Hash(), old));

        public void Move(string hash) => CurrentDefaultHash = hash;

        public async Task<IReadOnlyList<StoredWorkflowDefault>> StoredDefaultsAsync(CancellationToken ct)
        {
            await Task.Yield();
            return _defaults.ToList();
        }

        public Task<ReviewSourcePinEvent?> FindPinAsync(string configSha, string fromSha, string toSha, CancellationToken ct)
        {
            if (!admission.Inside)
                Interlocked.Increment(ref _outsideReads);
            var hit = _pins.Where(row => row.SourceName == ReviewWorkflowOverlayReMerge.SourceName && row.ConfigSha == configSha && row.FromSha == fromSha && row.ToSha == toSha)
                .OrderByDescending(row => row.At).ThenByDescending(row => row.Id).FirstOrDefault();
            return Task.FromResult(hit);
        }

        public Task<WorkflowDefinition?> FindGraphByHashAsync(string hash, CancellationToken ct) =>
            Task.FromResult(_graphs.Where(row => row.Hash == hash).Select(row => (WorkflowDefinition?)row.Graph).FirstOrDefault());

        public Task AddPinAsync(ReviewSourcePinEvent pin, CancellationToken ct)
        {
            _pins.Add(pin);
            return Task.CompletedTask;
        }

        public Task SaveRejectedAsync(ReviewSourcePinEvent pin, CancellationToken ct) => Task.CompletedTask;

        public Task ReplacePendingAsync(ReviewSourcePinEvent pending, ReviewSourcePinEvent accepted, CancellationToken ct)
        {
            _pins.Remove(pending);
            _pins.Add(accepted);
            return Task.CompletedTask;
        }

        public Task RememberAsync(WorkflowDefinition graph, string name, CancellationToken ct)
        {
            var hash = graph.Hash();
            if (_graphs.All(row => row.Hash != hash))
                _graphs.Add((name, hash, graph));
            return Task.CompletedTask;
        }

        public Task<ReviewSourcePinEvent?> NewestPendingAsync(CancellationToken ct) =>
            Task.FromResult(_pins.Where(row => row.SourceName == ReviewWorkflowOverlayReMerge.SourceName && row.Action == ReviewWorkflowOverlayReMerge.Pending)
                .OrderByDescending(row => row.At).ThenByDescending(row => row.Id).FirstOrDefault());

        public Task<ReviewSourcePinEvent?> PendingForToShaAsync(string toSha, CancellationToken ct) =>
            Task.FromResult(_pins.Where(row => row.SourceName == ReviewWorkflowOverlayReMerge.SourceName && row.Action == ReviewWorkflowOverlayReMerge.Pending && row.ToSha == toSha)
                .OrderByDescending(row => row.At).ThenByDescending(row => row.Id).FirstOrDefault());
    }

    private sealed class StepClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            var now = _now;
            _now = _now.AddSeconds(1);
            return now;
        }
    }
}
