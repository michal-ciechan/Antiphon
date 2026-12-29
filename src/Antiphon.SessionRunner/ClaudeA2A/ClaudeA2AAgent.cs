using System.Text.Json;
using A2A;
using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner.Agent2Agent;

/// <summary>
/// The Claude agent of the A2A endpoint (GitHub #369). One A2A context is one Claude Code session: the first turn creates
/// it with <c>claude -p --session-id &lt;uuid&gt;</c>, later turns continue it with <c>--resume &lt;uuid&gt;</c>. Each turn
/// streams <c>--output-format stream-json</c>, mapped like Grok's and Codex's events: assistant text between tool calls
/// and each tool call are <c>working</c> updates, the result's text is the <c>response</c> artifact, and the result line's
/// spend fields are <c>antiphon.claude.usage</c>.
/// </summary>
public sealed class ClaudeA2AAgent : HeadlessA2AAgent
{
    public const string SessionIdKey = "antiphon.claude.sessionId";
    public const string UsageKey = "antiphon.claude.usage";

    private readonly ClaudeTurnRunner _runner;

    public ClaudeA2AAgent(IOptions<RunnerA2ASettings> options, IClaudeTurnLauncher launcher, RunnerA2ATurnSlots slots,
        ITaskStore store, ChannelEventNotifier notifier, TimeProvider clock, ILogger<ClaudeA2AAgent> log)
        : base(options.Value, slots, store, notifier, clock, log)
    {
        _runner = new ClaudeTurnRunner(Settings, launcher, clock);
    }

    public override string Name => RunnerA2ASettings.ClaudeAgent;
    protected override string DisplayName => "Claude";
    protected override string SessionNoun => "session";
    protected override string SessionMetadataKey => SessionIdKey;
    protected override string UsageMetadataKey => UsageKey;

    protected override bool Resumes(HeadlessA2AContext state) => state.SessionStarted;

    protected override string? AttachSession(HeadlessA2AContext state, JsonElement requested)
    {
        if (requested.ValueKind != JsonValueKind.String || !Guid.TryParse(requested.GetString(), out var id))
            return $"{SessionIdKey} must be a Claude Code session id (a UUID).";
        state.SessionId = id.ToString("D");
        state.SessionStarted = true;
        return null;
    }

    protected override async Task<HeadlessTurnOutcome> RunAgentTurnAsync(HeadlessA2AContext state, string prompt,
        A2ATurnProgress progress, CancellationToken cancellationToken)
    {
        // The session id is chosen here, before the first turn, so it rides on the task even when that turn fails.
        state.SessionId ??= Guid.NewGuid().ToString("D");
        async ValueTask OnUpdate(ClaudeTurnUpdate update)
        {
            switch (update)
            {
                case ClaudeTurnUpdate.SessionStarted:
                    state.SessionStarted = true;
                    break;
                case ClaudeTurnUpdate.Message message:
                    await progress.MessageAsync(message.Text);
                    break;
                case ClaudeTurnUpdate.Step step:
                    await progress.StepAsync(step.Summary);
                    break;
            }
        }

        var result = await _runner.RunAsync(
            new ClaudeTurnRequest(prompt, state.Cwd!, state.SessionId, state.SessionStarted), OnUpdate, cancellationToken);
        state.SessionStarted = result.SessionStarted;
        return new HeadlessTurnOutcome(result.SessionId, result.FinalMessage, result.Usage, result.Error, result.Stderr);
    }
}
