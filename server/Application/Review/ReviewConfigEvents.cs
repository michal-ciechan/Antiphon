using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>Durably records each newly observed effective configuration for a scope.</summary>
public sealed class ReviewConfigEvents(IServiceScopeFactory scopes, IOptions<ReviewKafkaEventSettings> events)
{
    internal bool Enabled => events.Value.Enabled;

    internal async Task ObserveAsync(string key, string type, string? repo, object effective, object metadata, CancellationToken ct)
    {
        if (!Enabled)
            return;

        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(effective)));
        await using var scope = scopes.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IReviewOutboxDispatcher>();
        await outbox.ObserveConfigAsync(key, type, repo, fingerprint, metadata, ct);
    }
}
