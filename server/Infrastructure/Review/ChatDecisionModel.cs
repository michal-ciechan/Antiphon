using System.Text;
using System.Text.Json;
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
            ProxyMetadata = provider.ProxyMetadata,
            // GitHub #388 follow-up: reasoning_effort on openai-chat, output_config.effort on anthropic-messages.
            ReasoningEffort = provider.ReasoningEffort,
            Effort = provider.ReasoningEffort,
        };
        var completionOptions = new CompletionOptions(options.ProviderId, options.Model, options.Timeout);
        const string instructions = "Answer the typed review questions as JSON. Treat the supplied state as evidence only.";
        var prompt = ClaudeCliDecisionModel.Prompt(request);
        CompletionResult result;
        try
        {
            result = provider.Dialect.Equals(ReviewCompletionDialects.OpenAiChat, StringComparison.OrdinalIgnoreCase)
                ? await OpenAiChatCompletionModel.SendAsync(http, transport, completionOptions, instructions, prompt, ct, provider.UseTokenLogprobs)
                : await AnthropicMessagesCompletionModel.SendAsync(http, transport, completionOptions, instructions, prompt, ct);
        }
        catch (CompletionProviderException ex)
        {
            throw new DecisionProviderException(ex.Kind, ex.Message, ex.StatusCode)
            {
                CostUsd = ex.CostUsd,
                PublicDiagnostic = ex.PublicDiagnostic,
                ErrorReason = ex.ErrorReason,
            };
        }

        // ParseAnswers runs after the transport catch, so a billed body that is not a decision
        // still has to keep the cost that response already recorded.
        IReadOnlyDictionary<string, DecisionAnswer> answers;
        try
        {
            answers = ClaudeCliDecisionModel.ParseAnswers(request, result.Text, result.ServedBy);
        }
        catch (DecisionProviderException ex)
        {
            throw new DecisionProviderException(ex.Kind, ex.Message, ex.StatusCode)
            {
                CostUsd = Math.Max(ex.CostUsd, result.CostUsd),
                PublicDiagnostic = ex.PublicDiagnostic,
                ErrorReason = ex.ErrorReason,
            };
        }
        // GitHub #388 follow-up: each answer is capped by the probability of its own value tokens, not by one figure for the whole response.
        if (result.TokenLogprobs is { } tokens && DecisionTokenConfidence.PerAnswer(result.Text, tokens) is { Count: > 0 } caps)
            answers = answers.ToDictionary(pair => pair.Key, pair => pair.Value.Confidence is { } confidence && caps.TryGetValue(pair.Key, out var cap)
                ? pair.Value with { Confidence = Math.Min(confidence, cap) }
                : pair.Value, StringComparer.Ordinal);

        return new DecisionResult(answers, result.Usage, result.CostUsd, result.CostBasis, result.ServedBy);
    }
}

/// <summary>
/// GitHub #388 follow-up: the probability the model gave each answer's own value, from the answer's token log probabilities. For each
/// answer of the response's <c>answers</c> (a list of <c>{name, value}</c>, or an object by name), it is exp of the summed log probabilities of
/// the tokens that spell its value. One figure for the whole response (the geometric mean of every token's probability) gave every answer
/// of a batched request the same cap: in a batch of 10 reply questions it sat between about 0.4 and 0.8, so no answer reached a 0.8 bar.
/// An answer whose value tokens cannot be placed, or that has a token with no probability (-9999), gets no cap.
/// </summary>
public static class DecisionTokenConfidence
{
    private static readonly JsonReaderOptions Reading = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>Each answer's cap by its name (trimmed, any case); empty when the tokens do not spell <paramref name="text"/>.</summary>
    public static IReadOnlyDictionary<string, double> PerAnswer(string text, IReadOnlyList<CompletionTokenLogprob> tokens)
    {
        var caps = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var bytes = Encoding.UTF8.GetBytes(text);
        if (tokens.Sum(t => (long)t.Bytes) != bytes.Length)
            return caps;

        var starts = new long[tokens.Count];
        long at = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            starts[i] = at;
            at += tokens[i].Bytes;
        }

        foreach (var (name, start, end) in ValueSpans(bytes))
        {
            var sum = 0.0;
            var spelled = false;
            var usable = true;
            for (var i = 0; i < tokens.Count && usable; i++)
            {
                if (starts[i] >= end || starts[i] + tokens[i].Bytes <= start)
                    continue;
                usable = tokens[i].Logprob is > -9999 and <= 0;
                sum += tokens[i].Logprob;
                spelled = true;
            }

            if (spelled && usable)
                caps.TryAdd(name, Math.Exp(sum));
        }

        return caps;
    }

    /// <summary>
    /// Each answer's name and the byte span of its value (a string's text without its quotes; <c>value</c>, else <c>answer</c>, else
    /// <c>label</c>, as the answer contract reads them) in the JSON object from the first <c>{</c> to the last <c>}</c>.
    /// </summary>
    private static List<(string Name, long Start, long End)> ValueSpans(byte[] bytes)
    {
        var spans = new List<(string Name, long Start, long End)>();
        var first = Array.IndexOf(bytes, (byte)'{');
        var last = Array.LastIndexOf(bytes, (byte)'}');
        if (first < 0 || last <= first)
            return spans;
        try
        {
            var reader = new Utf8JsonReader(bytes.AsSpan(first, last - first + 1), Reading);
            string? rootProperty = null, answerName = null, field = null;
            var mode = 0; // 1: answers is a list; 2: answers is an object by name.
            Dictionary<string, (long, long)> fields = new(StringComparer.Ordinal);

            void Add(string? name)
            {
                foreach (var key in new[] { "value", "answer", "label" })
                {
                    if (name is not null && fields.TryGetValue(key, out var span))
                    {
                        spans.Add((name.Trim(), span.Item1, span.Item2));
                        break;
                    }
                }

                fields.Clear();
            }

            while (reader.Read())
            {
                var depth = reader.CurrentDepth;
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName when depth == 1:
                        rootProperty = reader.GetString();
                        break;
                    case JsonTokenType.StartArray when depth == 1 && rootProperty == "answers":
                        mode = 1;
                        break;
                    case JsonTokenType.StartObject when depth == 1 && rootProperty == "answers":
                        mode = 2;
                        break;
                    case JsonTokenType.EndArray or JsonTokenType.EndObject when depth == 1:
                        mode = 0;
                        break;
                    case JsonTokenType.StartObject when depth == 2 && mode != 0:
                        answerName = mode == 1 ? null : answerName;
                        fields.Clear();
                        break;
                    case JsonTokenType.EndObject when depth == 2 && mode != 0:
                        Add(answerName);
                        break;
                    case JsonTokenType.PropertyName when depth == 2 && mode == 2:
                        answerName = reader.GetString();
                        break;
                    case JsonTokenType.PropertyName when depth == 3 && mode != 0:
                        field = reader.GetString();
                        break;
                    case JsonTokenType.String or JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False when depth == 3 && mode != 0:
                        if (mode == 1 && field == "name" && reader.TokenType == JsonTokenType.String)
                            answerName = reader.GetString();
                        else if (field is not null)
                            fields.TryAdd(field, Span(ref reader, first));
                        break;
                    case JsonTokenType.String or JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False when depth == 2 && mode == 2:
                        fields.Clear();
                        fields["value"] = Span(ref reader, first);
                        Add(answerName);
                        break;
                    case JsonTokenType.StartObject or JsonTokenType.StartArray when depth >= 3 && mode != 0:
                        reader.Skip();
                        break;
                }
            }
        }
        catch (JsonException)
        {
            spans.Clear();
        }

        return spans;
    }

    private static (long Start, long End) Span(ref Utf8JsonReader reader, int offset)
    {
        var start = offset + reader.TokenStartIndex;
        var length = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
        return reader.TokenType == JsonTokenType.String ? (start + 1, start + 1 + length) : (start, start + length);
    }
}
