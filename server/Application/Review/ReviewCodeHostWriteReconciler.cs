using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

internal sealed class ReviewCodeHostWriteReconciler(
    IServiceScopeFactory scopes, IOptions<ReviewKafkaEventSettings> settings, TimeProvider time,
    ILogger<ReviewCodeHostWriteReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), time);
        do
        {
            await RunPassAsync(stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RunPassAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ReviewApprovalPublisher>().RecoverAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("Review approval recovery failed ({ErrorType})", ex.GetType().Name);
        }
        if (!settings.Value.Enabled)
            return;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var outbox = scope.ServiceProvider.GetRequiredService<IReviewOutboxDispatcher>();
            var router = scope.ServiceProvider.GetRequiredService<CodeHostRouter>();
            var pending = await outbox.ListPendingHostWritesAsync(time.GetUtcNow().UtcDateTime.AddMinutes(-5), stoppingToken);
            foreach (var write in pending)
                await ReconcileAsync(write, router.FindWriteAsync,
                    (data, ct) => outbox.RecordHostOutcomeAsync(write.RunId, write.Intent, data, ct), stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("Review code-host reconciliation failed ({ErrorType})", ex.GetType().Name);
        }
    }

    internal static async Task ReconcileAsync(PendingCodeHostWrite write,
        Func<CodeHostWriteIntent, CancellationToken, Task<CodeHostWriteEvidence?>> lookup,
        Func<object, CancellationToken, Task> record, CancellationToken ct)
    {
        var intent = write.Intent;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        CodeHostWriteEvidence? evidence = null;
        string? reason = null;
        try
        {
            evidence = await lookup(intent, budget.Token);
            if (evidence is null)
                reason = "no_correlated_evidence";
        }
        catch (CodeHostException ex)
        {
            reason = ex.Kind.ToString();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            reason = ex is OperationCanceledException ? "lookup_timed_out" : ex.GetType().Name;
        }

        await record(new
        {
            intent.Repo, intent.Pr, intent.Sha, result = evidence is null ? "unknown" : "ok",
            reconciled = true, reason, details = evidence,
        }, ct);
    }
}
