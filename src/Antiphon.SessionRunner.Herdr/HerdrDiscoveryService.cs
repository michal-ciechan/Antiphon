namespace Antiphon.SessionRunner;

/// <summary>One best-effort startup sample for idle runners. Normal validations refresh it.</summary>
internal sealed class HerdrDiscoveryService(HerdrClient client, ILogger<HerdrDiscoveryService> logger,
    TimeProvider? clock = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (!client.Settings.Enabled || client.LastValidation.Profile is not null || stoppingToken.IsCancellationRequested)
            return;

        using var deadline = new CancellationTokenSource(
            TimeSpan.FromMilliseconds(Math.Max(1, client.Settings.ConnectTimeoutMs)), clock ?? TimeProvider.System);
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);
        try
        {
            await client.ConnectAndValidateAsync(probe.Token);
        }
        catch (OperationCanceledException) when (probe.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HerdrBackendUnavailableException or HerdrProtocolException or HerdrApiException
            or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or ArgumentException)
        {
            logger.LogDebug("Herdr startup discovery unavailable ({Failure})", ex.GetType().Name);
        }
    }
}
