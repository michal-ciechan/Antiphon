using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IHostLoadIngestStore
{
    Task<HostLoadIngestCursor?> FindCursorAsync(string runnerId, CancellationToken ct);
    Task<List<HostLoadSampleIdentity>> FindIdentitiesAsync(
        IEnumerable<(Guid Store, Guid Boot, long Seq)> keys, CancellationToken ct);
    void AddIdentity(HostLoadSampleIdentity identity);
    void AddSample(HostLoadSampleRecord sample);
    void AddCursor(HostLoadIngestCursor cursor);
}
