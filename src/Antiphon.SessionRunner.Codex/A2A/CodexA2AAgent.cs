using System.Text.Json;
using A2A;
using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner.Agent2Agent;

/// <summary>
/// The Codex agent of the A2A endpoint. One A2A context is one Codex thread; each message is one
/// <c>codex exec --json</c> turn, resumed with <c>codex exec resume</c>.
/// </summary>
public sealed class CodexA2AAgent : HeadlessA2AAgent
{
    public const string ThreadIdKey = "antiphon.codex.threadId";
    public const string UsageKey = "antiphon.codex.usage";

    private readonly CodexTurnRunner _runner;

    public CodexA2AAgent(IOptions<RunnerA2ASettings> options, ICodexTurnLauncher launcher, RunnerA2ATurnSlots slots,
        ITaskStore store, ChannelEventNotifier notifier, TimeProvider clock, ILogger<CodexA2AAgent> log)
        : base(options.Value, slots, store, notifier, clock, log)
    {
        _runner = new CodexTurnRunner(Settings, launcher, clock);
    }

    public override string Name => RunnerA2ASettings.CodexAgent;
    protected override string DisplayName => "Codex";
    protected override string SessionNoun => "thread";
    protected override string SessionMetadataKey => ThreadIdKey;
    protected override string UsageMetadataKey => UsageKey;

    protected override bool Resumes(HeadlessA2AContext state) => state.SessionId is not null;

    protected override string? AttachSession(HeadlessA2AContext state, JsonElement requested)
    {
        if (requested.ValueKind != JsonValueKind.String || !Guid.TryParse(requested.GetString(), out _))
            return $"{ThreadIdKey} must be a Codex thread id.";
        state.SessionId = requested.GetString();
        state.SessionStarted = true;
        return null;
    }

    protected override async Task<HeadlessTurnOutcome> RunAgentTurnAsync(HeadlessA2AContext state, string prompt,
        A2ATurnProgress progress, CancellationToken cancellationToken)
    {
        async ValueTask OnEvent(CodexExecEvent item)
        {
            switch (item)
            {
                case CodexExecEvent.ThreadStarted started:
                    state.SessionId = started.ThreadId;
                    state.SessionStarted = true;
                    break;
                case CodexExecEvent.ItemCompleted { ItemType: "agent_message" } message:
                    if (message.Text is not null) await progress.MessageAsync(message.Text);
                    break;
                case CodexExecEvent.ItemCompleted completed when CodexExecEventParser.Summarize(completed) is { } summary:
                    await progress.StepAsync(summary);
                    break;
            }
        }

        var result = await _runner.RunAsync(new CodexTurnRequest(prompt, state.Cwd!, state.SessionId), OnEvent, cancellationToken);
        return new HeadlessTurnOutcome(result.ThreadId, result.FinalMessage, result.Usage, result.Error, result.Stderr);
    }
}
