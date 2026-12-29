using System.Reflection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class HerdrStatusCorroborationSaveTests
{
    /// <summary>One session's incident that cannot be saved must not be sent again with the next session's: a row that
    /// never saves would silence every later session of the sweep.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_incident_that_could_not_be_saved_is_not_sent_with_the_next_session(bool cancelledByAnother)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var fault = new ThrowOnceSaveInterceptor(when: context => context.ChangeTracker.Entries<AgentIncident>()
            .Any(e => e.State == EntityState.Added), fault: cancelledByAnother ? new OperationCanceledException() : null);
        var client = DispatchProxy.Create<ISessionRunnerClient, HerdrStatusCorroborationUnitTests.RunnerProxy>();
        var now = DateTime.UtcNow;
        await using (var seed = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            for (var i = 0; i < 2; i++)
            {
                var session = Guid.NewGuid();
                seed.AgentSessions.Add(new AgentSession
                {
                    Id = session, DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running,
                    SessionBackend = SessionBackend.Herdr, Cwd = Path.GetTempPath(), CreatedAt = now, StartedAt = now, LastSeenAt = now,
                });
                seed.Agents.Add(new Agent
                {
                    Id = Guid.NewGuid(), Name = $"herdr-{i}", Slug = $"herdr-{i}", WorkingDirectory = Path.GetTempPath(),
                    Status = AgentStatus.Running, PersistentSessionId = session.ToString("D"), CreatedAt = now, UpdatedAt = now,
                });
                ((HerdrStatusCorroborationUnitTests.RunnerProxy)(object)client).Status[session] = ("working", now.AddHours(-1));
            }

            await seed.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(
            TestDbFixture.CreateDbContextOptions(schema.ConnectionString)).AddInterceptors(fault).Options));
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IHerdrStatusCorroborationStore, HerdrStatusCorroborationStore>();
        // Only the parts that record an incident without an alert.
        services.AddScoped(provider => new AgentSupervisorService(new AgentSupervisorStore(provider.GetRequiredService<AppDbContext>()),
            provider.GetRequiredService<IUnitOfWork>(), null!, null!, null!, null!, null!, null!, null!, null!, null!, client,
            new MockEventBus(), null!, Options.Create(new SupervisionSettings()), TimeProvider.System,
            NullLogger<AgentSupervisorService>.Instance, null!));
        await using var root = services.BuildServiceProvider();
        var scopes = root.GetRequiredService<IServiceScopeFactory>();
        var runtime = new AgentSessionRuntime(client, new MockEventBus(), Options.Create(new AgentSessionSettings
            { SessionLogPath = Path.Combine(Path.GetTempPath(), "z08-corroboration") }), scopes, TimeProvider.System,
            NullLogger<AgentSessionRuntime>.Instance);
        var service = new HerdrStatusCorroborationService(scopes, runtime, client, Options.Create(new SupervisionSettings()),
            NullLogger<HerdrStatusCorroborationService>.Instance);
        async Task<int> StoredAsync()
        {
            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            return await verify.AgentIncidents.CountAsync();
        }

        (await service.SweepAsync(CancellationToken.None)).ShouldBe(1);
        (await StoredAsync()).ShouldBe(1);
        (await service.SweepAsync(CancellationToken.None)).ShouldBe(1);
        (await StoredAsync()).ShouldBe(2);
    }
}
