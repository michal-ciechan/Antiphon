using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #183 phase 2: <see cref="IAskChatStore"/> on the Antiphon database.</summary>
public sealed class AskChatStore(AppDbContext db) : IAskChatStore
{
    public async Task AddCodeAsync(ChatLinkCode code, CancellationToken ct)
    {
        db.Set<ChatLinkCode>().Add(code);
        await SaveAsync(ct);
    }

    public async Task<ChatLinkCode?> ClaimCodeAsync(string codeHash, DateTime now, CancellationToken ct)
    {
        var claimed = await db.Set<ChatLinkCode>()
            .Where(c => c.CodeHash == codeHash && c.UsedAt == null && c.ExpiresAt > now)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.UsedAt, now), ct);
        return claimed == 0 ? null : await db.Set<ChatLinkCode>().AsNoTracking().FirstOrDefaultAsync(c => c.CodeHash == codeHash, ct);
    }

    public async Task SetCodeLinkAsync(Guid codeId, Guid linkId, CancellationToken ct) =>
        await db.Set<ChatLinkCode>().Where(c => c.Id == codeId).ExecuteUpdateAsync(set => set.SetProperty(c => c.LinkId, linkId), ct);

    public Task<ChatIdentityLink?> FindActiveLinkAsync(string provider, string workspace, string providerUserId, CancellationToken ct) =>
        db.Set<ChatIdentityLink>().AsNoTracking()
            .FirstOrDefaultAsync(l => l.Provider == provider && l.Workspace == workspace && l.ProviderUserId == providerUserId && l.RevokedAt == null, ct);

    public async Task AddLinkAsync(ChatIdentityLink link, string revokedBy, CancellationToken ct)
    {
        // The filtered unique index keeps one active link per provider account; a racing second link fails its insert.
        await db.Set<ChatIdentityLink>()
            .Where(l => l.Provider == link.Provider && l.Workspace == link.Workspace && l.ProviderUserId == link.ProviderUserId && l.RevokedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(l => l.RevokedAt, link.CreatedAt).SetProperty(l => l.RevokedBy, revokedBy), ct);
        db.Set<ChatIdentityLink>().Add(link);
        await SaveAsync(ct);
    }

    public async Task<IReadOnlyList<ChatIdentityLink>> ListLinksAsync(string login, bool includeRevoked, CancellationToken ct)
    {
        var lowered = login.ToLowerInvariant();
        var links = db.Set<ChatIdentityLink>().AsNoTracking().Where(l => l.Login.ToLower() == lowered);
        if (!includeRevoked)
            links = links.Where(l => l.RevokedAt == null);
        return await links.OrderByDescending(l => l.CreatedAt).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ChatIdentityLink>> ListActiveLinksAsync(IReadOnlyCollection<string> logins, CancellationToken ct)
    {
        var lowered = logins.Select(l => l.ToLowerInvariant()).Distinct().ToList();
        return await db.Set<ChatIdentityLink>().AsNoTracking()
            .Where(l => l.RevokedAt == null && lowered.Contains(l.Login.ToLower()))
            .OrderBy(l => l.CreatedAt).ToListAsync(ct);
    }

    public async Task<bool> UpdateLinkAsync(Guid id, string login, bool? enabled, bool revoke, DateTime now, CancellationToken ct)
    {
        var lowered = login.ToLowerInvariant();
        var link = await db.Set<ChatIdentityLink>().FirstOrDefaultAsync(l => l.Id == id && l.Login.ToLower() == lowered && l.RevokedAt == null, ct);
        if (link is null)
            return false;
        if (enabled is { } on)
            link.Enabled = on;
        if (revoke)
        {
            link.RevokedAt = now;
            link.RevokedBy = login;
        }

        await SaveAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<AskDelivery>> ListDeliveriesAsync(Guid askId, CancellationToken ct) =>
        await db.Set<AskDelivery>().AsNoTracking().Where(d => d.AskId == askId).OrderBy(d => d.CreatedAt).ToListAsync(ct);

    public async Task AddDeliveryAsync(AskDelivery delivery, CancellationToken ct)
    {
        db.Set<AskDelivery>().Add(delivery);
        await SaveAsync(ct);
    }

    public async Task UpdateDeliveryAsync(Guid id, int sentVersion, int sentSeq, string? sentHash, string? channelMessageId, DateTime now,
        CancellationToken ct) =>
        await db.Set<AskDelivery>().Where(d => d.Id == id).ExecuteUpdateAsync(set => set
            .SetProperty(d => d.SentVersion, d => sentVersion > d.SentVersion ? sentVersion : d.SentVersion)
            .SetProperty(d => d.SentSeq, d => sentSeq > d.SentSeq ? sentSeq : d.SentSeq)
            .SetProperty(d => d.SentHash, d => sentHash ?? d.SentHash)
            .SetProperty(d => d.ChannelMessageId, d => channelMessageId ?? d.ChannelMessageId)
            .SetProperty(d => d.UpdatedAt, now), ct);

    public Task<AskDelivery?> FindDeliveryByMessageAsync(string provider, string conversationId, string channelMessageId, CancellationToken ct) =>
        db.Set<AskDelivery>().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Provider == provider && d.ConversationId == conversationId && d.ChannelMessageId == channelMessageId, ct);

    public Task<AskDelivery?> FindLatestOpenDeliveryAsync(string provider, string conversationId, CancellationToken ct) =>
        (from d in db.Set<AskDelivery>().AsNoTracking()
         join a in db.Set<Ask>().AsNoTracking() on d.AskId equals a.Id
         where d.Provider == provider && d.ConversationId == conversationId && a.State == AskState.Open
         orderby d.CreatedAt descending
         select d).FirstOrDefaultAsync(ct);

    public Task<AskDelivery?> FindDeliveryAsync(Guid askId, string provider, string conversationId, CancellationToken ct) =>
        db.Set<AskDelivery>().AsNoTracking()
            .FirstOrDefaultAsync(d => d.AskId == askId && d.Provider == provider && d.ConversationId == conversationId, ct);

    public async Task<bool> TryAddReceiptAsync(AskInboundReceipt receipt, CancellationToken ct)
    {
        db.Set<AskInboundReceipt>().Add(receipt);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task<IReadOnlyList<Guid>> ListAsksToRouteAsync(IReadOnlyCollection<string> kinds, int limit, CancellationToken ct)
    {
        var kindList = kinds.ToList();
        var linked = db.Set<ChatIdentityLink>().Where(l => l.RevokedAt == null && l.Enabled).Select(l => l.Login.ToLower());
        var open = await db.Set<Ask>().AsNoTracking()
            .Where(a => a.State == AskState.Open && kindList.Contains(a.Kind) && a.Recipients.Any(r => linked.Contains(r.Login.ToLower())))
            .OrderByDescending(a => a.UpdatedAt).Select(a => a.Id).Take(limit).ToListAsync(ct);
        var stale = await (
                from d in db.Set<AskDelivery>().AsNoTracking()
                join a in db.Set<Ask>().AsNoTracking() on d.AskId equals a.Id
                where d.SentVersion < a.Version
                select a.Id)
            .Distinct().Take(limit).ToListAsync(ct);
        return open.Concat(stale).Distinct().ToList();
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }
}
