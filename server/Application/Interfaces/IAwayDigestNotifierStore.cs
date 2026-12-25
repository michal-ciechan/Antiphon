using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the channel read behind <c>AwayDigestNotifier</c>; the caller's unit of work saves the
/// stamp it sets on a tracked channel.
/// </summary>
public interface IAwayDigestNotifierStore
{
    /// <summary>The digest-enabled channels (tracked), only <paramref name="channelId"/> when one is given.</summary>
    Task<List<ChatChannel>> ListDigestChannelsAsync(Guid? channelId, CancellationToken ct);
}
