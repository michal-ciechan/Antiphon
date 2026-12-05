using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Tests.TestHelpers;

internal static class DecisionQuestionTestService
{
    public static AgentTaskDecisionQuestionService Create(AppDbContext db, IEventBus? bus = null,
        ISessionRunnerDirectory? runners = null) =>
        new(new AgentTaskDecisionQuestionStore(db), new EfUnitOfWork(db),
            new TaskWorkspaceContextResolver(new TaskWorkspaceContextStore(db), new EfUnitOfWork(db), new EfRowLocks(db)), bus, runners: runners);
}
