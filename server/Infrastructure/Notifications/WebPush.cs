using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Notifications;

/// <summary>
/// GitHub #235: the VAPID key pair this instance signs Web Push requests with (RFC 8292). Configured keys win; otherwise a
/// P-256 pair is generated on first use and kept in <c>TeamHome:Push:KeyPath</c> with the private key protected by the
/// app's data-protection key ring.
/// </summary>
public sealed class WebPushKeys(IOptions<TeamHomeSettings> settings, IDataProtectionProvider protection, ILogger<WebPushKeys> logger)
{
    private readonly Lock _gate = new();
    private (string PublicKey, byte[] PrivateKey)? _keys;

    public string PublicKey => Load().PublicKey;

    /// <summary>The <c>Authorization: vapid t=..., k=...</c> value for a push service endpoint.</summary>
    public string Authorization(string endpoint, DateTimeOffset now)
    {
        var (publicKey, privateKey) = Load();
        var audience = new Uri(endpoint).GetLeftPart(UriPartial.Authority);
        var header = Base64Url(Encoding.UTF8.GetBytes("{\"typ\":\"JWT\",\"alg\":\"ES256\"}"));
        var claims = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["aud"] = audience,
            ["exp"] = now.AddHours(12).ToUnixTimeSeconds(),
            ["sub"] = settings.Value.Push.Subject,
        }));
        using var key = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = privateKey,
            Q = PointOf(FromBase64Url(publicKey)),
        });
        var signature = key.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"vapid t={header}.{claims}.{Base64Url(signature)}, k={publicKey}";
    }

    private (string PublicKey, byte[] PrivateKey) Load()
    {
        lock (_gate)
        {
            if (_keys is { } loaded)
                return loaded;
            var push = settings.Value.Push;
            if (!string.IsNullOrWhiteSpace(push.PublicKey) && !string.IsNullOrWhiteSpace(push.PrivateKey))
                return (_keys = (push.PublicKey.Trim(), FromBase64Url(push.PrivateKey.Trim()))).Value;

            var path = string.IsNullOrWhiteSpace(push.KeyPath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Antiphon", "web-push-vapid.json")
                : push.KeyPath.Trim();
            var protector = protection.CreateProtector("Antiphon.WebPush.Vapid");
            if (File.Exists(path))
            {
                try
                {
                    var stored = JsonSerializer.Deserialize<StoredKeys>(File.ReadAllText(path))!;
                    return (_keys = (stored.PublicKey, protector.Unprotect(FromBase64Url(stored.PrivateKey)))).Value;
                }
                catch (Exception ex) when (ex is JsonException or CryptographicException or NullReferenceException)
                {
                    logger.LogWarning(ex, "Web Push keys at {Path} could not be read; making a new pair (existing subscriptions must re-subscribe)", path);
                }
            }

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var parameters = key.ExportParameters(includePrivateParameters: true);
            var publicKey = Base64Url([0x04, .. parameters.Q.X!, .. parameters.Q.Y!]);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, JsonSerializer.Serialize(new StoredKeys(publicKey, Base64Url(protector.Protect(parameters.D!)))));
            return (_keys = (publicKey, parameters.D!)).Value;
        }
    }

    private static ECPoint PointOf(byte[] uncompressed) =>
        uncompressed.Length == 65 && uncompressed[0] == 0x04
            ? new ECPoint { X = uncompressed[1..33], Y = uncompressed[33..65] }
            : throw new CryptographicException("A VAPID public key is a 65-byte uncompressed P-256 point.");

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
    }

    private sealed record StoredKeys(string PublicKey, string PrivateKey);
}

public enum WebPushOutcome { Sent, Gone, Failed }

/// <summary>
/// GitHub #235: sends a payload-less Web Push message (a "tickle"): the browser wakes the service worker, which reads
/// <c>/api/needs-me/count</c> itself and shows the notification, so no payload encryption is needed.
/// </summary>
public sealed class WebPushSender(HttpClient http, WebPushKeys keys, TimeProvider time, ILogger<WebPushSender> logger)
{
    public async Task<WebPushOutcome> SendAsync(PushSubscription subscription, CancellationToken ct)
    {
        if (!Uri.TryCreate(subscription.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
            return WebPushOutcome.Gone;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent([]) };
        request.Headers.TryAddWithoutValidation("TTL", "86400");
        request.Headers.TryAddWithoutValidation("Urgency", "normal");
        request.Headers.TryAddWithoutValidation("Topic", "needs-me");
        request.Headers.TryAddWithoutValidation("Authorization", keys.Authorization(subscription.Endpoint, time.GetUtcNow()));
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return WebPushOutcome.Sent;
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                return WebPushOutcome.Gone;
            logger.LogInformation("Web Push to {Host} answered {Status}", endpoint.Host, (int)response.StatusCode);
            return WebPushOutcome.Failed;
        }
        catch (HttpRequestException ex)
        {
            logger.LogInformation(ex, "Web Push to {Host} failed", endpoint.Host);
            return WebPushOutcome.Failed;
        }
    }
}

/// <summary>
/// GitHub #235: every <c>TeamHome:Push:CheckSeconds</c>, works out each subscribed person's Needs me items (acting as that
/// person) and pushes to their browsers when an item appeared that was not there at the last check. The first check after
/// start only records the baseline.
/// </summary>
public sealed class NeedsMePushHostedService(
    IServiceScopeFactory scopes,
    IOptionsMonitor<TeamHomeSettings> settings,
    IOptionsMonitor<ReviewSettings> reviewSettings,
    PersonDirectory directory,
    TimeProvider time,
    ILogger<NeedsMePushHostedService> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<string, HashSet<string>> _seen = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var push = settings.CurrentValue.Push;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(15, push.CheckSeconds)), time, stoppingToken);
                if (push.Enabled)
                    await CheckOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Needs me push check failed");
            }
        }
    }

    /// <summary>One pass. Returns how many pushes were sent.</summary>
    public async Task<int> CheckOnceAsync(CancellationToken ct)
    {
        IReadOnlyList<PushSubscription> subscriptions;
        await using (var scope = scopes.CreateAsyncScope())
            subscriptions = await scope.ServiceProvider.GetRequiredService<ITeamHomeStore>().ListPushSubscriptionsAsync(ct);
        var sent = 0;
        foreach (var person in subscriptions.GroupBy(s => s.Login, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var ids = await CurrentIdsAsync(person.Key, ct);
                var isNew = _seen.TryGetValue(person.Key, out var previous) && ids.Any(id => !previous.Contains(id));
                _seen[person.Key] = ids;
                if (!isNew)
                    continue;
                await using var scope = scopes.CreateAsyncScope();
                var sender = scope.ServiceProvider.GetRequiredService<WebPushSender>();
                var store = scope.ServiceProvider.GetRequiredService<ITeamHomeStore>();
                foreach (var subscription in person)
                {
                    var outcome = await sender.SendAsync(subscription, ct);
                    await store.RecordPushResultAsync(subscription.Id, outcome == WebPushOutcome.Sent, outcome == WebPushOutcome.Gone,
                        time.GetUtcNow().UtcDateTime, ct);
                    if (outcome == WebPushOutcome.Sent)
                        sent++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Needs me push check for {Login} failed", person.Key);
            }
        }

        return sent;
    }

    private async Task<HashSet<string>> CurrentIdsAsync(string login, CancellationToken ct)
    {
        var configured = reviewSettings.CurrentValue.Viewers.TryGetValue(login, out var known) ? known : null;
        var teams = (configured?.Teams ?? []).Concat(await directory.TeamsOfAsync(login, ct)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var viewer = new ReviewViewer(login, configured?.DisplayName, teams) { LoginSource = "push" };
        await using var scope = ReviewSystemViewer.CreateScope(scopes, viewer);
        var count = await scope.ServiceProvider.GetRequiredService<NeedsMeService>().CountAsync(ct);
        return count.Ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
