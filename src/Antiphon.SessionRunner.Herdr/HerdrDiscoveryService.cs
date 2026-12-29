namespace Antiphon.SessionRunner;

/// <summary>One best-effort startup sample for idle runners. Normal validations refresh it.</summary>
internal sealed class HerdrDiscoveryService(HerdrClient client, ILogger<HerdrDiscoveryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (!client.Settings.Enabled || client.LastValidation.Profile is not null || stoppingToken.IsCancellationRequested)
            return;

        try
        {
            // HerdrClient bounds the ping through its reply and links shutdown to the same request.
            await client.ConnectAndValidateAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HerdrBackendUnavailableException or HerdrProtocolException or HerdrApiException
            or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or ArgumentException)
        {
            logger.LogDebug("Herdr startup discovery unavailable ({Failure})", ex.GetType().Name);
        }
    }
}
