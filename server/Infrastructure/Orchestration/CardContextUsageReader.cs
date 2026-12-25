using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardContextUsageReader(AppDbContext db) : ICardContextUsageReader
{
    public Task<CardDto> AttachAsync(CardDto card, ContextWindowSettings settings, ILogger? logger, CancellationToken ct) =>
        SessionContextUsage.AttachToCardAsync(new SessionContextUsageStore(db), card, settings, logger, ct);
}
