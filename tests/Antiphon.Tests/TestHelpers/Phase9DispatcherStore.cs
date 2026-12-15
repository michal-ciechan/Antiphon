using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-1729 Phase 9. <see cref="AgentTaskDispatcherStore"/> takes the task, session, reply and queue
/// stores over the same context. Test hosts that resolve the dispatcher from DI register this factory;
/// hosts that pass a context construct <see cref="Create"/> over that context.
/// </summary>
internal static class Phase9DispatcherStore
{
    public static AgentTaskDispatcherStore Create(AppDbContext db) => new(
        db,
        new AgentTaskStore(db),
        new AgentSessionStore(db),
        new AgentTaskReplyStore(db),
        new SessionMessageQueueStore(db),
        new EfUnitOfWork(db),
        new EfRowLocks(db),
        new EfAdvisoryLocks(db),
        new EfSetBasedWriter(db),
        new TaskDeadlineStore(db),
        new TaskProgressStore(db),
        new AgentTaskCheckStore(db),
        new AgentBundleAttachmentStore(db),
        new CardSiblingInventoryStore(db),
        new BootPromptDeliveryHistoryStore(db),
        new WorkspaceSlotReleaseStore(db),
        new DelegateBindRefusalRecoveryStore(db));

    public static IServiceCollection AddPhase9DispatcherStore(this IServiceCollection services)
    {
        services.TryAddScoped<IAgentTaskDispatcherStore>(sp => Create(sp.GetRequiredService<AppDbContext>()));
        services.TryAddScoped<IAgentTaskDispatcherPartialsStore, AgentTaskDispatcherPartialsStore>();
        return services;
    }
}
