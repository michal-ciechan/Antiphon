using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

public interface ICodexQuotaRunnerProbe
{
    Task<CodexQuotaReadResult?> ReadAsync(string runnerId, CodexQuotaReadRequest request, CancellationToken ct);
}
