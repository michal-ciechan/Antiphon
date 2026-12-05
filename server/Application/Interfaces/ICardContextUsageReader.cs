using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Interfaces;

public interface ICardContextUsageReader
{
    Task<CardDto> AttachAsync(CardDto card, ContextWindowSettings settings, ILogger? logger, CancellationToken ct);
}
