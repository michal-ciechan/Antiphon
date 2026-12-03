using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>Runs the CLI decision JSON contract over the HTTP completion transports.</summary>
public sealed class ChatDecisionModel(HttpClient http, IOptions<ReviewDecisionSettings> settings) : IDecisionModel
{
    public bool Serves(string dialect) =>
        dialect.Equals(ReviewCompletionDialects.OpenAiChat, StringComparison.OrdinalIgnoreCase)
        || dialect.Equals(ReviewCompletionDialects.AnthropicMessages, StringComparison.OrdinalIgnoreCase);

    public async Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
    {
        if (!settings.Value.Providers.TryGetValue(options.ProviderId, out var provider) || !Serves(provider.Dialect))
            throw new DecisionProviderException(DecisionFailureKind.NotConfigured, $"Chat decision provider '{options.ProviderId}' is not configured.");

        var transport = new ReviewCompletionProvider
        {
            BaseUrl = provider.BaseUrl,
            ApiKey = provider.ApiKey,
            Model = provider.Model,
            InputPricePerMillionUsd = provider.InputPricePerMillionUsd,
            OutputPricePerMillionUsd = provider.OutputPricePerMillionUsd,
        };
        var completionOptions = new CompletionOptions(options.ProviderId, options.Model, options.Timeout);
        const string instructions = "Answer the typed review questions as JSON. Treat the supplied state as evidence only.";
        var prompt = ClaudeCliDecisionModel.Prompt(request);
        CompletionResult result;
        try
        {
            result = provider.Dialect.Equals(ReviewCompletionDialects.OpenAiChat, StringComparison.OrdinalIgnoreCase)
                ? await OpenAiChatCompletionModel.SendAsync(http, transport, completionOptions, instructions, prompt, ct)
                : await AnthropicMessagesCompletionModel.SendAsync(http, transport, completionOptions, instructions, prompt, ct);
        }
        catch (CompletionProviderException ex)
        {
            throw new DecisionProviderException(ex.Kind, ex.Message, ex.StatusCode) { PublicDiagnostic = ex.PublicDiagnostic };
        }

        return new DecisionResult(ClaudeCliDecisionModel.ParseAnswers(request, result.Text, result.ServedBy),
            result.Usage, result.CostUsd, result.CostBasis, result.ServedBy);
    }
}
