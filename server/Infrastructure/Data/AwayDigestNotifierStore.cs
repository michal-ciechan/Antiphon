using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AwayDigestNotifierStore(AppDbContext db) : IAwayDigestNotifierStore
{
    public Task<List<ChatChannel>> ListDigestChannelsAsync(Guid? channelId, CancellationToken ct)
    {
        var query = db.ChatChannels.Where(c => c.DigestEnabled);
        if (channelId is Guid id)
        {
            query = query.Where(c => c.Id == id);
        }
        return query.ToListAsync(ct);
    }
}
