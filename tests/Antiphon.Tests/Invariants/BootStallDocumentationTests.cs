using Antiphon.Tests.Application;
using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-1151 S4: the owner sentences of the plan, verbatim, in
/// <c>docs/session-runtime-invariants.md</c> (all four) and <c>docs/orchestration-loop.md</c> (the
/// two operator-facing ones), each pinned to its named test; and the absence of any remaining
/// boot kill/retry promise in the changed delegate boot-stall sections. A documentation pin, not
/// behavioural proof.
///
/// <para>Sentence three is the decision-Q-1 option-B form. The plan's option-A sentence ("Only
/// positively non-Working, absent and terminal evidence permits the narrow existing boot
/// failure/retry outcome") describes an outcome option B deleted, so writing it verbatim would
/// document behaviour the code no longer has. A pin is a <c>nameof</c>, so renaming a pinned
/// test without the document breaks the build, not just this assertion. For a class of
/// Antiphon.Server.BootWatch.Tests, <see cref="BootWatchPin"/> reads the source instead.</para>
///
/// <para>The S4 repair (Review 04808159) adds two corrections: the Grok note's no-automatic-end
/// promise is scoped to an open delegate task with the taskless AlwaysOn session named as the
/// exception (F1), and every owner plus the <c>ModelWaitDeadlineMinutes</c> comment states the
/// operator threshold <c>BootStallPolicy.Facts</c> actually computes, which is checked against the
/// policy itself, including model wait disabled with a boot wait above 20 minutes (F2).</para>
///
/// <para>CARD-1156 S6 (design reversal 4): the F1 exception sentence said the boot reply watchdog
/// still stops a taskless AlwaysOn session for the standing-agent restart ladder. CARD-1156
/// (operator decision option A) removed that stop, so the sentence became false; both owners now
/// carry <see cref="StandingBootDocumentationTests.DetectionSentence"/> in its place, and this test
/// requires it and the absence of the retired sentence. The F1 scoping assertions are unchanged.</para>
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public class BootStallDocumentationTests
{
    internal const string DetectionSentence =
        "A transcript-confirmed boot prompt with no model reply is detection only while the session "
        + "is Working, runner-listed, or safety evidence is unknown. At eight minutes it records "
        + "BootStallDetected; at the bounded operator threshold (20 minutes with defaults) it asks for "
        + "an operator decision without failure, retry, input, stop or seat release.";

    internal const string DeadlinesSentence =
        "The general and role deadlines do not terminalize that unresolved boot episode; positive "
        + "model progress returns it to ordinary deadline policy.";

    internal const string NoAutomaticOutcomeSentence =
        "No boot evidence permits an automatic failure or retry: under option B the narrow automatic "
        + "boot failure/retry is retired, a terminal or missing session row stays with the "
        + "dead-session reconciler's existing policy, a Pending brief stays with the delivery "
        + "watchdog, a human Retry is the only retry, and S1's pristine absent-launch hold still "
        + "takes precedence.";

    internal const string CompactionSentence =
        "CARD-0079 is the only automatic Working stop authorization; boot-stall detection does not "
        + "call it. Parking is default-off and provides no release deadline for an input-waiting "
        + "session.";

    /// <summary>
    /// The operator threshold as <c>BootStallPolicy.Facts</c> computes it (CARD-1151 S4 repair,
    /// Review 04808159 F2): the 20-minute fallback replaces only the model-wait operand.
    /// </summary>
    internal const string OperatorThresholdSentence =
        "The operator threshold is `prompt + max(positive boot wait, operator wait)`: the boot wait is "
        + "`Delegation:BootModelWaitDeadlineMinutes` (zero when `<= 0`), and the operator wait is "
        + "`Delegation:ModelWaitDeadlineMinutes`, or 20 minutes when that is `<= 0`, so a disabled "
        + "model-wait deadline still waits for a boot wait above 20 minutes.";

    /// <summary>Review 04808159 F1: the no-automatic-end promise is scoped to an open delegate task.</summary>
    internal const string DelegateScopedSentence =
        "For a session owned by an open delegate task, since CARD-1151 no deadline ends the boot "
        + "episode automatically: the task asks for an operator decision at the operator threshold, "
        + "and an operator cancels or retries it explicitly.";

    /// <summary>
    /// Review 04808159 F1, reversed by CARD-1156 S6: the taskless AlwaysOn exception is the
    /// detection-only statement. The retired stop sentence is
    /// <see cref="StandingBootDocumentationTests.RetiredAlwaysOnExceptionSentence"/>.
    /// </summary>
    internal const string AlwaysOnExceptionSentence = StandingBootDocumentationTests.DetectionSentence;

    private static readonly string[] RetiredPromises =
    [
        "kills the session (it produced nothing",
        "the session is killed (it produced nothing",
        "kills the session because it provably produced nothing",
        "nothing is lost",
        "retried once",
        "retries it\n  once",
        "fails the task with",
        "is failed with",
        "put that alias on an AutoDetected hold",
    ];

    [Test]
    public async Task C1151_Docs_describe_detection_and_only_compaction_exception()
    {
        var runtime = Read("docs/session-runtime-invariants.md");
        var loop = Read("docs/orchestration-loop.md");

        // The owner carries all four sentences, each followed by its pins.
        Pinned(runtime, DetectionSentence,
            BootWatchPin("BootStallWorkingTickCharacterizationTests",
                "Aged_prompt_only_Working_tick_detects_without_stopping_or_requeueing"),
            BootWatchPin("BootStallDetectionTests",
                "C1151_Operator_escalation_preserves_the_attempt"));
        Pinned(runtime, DeadlinesSentence,
            BootWatchPin("BootStallDetectionTests",
                "C1151_Boot_protection_survives_all_deadlines"));
        Pinned(runtime, NoAutomaticOutcomeSentence,
            BootWatchPin("BootStallDetectionTests",
                "C1151_Listed_or_unknown_session_is_untouched"),
            BootWatchPin("BootStallDetectionTests",
                "C1151_Explicit_retry_retains_operator_semantics"),
            Pin(nameof(DelegationDispatchRecoveryBoundaryTests),
                nameof(DelegationDispatchRecoveryBoundaryTests.C1149_Absent_launch_is_blocked_with_original_input)));
        Pinned(runtime, CompactionSentence,
            "`CheckCompactionRecoveryFlowTests`",
            BootWatchPin("BootStallDetectionTests",
                "C1151_Detection_does_not_release_or_park"));

        // The operator-facing loop doc repeats the two sentences an orchestrator acts on and
        // points at the owner.
        loop.ShouldContain(DetectionSentence, Case.Sensitive, "loop: detection sentence");
        loop.ShouldContain(DeadlinesSentence, Case.Sensitive, "loop: deadlines sentence");

        // No kill/retry promise survives in either changed section.
        var runtimeSection = Section(runtime,
            "- **A delivered boot prompt with no assistant row is a PROVIDER STALL",
            "<!-- CARD-0254 preserved source begins -->");
        runtimeSection.ShouldContain("- **A boot stall is detection, never a stop**", Case.Sensitive);
        var loopSection = Section(loop,
            "**A session showing only its own prompt, and WORKING, is a provider stall",
            "**A Blocked task keeps its remaining role budget");
        foreach (var (owner, section) in new[] { ("runtime", runtimeSection), ("loop", loopSection) })
        {
            foreach (var promise in RetiredPromises)
                section.ShouldNotContain(promise, Case.Sensitive, $"{owner}: retired promise '{promise}'");
            section.ShouldNotContain("ProviderUnresponsive", Case.Sensitive, $"{owner}: no boot failure code");
        }

        // The Grok note no longer says the deadline ends a hung provider call.
        var kinds = Read("docs/agent-kinds.md");
        kinds.ShouldNotContain(
            "Antiphon's boot-turn deadline is what ends this", Case.Sensitive, "agent-kinds: retired promise");

        // F1: the promise is the open delegate task's, and the taskless AlwaysOn exception stays
        // explicit: since CARD-1156 it is detection only, and the retired stop sentence is gone.
        kinds.ShouldNotContain("since CARD-1151 nothing ends it automatically", Case.Sensitive,
            "agent-kinds: unscoped no-automatic-end promise");
        kinds.ShouldContain(DelegateScopedSentence, Case.Sensitive, "agent-kinds: delegate-scoped sentence");
        foreach (var (owner, text) in new[] { ("agent-kinds", kinds), ("runtime", runtime) })
        {
            text.ShouldContain(AlwaysOnExceptionSentence, Case.Sensitive, $"{owner}: AlwaysOn detection-only exception");
            text.ShouldNotContain(StandingBootDocumentationTests.RetiredAlwaysOnExceptionSentence, Case.Sensitive,
                $"{owner}: retired AlwaysOn stop sentence");
        }

        // F2: every owner states the threshold the policy computes; the settings comment does too.
        foreach (var (owner, text) in new[] { ("runtime", runtime), ("loop", loop), ("agent-kinds", kinds) })
            text.ShouldContain(OperatorThresholdSentence, Case.Sensitive, $"{owner}: operator threshold formula");
        var settings = Read("server/Application/Settings/DelegationSettings.cs");
        settings.ShouldNotContain("With this disabled the operator threshold is 20 minutes", Case.Sensitive,
            "settings: the 20-minute fallback is not the whole threshold");
        settings.ShouldContain("<c>max(positive boot wait, 20 minutes)</c>", Case.Sensitive,
            "settings: fallback threshold formula");

        // ...and the formula is the one the policy computes, including the case the old comment got wrong.
        OperatorDueAfter(bootWait: 8, modelWait: 20).ShouldBe(TimeSpan.FromMinutes(20), "defaults");
        OperatorDueAfter(bootWait: 8, modelWait: 0).ShouldBe(TimeSpan.FromMinutes(20), "fallback operand");
        OperatorDueAfter(bootWait: 30, modelWait: 0).ShouldBe(TimeSpan.FromMinutes(30),
            "a boot wait above 20 still sets the threshold with model wait disabled");
        OperatorDueAfter(bootWait: 0, modelWait: 0).ShouldBe(TimeSpan.FromMinutes(20), "no positive boot wait");
    }

    /// <summary>
    /// CARD-1160. The provider-stall paragraph states the Overdue row's prompt age, thresholds and
    /// stage, and does not claim the prompt reached the transcript. Restoring that claim fails the
    /// negative assertions; deleting the facts fails the positive ones.
    /// </summary>
    [Test]
    public Task C1160_Loop_provider_stall_states_facts_and_no_delivery_verdict()
    {
        var loop = Read("docs/orchestration-loop.md");
        var section = Section(loop,
            "**A session showing only its own prompt, and WORKING, is a provider stall",
            "A transcript-confirmed boot prompt with no model reply is detection only");
        section.ShouldContain("prompt's age", Case.Sensitive, "the row's age");
        section.ShouldContain("boot-notice and operator thresholds", Case.Sensitive, "the row's thresholds");
        section.ShouldContain("stage", Case.Sensitive, "the row's stage");
        section.ShouldNotContain("delivery is not the problem", Case.Sensitive, "no delivery success");
        section.ShouldNotContain("reached the transcript", Case.Sensitive, "no transcript-reached claim");
        section.ShouldNotContain("restart ladder", Case.Sensitive, "the standing ladder is retired");
        return Task.CompletedTask;
    }

    /// <summary>
    /// CARD-1162: the standing check-interpreter contract must not tell a Check that a boot
    /// stall is killed and retried once. CARD-1151 detects a task-bound stall and asks an
    /// operator; CARD-1156 does the same for a taskless AlwaysOn session.
    /// </summary>
    [Test]
    public void C1162_Check_interpreter_bundle_detects_a_boot_stall_without_kill_or_retry()
    {
        var source = Read("server/Bundles/check-interpreter.md").Trim();
        var embedded = CheckInterpretation.Contract;
        embedded.ShouldBe(source, "the embedded contract is the bundle file, LF-trimmed");
        var collapsed = string.Join(" ", source.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        const string detection =
            "the harness only detects the stall (CARD-1151 for a delegate task, CARD-1156 for a "
            + "taskless AlwaysOn session): it does not kill, fail, retry, stop or release the session.";
        collapsed.ShouldContain(detection, Case.Sensitive, "bundle: detection sentence");
        collapsed.ShouldNotContain("kills and retries", Case.Sensitive, "bundle: retired kill/retry claim");
        collapsed.ShouldNotContain("retried once", Case.Sensitive, "bundle: retired one-retry claim");
    }

    /// <summary>
    /// CARD-1164. The task-path boot fact is <c>BootReplyWatch.HasModelReplySinceAsync</c>, which
    /// ignores Grok rules-turn responses, so those assistant, thinking, tool and turn-end rows can
    /// exist while the stall still stands. The bundle, the fact comment, the failure-code comments,
    /// the deadline summary and the Overdue prompt line must defer to a qualifying boot-model reply.
    /// The legacy <c>bootSeq=</c> excerpt stays an enumeration: that read is <c>IsModelReply</c> over
    /// every later row, with no rules-window exclusion.
    /// </summary>
    [Test]
    public void C1164_Task_path_boot_wording_names_the_qualifying_reply_and_rules_turn_exclusion()
    {
        const string qualifying = "qualifying boot-model reply";
        const string ignores = "ignores Grok rules-turn responses";
        const string retired = "assistant, thinking, tool or turn-end";

        var bundleBullet = Section(Read("server/Bundles/check-interpreter.md"),
            "- A `BOOT TURN` line", "If `DEADLINE:`");
        bundleBullet.ShouldContain(qualifying, Case.Sensitive, "bundle: qualifying reply");
        bundleBullet.ShouldContain(ignores, Case.Sensitive, "bundle: rules-turn exclusion");
        bundleBullet.ShouldNotContain(retired, Case.Sensitive, "bundle: retired row-kind enumeration");

        var fact = Section(Read("server/Application/Services/DelegateCheckProbe.cs"),
            "<param name=\"BootTurn\">", "</param>");
        fact.ShouldContain(qualifying, Case.Sensitive, "fact: qualifying reply");
        fact.ShouldContain("HasModelReplySinceAsync", Case.Sensitive, "fact: names the predicate");
        fact.ShouldContain(ignores, Case.Sensitive, "fact: rules-turn exclusion");
        fact.ShouldNotContain(retired, Case.Sensitive, "fact: retired row-kind enumeration");
        Read("server/Application/Services/DelegateCheckProbe.cs").ShouldContain(
            "no qualifying boot-model reply since", Case.Sensitive, "digest line defers to the predicate");

        var failure = Section(Read("server/Domain/Enums/AgentTaskEnums.cs"),
            "CARD-0353 S2. The boot prompt was delivered", "Deliberately absent");
        failure.ShouldContain(qualifying, Case.Sensitive, "failure code: qualifying reply");
        failure.ShouldContain(ignores, Case.Sensitive, "failure code: rules-turn exclusion");
        failure.ShouldNotContain(retired, Case.Sensitive, "failure code: retired row-kind enumeration");

        var incident = Section(Read("server/Domain/Enums/AgentIncidentKind.cs"),
            "CARD-0353 S2. The provider never answered", "ProviderUnresponsive = 48");
        incident.ShouldContain(qualifying, Case.Sensitive, "incident: qualifying reply");
        incident.ShouldContain(ignores, Case.Sensitive, "incident: rules-turn exclusion");
        incident.ShouldNotContain(retired, Case.Sensitive, "incident: retired row-kind enumeration");

        var deadline = Section(Read("server/Application/Services/TaskDeadlinePolicy.cs"),
            "phaseKind == DeadlineKind.BootModelWait", "this is a boot turn.");
        deadline.ShouldContain(qualifying, Case.Sensitive, "deadline summary: qualifying reply");
        deadline.ShouldContain(ignores, Case.Sensitive, "deadline summary: rules-turn exclusion");
        deadline.ShouldNotContain("no assistant, thinking or tool row", Case.Sensitive,
            "deadline summary: retired row-kind enumeration");

        var attention = Read("server/Application/Services/AttentionService.cs");
        var promptLine = Section(attention, "private AttentionItemDto BootStallItem(", "return new AttentionItemDto(");
        promptLine.ShouldContain("no qualifying model reply since", Case.Sensitive, "overdue row: qualifying reply");
        promptLine.ShouldNotContain("turn-end row since", Case.Sensitive, "overdue row: retired row-kind enumeration");
        // IsModelReply counts every later model row, so this excerpt stays true when it is shown.
        Section(attention, "No assistant, thinking, tool or turn-end row after boot sequence", "episode.CreatedAt");
    }

    /// <summary>
    /// CARD-0870: the Windows ConPTY witness name states the CARD-1151 detection contract.
    /// Both retired CARD-0353 kill-and-retry names must not return.
    /// </summary>
    [Test]
    public void C1162_Grok_conpty_witness_name_states_detection_until_explicit_retry()
    {
        const string retiredOriginal =
            "a_provider_that_never_answers_the_boot_prompt_is_failed_killed_and_retried_once";
        const string retiredLegacy =
            "a_provider_that_never_answers_boot_is_killed_and_retried_once_legacy_card_0353";
        const string witness =
            "a_provider_that_never_answers_boot_is_detected_until_explicit_retry";
        // The class compiles in Antiphon.Tests.Tui.
        var source = Read("tests/Antiphon.Tests.Tui/Application/GrokDelegateEndToEndTests.cs");
        source.ShouldNotContain($" {retiredOriginal}(", Case.Sensitive);
        source.ShouldNotContain($" {retiredLegacy}(", Case.Sensitive);
        source.ShouldContain($" {witness}(", Case.Sensitive);
    }

    private static TimeSpan OperatorDueAfter(int bootWait, int modelWait)
    {
        var promptAt = new DateTime(2026, 10, 8, 12, 0, 0, DateTimeKind.Utc);
        var facts = BootStallPolicy.Facts(
            promptAt, promptAt,
            new BootReplyWatch.BootTurn(
                PromptSequence: 1, PromptAt: promptAt, PromptCount: 1,
                AcceptedSequence: 1, AcceptedAt: promptAt, AcceptedCount: 1),
            bootWait, modelWait)
            ?? throw new InvalidOperationException("an accepted prompt always yields facts");
        return facts.OperatorDueAt - promptAt;
    }

    private static string Pin(string type, string method) => $"`{type}.{method}`";

    /// <summary>A pin on a class of Antiphon.Server.BootWatch.Tests, which this project does not reference.</summary>
    internal static string BootWatchPin(string type, string method)
    {
        Read($"tests/Antiphon.Server.BootWatch.Tests/Application/{type}.cs")
            .ShouldContain($" {method}(", Case.Sensitive, $"{type} declares the pinned test {method}");
        return Pin(type, method);
    }

    /// <summary>The sentence verbatim, then each pin before the next owner sentence or bullet.</summary>
    private static void Pinned(string text, string sentence, params string[] pins)
    {
        var at = text.IndexOf(sentence, StringComparison.Ordinal);
        at.ShouldBeGreaterThanOrEqualTo(0, $"owner sentence missing: {sentence}");
        var after = text[(at + sentence.Length)..];
        var end = after.IndexOf("\n- ", StringComparison.Ordinal);
        var nextSentence = new[] { DetectionSentence, DeadlinesSentence, NoAutomaticOutcomeSentence, CompactionSentence }
            .Select(s => after.IndexOf(s, StringComparison.Ordinal))
            .Where(i => i >= 0)
            .DefaultIfEmpty(-1)
            .Min();
        if (nextSentence >= 0 && (end < 0 || nextSentence < end))
            end = nextSentence;
        var tail = end < 0 ? after : after[..end];
        foreach (var pin in pins)
            tail.ShouldContain(pin, Case.Sensitive, $"pin {pin} must follow: {sentence}");
    }

    private static string Section(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        from.ShouldBeGreaterThanOrEqualTo(0, $"section start missing: {start}");
        var to = text.IndexOf(end, from, StringComparison.Ordinal);
        to.ShouldBeGreaterThan(from, $"section end missing: {end}");
        return text[from..to];
    }

    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(FindRepoRoot(), relative)).Replace("\r\n", "\n");

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "Antiphon.sln")) || File.Exists(Path.Combine(dir, "docs", "orchestration-loop.md")))
                return dir;
            dir = Path.GetDirectoryName(dir)!;
        }
        return Directory.GetCurrentDirectory();
    }
}
