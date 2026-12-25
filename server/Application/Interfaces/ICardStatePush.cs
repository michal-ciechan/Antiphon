using Antiphon.Server.Application.Dtos;

namespace Antiphon.Server.Application.Interfaces;

public interface ICardStatePush
{
    Task<TrackerCardStatePushResult?> PushForCardAsync(Guid cardId, CancellationToken ct);
}
