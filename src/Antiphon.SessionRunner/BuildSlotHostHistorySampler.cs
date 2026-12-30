namespace Antiphon.SessionRunner;

internal sealed class BuildSlotHostHistorySampler(BuildSlotHistory history, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var host = new SystemHostStatsProbe(new());
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        do
        {
            var at = time.GetUtcNow();
            var sample = host.Read();
            history.Sample(new(at, sample?.Load1, sample?.CpuPercent, sample?.MemoryAvailableBytes / (1024 * 1024)));
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
