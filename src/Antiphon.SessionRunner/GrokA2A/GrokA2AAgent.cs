using System.Text.Json;
using A2A;
using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner.Agent2Agent;

/// <summary>
/// The Grok agent of the A2A endpoint. One A2A context is one Grok session: the first turn creates it with
/// <c>grok -p --session-id &lt;uuid&gt;</c>, later turns continue it with <c>--resume &lt;uuid&gt;</c>. Each turn streams
/// <c>--output-format streaming-json</c>, mapped like Codex's events: assistant text between tool calls and each tool
/// call are <c>working</c> updates, the text after the last tool call is the <c>response</c> artifact, and the
/// <c>end</c> line's spend fields are <c>antiphon.grok.usage</c>.
/// </summary>
public sealed class GrokA2AAgent : HeadlessA2AAgent
{
    public const string SessionIdKey = "antiphon.grok.sessionId";
    public const string UsageKey = "antiphon.grok.usage";

    private readonly GrokTurnRunner _runner;

    public GrokA2AAgent(IOptions<RunnerA2ASettings> options, IGrokTurnLauncher launcher, IGrokSignInCheck signIn,
        RunnerA2ATurnSlots slots, ITaskStore store, ChannelEventNotifier notifier, TimeProvider clock, ILogger<GrokA2AAgent> log)
        : base(options.Value, slots, store, notifier, clock, log)
    {
        _runner = new GrokTurnRunner(Settings, launcher, signIn, clock);
    }

    public override string Name => RunnerA2ASettings.GrokAgent;
    protected override string DisplayName => "Grok";
    protected override string SessionNoun => "session";
    protected override string SessionMetadataKey => SessionIdKey;
    protected override string UsageMetadataKey => UsageKey;

    protected override bool Resumes(HeadlessA2AContext state) => state.SessionStarted;

    protected override string? AttachSession(HeadlessA2AContext state, JsonElement requested)
    {
        if (requested.ValueKind != JsonValueKind.String || !Guid.TryParse(requested.GetString(), out var id))
            return $"{SessionIdKey} must be a Grok session id (a UUID).";
        state.SessionId = id.ToString("D");
        state.SessionStarted = true;
        return null;
    }

    protected override async Task<HeadlessTurnOutcome> RunAgentTurnAsync(HeadlessA2AContext state, string prompt,
        A2ATurnProgress progress, CancellationToken cancellationToken)
    {
        // The session id is chosen here, before the first turn, so it rides on the task even when that turn fails.
        state.SessionId ??= Guid.NewGuid().ToString("D");
        async ValueTask OnUpdate(GrokTurnUpdate update)
        {
            switch (update)
            {
                case GrokTurnUpdate.SessionStarted:
                    state.SessionStarted = true;
                    break;
                case GrokTurnUpdate.Message message:
                    await progress.MessageAsync(message.Text);
                    break;
                case GrokTurnUpdate.Step step:
                    await progress.StepAsync(step.Summary);
                    break;
            }
        }

        var result = await _runner.RunAsync(
            new GrokTurnRequest(prompt, state.Cwd!, state.SessionId, state.SessionStarted), OnUpdate, cancellationToken);
        state.SessionStarted |= result.SessionStarted;
        return new HeadlessTurnOutcome(result.SessionId, result.FinalMessage, result.Usage, result.Error, result.Stderr);
    }
}
