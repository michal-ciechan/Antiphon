using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public sealed record ExpectationOperatorChannel(Guid Id, string Provider, string ExternalId);
public sealed record ExpectationOperatorRoute(bool Enabled, string Provider, string ExternalId);

public interface IExpectationOperatorDeliveryStore
{
    Task<string> ResolveDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing, CancellationToken ct);
    Task<List<Guid>> ReadDueIdsAsync(string directiveId, string digest, DateTime now, int repeatMinutes, CancellationToken ct);
    Task<ExpectationOperatorChannel?> FindEnabledChannelAsync(Guid id, CancellationToken ct);
    Task<ExpectationOperatorRoute?> FindRouteAsync(Guid id, CancellationToken ct);
    Task<ExpectationNudge> ReadNudgeAsync(Guid id, CancellationToken ct);
    Task<bool> HasOpenEpisodeAsync(Guid[] ids, string digest, CancellationToken ct);
    Task AddAuditAsync(Guid commentId, string checkEventIdsJson, string detail, string author, DateTime at, CancellationToken ct);
    Task AddNudgeAuditAsync(Guid id, string detail, string author, TimeProvider time, CancellationToken ct);
}
