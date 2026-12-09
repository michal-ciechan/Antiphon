using System.Text;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #183: <see cref="IAskAgent"/>, each prompt to the agent that has the subject's context. A review gate's goes to the run's
/// helper: the <c>Asks:ExplainChain</c> completion chain over the gate's context (the PR, why a person is needed, the thread so far),
/// answered at once. A card question's goes to the card's agent session through the session queue (it waits while no agent is
/// attached), and an agent's question to the asking session; both reply through <c>POST /api/asks/{id}/reply</c>.
/// </summary>
public sealed class AskSubjectAgent(IServiceProvider services, IOptions<AskSettings> settings) : IAskAgent
{
    public const string HelperInstructions =
        "You are Antiphon's review helper. A person deciding a review gate asked the question below. Answer it briefly and plainly "
        + "from the context given (the pull request, why a person is needed, the conversation so far). Say what you do not know "
        + "rather than guessing. Do not decide the gate for them.";

    /// <summary>GitHub #183 phase 3: the helper's instructions for the PR author asking about a finding on their pull request.</summary>
    public const string FindingHelperInstructions =
        "You are Antiphon's review helper. The author of a pull request asked the question below about a review finding on it. Answer "
        + "briefly and plainly from the context given (the finding, where it is, the conversation so far): what the finding means, why it "
        + "matters and what a fix could look like. Say what you do not know rather than guessing.";

    public async Task<AskPromptOutcome> SubmitAsync(AskPrompt prompt, CancellationToken ct)
    {
        switch (prompt.Kind)
        {
            case AskKinds.ReviewGate:
            case AskKinds.ReviewFinding:
            {
                // Phase 3: a finding's prompt goes to the same run helper, told it is the PR author asking about a finding.
                var finding = prompt.Kind == AskKinds.ReviewFinding;
                var chain = settings.Value.ExplainChain;
                var request = new CompletionRequest(finding ? FindingHelperInstructions : HelperInstructions,
                [
                    new CompletionInput("ask", $"{prompt.Title}\n\n{prompt.Body}", finding ? "The finding" : "The gate"),
                    new CompletionInput("thread", prompt.Thread.Count == 0 ? "(nothing yet)" : string.Join("\n", prompt.Thread), "The conversation so far"),
                    new CompletionInput("question", Question(prompt), $"{prompt.Author} asks"),
                ], "text") { CorrelationId = $"ask-{prompt.AskId:D}" };
                try
                {
                    var answer = await services.GetRequiredService<CompletionChain>().CompleteAsync(chain, request, ct);
                    return AskPromptOutcome.Answered(answer.Text.Trim(), $"review helper ({answer.ServedBy.ResolvedModel})");
                }
                catch (DecisionChainException e)
                {
                    return AskPromptOutcome.Refused($"The review helper could not answer ({chain}): {e.Message}");
                }
            }
            case AskKinds.CardQuestion:
            {
                if (!Guid.TryParse(prompt.Data.GetValueOrDefault("cardId"), out var cardId))
                    return AskPromptOutcome.Refused("This ask names no card.");
                var delivered = await services.GetRequiredService<ICardAgentNotifier>().TryNotifyAsync(cardId, Message(prompt), ct);
                return delivered is { } session ? AskPromptOutcome.Delivered(session) : AskPromptOutcome.Wait();
            }
            case AskKinds.AgentQuestion:
            {
                if (!Guid.TryParse(prompt.Data.GetValueOrDefault("replySessionId"), out var session))
                    return AskPromptOutcome.Refused("The asking agent left no session to reply to.");
                await services.GetRequiredService<SessionMessageQueueService>().EnqueueAsync(session, Message(prompt), MessageSendMode.WhenIdle, ct);
                return AskPromptOutcome.Delivered(session);
            }
            default:
                return AskPromptOutcome.Refused($"No agent takes prompts about {prompt.Kind} asks.");
        }
    }

    private static string Question(AskPrompt prompt) =>
        prompt.Text.StartsWith("/explain", StringComparison.OrdinalIgnoreCase)
            ? prompt.Text.Length > "/explain".Length
                ? prompt.Text["/explain".Length..].Trim()
                : prompt.Kind == AskKinds.ReviewFinding
                    ? "Explain this finding: what it means, why it matters, and what a fix could look like."
                    : "Explain what is being decided, why a person is needed, and what each answer would do."
            : prompt.Text;

    /// <summary>What an agent session is told: the ask, the question, and how to answer into the thread.</summary>
    internal static string Message(AskPrompt prompt)
    {
        var text = new StringBuilder();
        text.Append("[Antiphon ask ").Append(prompt.AskId.ToString("D")).Append("] ").Append(prompt.Author).Append(" asks about \"")
            .Append(prompt.Title).Append("\":\n\n").Append(Question(prompt)).Append("\n\n");
        if (prompt.SubjectLink is { } link)
            text.Append("Context: ").Append(link).Append('\n');
        text.Append("Answer into the ask's thread: scripts/antiphon asks reply ").Append(prompt.AskId.ToString("D"))
            .Append(" --text \"...\" (or POST /api/asks/").Append(prompt.AskId.ToString("D")).Append("/reply {\"text\":\"...\"}).");
        return text.ToString();
    }
}
