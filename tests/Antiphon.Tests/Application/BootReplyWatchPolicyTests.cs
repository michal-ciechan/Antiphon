using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class BootReplyWatchPolicyTests
{
    [Test]
    public async Task a_prompt_with_nothing_after_it_is_a_boot_turn()
    {
        var scenario = new Scenario();
        scenario.SeedEntries((TranscriptKinds.UserPrompt, "the brief", 5));

        var boot = await scenario.LoadBootTurnAsync(clockMinutesAgo: 10);

        boot.ShouldNotBeNull();
        boot.PromptCount.ShouldBe(1);
    }

    [Test]
    public async Task a_refinement_typed_into_a_still_silent_session_restarts_the_wait()
    {
        var scenario = new Scenario();
        scenario.SeedEntries(
            (TranscriptKinds.UserPrompt, "the brief", 30),
            (TranscriptKinds.UserPrompt, "actually, also do this", 5));

        var boot = await scenario.LoadBootTurnAsync(clockMinutesAgo: 40);

        boot.ShouldNotBeNull();
        boot.PromptCount.ShouldBe(2);
        (DateTime.UtcNow - boot.PromptAt).ShouldBeLessThan(
            TimeSpan.FromMinutes(10), "the clock runs from the LATEST prompt — it is a new request");
    }

    [Test]
    public async Task housekeeping_prompt_records_are_neither_evidence_nor_disqualifiers()
    {
        // CARD-0041: the four records a manual /compact writes are not prompts anybody typed.
        var scenario = new Scenario();
        scenario.SeedEntries(
            (TranscriptKinds.UserPrompt, "the brief", 30),
            (TranscriptKinds.UserPrompt,
                $"{TranscriptKinds.LocalCommandStdoutPrefix}Compacted</local-command-stdout>", 5));

        var boot = await scenario.LoadBootTurnAsync(clockMinutesAgo: 40);

        boot.ShouldNotBeNull();
        boot.PromptCount.ShouldBe(1, "the housekeeping record is skipped, not counted as a refinement");
        (DateTime.UtcNow - boot.PromptAt).ShouldBeGreaterThan(TimeSpan.FromMinutes(25));
    }

    [Test]
    public async Task a_session_that_has_written_nothing_is_not_a_boot_turn()
    {
        // "No prompt at all" is FailNeverStartedAsync's question, not this one.
        var scenario = new Scenario();

        (await scenario.LoadBootTurnAsync(clockMinutesAgo: 10)).ShouldBeNull();
    }

    [Test]
    public async Task a_zero_deadline_disarms_rather_than_arming_at_zero()
    {
        var scenario = new Scenario();
        scenario.SeedEntries((TranscriptKinds.UserPrompt, "the brief", 30));

        scenario.Session.BootPromptSequence = 1;
        scenario.Session.BootReplyDueAt = DateTime.UtcNow;
        (await scenario.ArmAsync(deadlineMinutes: 0)).ShouldBeNull();

        scenario.Session.BootReplyDueAt.ShouldBeNull();
        scenario.Session.BootPromptSequence.ShouldBeNull();
    }

    private sealed class Scenario : IBootReplyStore
    {
        private readonly List<BootReplyPrompt> _prompts = [];
        public AgentSession Session { get; } = new()
        {
            Id = Guid.NewGuid(), AgentKind = AgentKind.ClaudeCode, StartedAt = DateTime.UtcNow.AddHours(-4),
            DefinitionName = "boot-policy", Cwd = Path.GetTempPath(),
        };

        public void SeedEntries(params (string Kind, string Text, int MinutesAgo)[] entries)
        {
            foreach (var (kind, text, minutesAgo) in entries)
            {
                var at = DateTime.UtcNow.AddMinutes(-minutesAgo);
                _prompts.Add(new BootReplyPrompt(_prompts.Count + 1, kind, text, at, at));
            }
        }

        public Task<BootReplyWatch.BootTurn?> LoadBootTurnAsync(int clockMinutesAgo) =>
            BootReplyWatch.LoadBootTurnAsync(this, Session.Id, DateTime.UtcNow.AddMinutes(-clockMinutesAgo), default);

        public Task<DateTime?> ArmAsync(int deadlineMinutes) =>
            BootReplyWatch.TryArmAsync(this, Session.Id, deadlineMinutes, default);

        public Task<IReadOnlySet<Guid>> FindAnsweredAsync(
            IReadOnlyCollection<(Guid SessionId, DateTime Clock)> sessions, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

        public Task<bool> GrokRulesUnsettledAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(false);

        public Task<AgentSession?> FindTrackedSessionAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<AgentSession?>(sessionId == Session.Id ? Session : null);

        public Task<IReadOnlyList<BootReplyPrompt>> ReadPromptsAsync(Guid sessionId, DateTime clock, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BootReplyPrompt>>(sessionId == Session.Id
                ? _prompts.Where(p => p.At >= clock).ToList() : []);

        public Task<IReadOnlyList<BootReplyRow>> ReadTailAsync(Guid sessionId, long sequence, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
