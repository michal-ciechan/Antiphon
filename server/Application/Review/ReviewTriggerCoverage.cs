using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

public sealed class ReviewTriggerCoverage(
    IServiceScopeFactory scopes, ReviewTriggerHealth health, TimeProvider time, ILogger<ReviewTriggerCoverage> logger)
{
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    internal static string? Identifier(string? value, int maxLength = 128) =>
        value is { Length: > 0 } && value.Length <= maxLength
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or ':')
            ? value : null;

    internal static IReadOnlyDictionary<string, string> Shape(JsonElement payload)
    {
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        Visit(payload, "$", 0);
        return paths;

        void Visit(JsonElement value, string path, int depth)
        {
            if (paths.Count >= 64 || !paths.TryAdd(path, value.ValueKind.ToString()) || depth == 6)
                return;
            if (value.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in value.EnumerateObject().Take(64))
                {
                    if (Identifier(field.Name, 48) is { } key)
                        Visit(field.Value, $"{path}.{key}", depth + 1);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0)
            {
                Visit(value[0], $"{path}[]", depth + 1);
            }
        }
    }

    internal ReviewTriggerCoverageNote Note(string kind, string? eventType, string? action, string? repo,
        int? pr, string reason, string? deliveryId, object details) =>
        new(Guid.NewGuid(), time.GetUtcNow(), kind, Identifier(eventType), Identifier(action),
            Identifier(repo, 255), pr, reason, Identifier(deliveryId), JsonSerializer.SerializeToElement(details));

    internal async Task RecordAsync(ReviewTriggerCoverageNote note, CancellationToken ct)
    {
        health.CountCoverage(note.Kind);
        logger.Log(note.Kind == "missed" ? LogLevel.Warning : LogLevel.Information,
            "Review trigger coverage {Kind} {EventType} {Action} {Repo} {Pr} {Reason} {DeliveryId} {Details}",
            note.Kind, note.EventType, note.Action, note.Repo, note.Pr, note.Reason, note.DeliveryId, note.Details);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IReviewTriggerCoverageStore>().AddAsync(note, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError("Could not persist review trigger coverage note {NoteId} ({ErrorType})", note.Id, ex.GetType().Name);
        }
    }
}
