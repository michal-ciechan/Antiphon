using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9: <see cref="IChatChannelStore"/> over the caller's <see cref="AppDbContext"/>, with the queries
/// <c>ChatChannelService</c> ran. The context's tracking is the store's unit of work.
/// </summary>
public sealed class ChatChannelStore(AppDbContext db) : IChatChannelStore
{
    public async Task<IReadOnlyList<ChatChannel>> ListWithAgentsAsync(CancellationToken ct) =>
        await db.ChatChannels
            .AsNoTracking()
            .Include(c => c.Agent)
            .OrderByDescending(c => c.LastMessageAt ?? c.CreatedAt)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<ChatChannel>> ListAsync(CancellationToken ct) =>
        await db.ChatChannels.AsNoTracking().ToListAsync(ct);

    public Task<ChatChannel?> FindAsync(Guid channelId, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().FirstOrDefaultAsync(c => c.Id == channelId, ct);

    public Task<ChatChannel?> FindTrackedAsync(Guid channelId, CancellationToken ct) =>
        db.ChatChannels.Include(c => c.Agent).FirstOrDefaultAsync(c => c.Id == channelId, ct);

    public Task<ChatChannel?> FindByConversationAsync(string provider, string conversationId, CancellationToken ct) =>
        db.ChatChannels
            .Include(c => c.Agent)
            .FirstOrDefaultAsync(c => c.Provider == provider && c.ExternalId == conversationId, ct);

    public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<Agent?> FindAgentWithBoardAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.Include(a => a.Board).SingleOrDefaultAsync(a => a.Id == agentId, ct);

    public Agent? FindAgentSnapshot(Guid agentId) =>
        db.Agents.AsNoTracking().FirstOrDefault(a => a.Id == agentId);

    public Task<bool> AnyChannelBoundToAsync(Guid agentId, CancellationToken ct) =>
        db.ChatChannels.AnyAsync(c => c.AgentId == agentId, ct);

    public void Add(ChatChannel channel) => db.ChatChannels.Add(channel);

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    public Task StampLastReplyAsync(
        string provider, string conversationId, DateTime at, string? preview, CancellationToken ct) =>
        db.ChatChannels
            .Where(c => c.Provider == provider && c.ExternalId == conversationId)
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.LastReplyAt, at)
                .SetProperty(c => c.LastReplyPreview, preview)
                .SetProperty(c => c.UpdatedAt, at), ct);
}
