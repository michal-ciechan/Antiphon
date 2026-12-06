using Antiphon.Resilience;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Resilience;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9LlmProviderStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Provider_and_routing_reads_writes_and_tracking_match_the_service()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var provider = ReadServices(options);
        await using var db = new AppDbContext(options);
        var group = new TemplateGroup { Id = Guid.NewGuid(), Name = "phase9-group", CreatedAt = At, UpdatedAt = At };
        var template = new WorkflowTemplate
        {
            Id = Guid.NewGuid(), Name = "phase9-template", Description = "d", YamlDefinition = "stages: []\n",
            TemplateGroupId = group.Id, CreatedAt = At, UpdatedAt = At,
        };
        LlmProvider Provider(string name) => new()
        {
            Id = Guid.NewGuid(), Name = name, ProviderType = ProviderType.OpenAI, ApiKey = "sk-x", BaseUrl = "",
            DefaultModel = "m", CreatedAt = At, UpdatedAt = At,
        };
        var zed = Provider("phase9-zed");
        var alpha = Provider("phase9-alpha");
        ModelRouting Routing(string stage, Guid? templateId) => new()
        {
            Id = Guid.NewGuid(), StageName = stage, ModelName = "m", ProviderId = alpha.Id, WorkflowTemplateId = templateId, CreatedAt = At,
        };
        var plan = Routing("plan", template.Id);
        var code = Routing("code", template.Id);
        var global = Routing("b-global", null);
        db.AddRange(group, template, zed, alpha, plan, code, global);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new LlmProviderStore(db, provider.GetRequiredService<DatabaseResilienceExecutor>());
        var work = new EfUnitOfWork(db);

        (await store.ListAsync(default)).Where(p => p.Name.StartsWith("phase9-", StringComparison.Ordinal))
            .Select(p => p.Id).ShouldBe([alpha.Id, zed.Id]);
        (await store.GetAsync(zed.Id, default)).Name.ShouldBe("phase9-zed");
        await Should.ThrowAsync<NotFoundException>(() => store.GetAsync(Guid.NewGuid(), default));
        (await store.ProviderExistsAsync(alpha.Id, default)).ShouldBeTrue();
        (await store.ProviderExistsAsync(Guid.NewGuid(), default)).ShouldBeFalse();
        (await store.TemplateExistsAsync(template.Id, default)).ShouldBeTrue();
        (await store.TemplateExistsAsync(Guid.NewGuid(), default)).ShouldBeFalse();
        Guid[] mine = [global.Id, code.Id, plan.Id];
        (await store.ListRoutingsAsync(default)).Select(r => r.Id).Where(mine.Contains).ShouldBe([global.Id, code.Id, plan.Id]);
        (await store.ListRoutingsByTemplateAsync(template.Id, default)).Select(r => r.StageName).ShouldBe(["code", "plan"]);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = (await store.FindAsync(zed.Id, default)).ShouldNotBeNull();
        db.Entry(tracked).State.ShouldBe(EntityState.Unchanged);
        tracked.Name = "phase9-renamed";
        var routing = (await store.FindRoutingAsync(plan.Id, default)).ShouldNotBeNull();
        store.RemoveRouting(routing);
        store.AddRouting(Routing("review", template.Id));
        var added = Provider("phase9-added");
        store.Add(added);
        await work.SaveAsync(default);
        store.Remove(tracked);
        await work.SaveAsync(default);

        await using var observer = new AppDbContext(options);
        (await observer.LlmProviders.AnyAsync(p => p.Id == zed.Id)).ShouldBeFalse();
        (await observer.LlmProviders.AnyAsync(p => p.Id == added.Id)).ShouldBeTrue();
        (await observer.ModelRoutings.Where(r => r.WorkflowTemplateId == template.Id).Select(r => r.StageName).OrderBy(s => s).ToListAsync())
            .ShouldBe(["code", "review"]);
        (await store.FindAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindRoutingAsync(Guid.NewGuid(), default)).ShouldBeNull();
    }

    private static ServiceProvider ReadServices(DbContextOptions<AppDbContext> options)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOptionsMonitor<ResilienceSettings>>(new FixedOptionsMonitor(new ResilienceSettings { Enabled = false }));
        services.AddSingleton<ResilienceTelemetry>();
        services.AddSingleton<IResilienceJitter>(new FixedResilienceJitter(1));
        services.AddSingleton<ResiliencePipelineCache>();
        services.AddSingleton<DatabaseAttemptExecutor>();
        services.AddScoped(_ => new AppDbContext(options));
        services.AddSingleton(sp => new DatabaseResilienceExecutor(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<DatabaseAttemptExecutor>(),
            sp.GetRequiredService<IOptionsMonitor<ResilienceSettings>>(),
            sp.GetRequiredService<TimeProvider>(),
            new DatabaseResilienceName("phase9-llm-providers")));
        return services.BuildServiceProvider();
    }

    private sealed class FixedOptionsMonitor(ResilienceSettings value) : IOptionsMonitor<ResilienceSettings>
    {
        public ResilienceSettings CurrentValue => value;
        public ResilienceSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<ResilienceSettings, string?> listener) => null;
    }
}
