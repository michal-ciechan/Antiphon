using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Hangfire;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

/// <summary>
/// The recurring idle-retirement pass. CARD-1729 Phase 9: each pass resolves <see cref="IRunnerRetireStore"/> and
/// <see cref="IUnitOfWork"/> from its own scope, as it resolved the context before.
/// </summary>
public sealed class RunnerRetireJob(
    IServiceScopeFactory scopes,
    ISessionRunnerDirectory directory,
    IOptions<PhoneHomeRunnerSettings> settings,
    TimeProvider time,
    ILogger<RunnerRetireJob> logger)
{
    public const string RecurringJobId = "antiphon:runner-retire";

    [AutomaticRetry(Attempts = 0)]
    public async Task<int> RunAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IRunnerRetireStore>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        return await new RunnerRetireService(store, unitOfWork, directory, settings.Value, time, logger).RunAsync(ct);
    }
}
