using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Fair, bounded historical source discovery in the existing outbound hosted loop. Cursors
/// are hints only: a fresh process wraps from the beginning and committed sources dedupe capture.
/// Sources and open roots have independent budgets so idle history cannot starve tails.
/// CARD-1729 Phase 9: each tick reads its pages through the <see cref="IChannelOutboundDiscoveryStore"/> of the scope
/// it opens.
/// </summary>
public sealed class ChannelOutboundDiscoveryService(
    IServiceScopeFactory scopes, ChannelReplyDispatcher dispatcher,
    IOptions<ChannelOutboundSettings> settings, ILogger<ChannelOutboundDiscoveryService> logger)
{
    internal const int PageSize = 32;
    internal const int MaximumPages = 10;
    private DateTime? _afterCreatedAt;
    private Guid _afterId;
    private DateTime? _afterRootCreatedAt;
    private Guid _afterRootId;
    internal int RootsExaminedLastTick { get; private set; }
    private readonly Dictionary<Guid, long> _promptCursors = new();
    private readonly SemaphoreSlim _tickGate = new(1, 1);

    public async Task<int> TickAsync(CancellationToken ct)
    {
        if (!settings.Value.UnifiedRecoveryEnabled)
            return 0;
        await _tickGate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IChannelOutboundDiscoveryStore>();
            RootsExaminedLastTick = 0;
            var examined = 0;
            for (var page = 0; page < settings.Value.MaximumPages; page++)
            {
                var sources = await store.ListSourcesAsync(_afterCreatedAt, _afterId, settings.Value.PageSize, ct);
                if (sources.Count == 0)
                {
                    _afterCreatedAt = null;
                    break; // Wrap on the next tick, never examine a source twice in this cycle.
                }
                foreach (var source in sources)
                {
                    examined++;
                    try
                    {
                        var next = await dispatcher.DiscoverSourceAsync(source,
                            _promptCursors.GetValueOrDefault(source.Id), ct);
                        if (next is long sequence) _promptCursors[source.Id] = sequence;
                        else _promptCursors.Remove(source.Id);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Outbound discovery failed for source {SourceId}", source.Id);
                    }
                    _afterCreatedAt = source.CreatedAt;
                    _afterId = source.Id;
                }
            }
            for (var page = 0; page < settings.Value.MaximumPages; page++)
            {
                var roots = await store.ListOpenRootsAsync(_afterRootCreatedAt, _afterRootId, settings.Value.PageSize, ct);
                if (roots.Count == 0)
                {
                    _afterRootCreatedAt = null;
                    break;
                }
                foreach (var root in roots)
                {
                    RootsExaminedLastTick++;
                    try { await dispatcher.DiscoverRootAsync(root.Id, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    { logger.LogWarning(ex, "Outbound tail discovery failed for root {RootId}", root.Id); }
                    _afterRootCreatedAt = root.CreatedAt;
                    _afterRootId = root.Id;
                }
            }
            return examined;
        }
        finally { _tickGate.Release(); }
    }
}
