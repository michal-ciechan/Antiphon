using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #97: the <c>ReviewViewerIdentities</c> table. Identity and host are stored trimmed and lowercased.</summary>
public interface IReviewViewerIdentityStore
{
    ReviewViewerIdentity? Find(string identity, string host);

    void Upsert(string identity, string host, string login, DateTimeOffset updatedAt);

    void Delete(string identity, string host);

    IReadOnlyList<ReviewViewerIdentity> LoadAll();
}
