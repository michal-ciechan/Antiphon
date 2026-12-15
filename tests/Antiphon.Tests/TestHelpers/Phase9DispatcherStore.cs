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
    public static AgentTaskDispatcherStore Create(AppDbContext db) => DelegationTestServices.CreateDispatcherStore(db);

    public static IServiceCollection AddPhase9DispatcherStore(this IServiceCollection services)
    {
        services.TryAddScoped<IAgentTaskDispatcherStore>(sp => Create(sp.GetRequiredService<AppDbContext>()));
        services.TryAddScoped<IAgentTaskDispatcherPartialsStore, AgentTaskDispatcherPartialsStore>();
        return services;
    }
}
