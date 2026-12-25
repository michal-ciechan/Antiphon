using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

public sealed class PhoneHomeCodexQuotaRunnerProbe(ISessionRunnerDirectory runners) : ICodexQuotaRunnerProbe
{
    public async Task<CodexQuotaReadResult?> ReadAsync(string runnerId, CodexQuotaReadRequest request, CancellationToken ct)
    {
        try
        {
            return runners.Resolve(runnerId) is IPhoneHomeRunnerClient runner
                ? await runner.ReadCodexQuotaAsync(request, ct) : null;
        }
        catch (ServiceUnavailableException)
        {
            return null;
        }
    }
}
