using Antiphon.Resilience;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Entities;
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
public sealed class Phase9WorkflowTemplateStoreTests
{
    [Test]
    public async Task Resilient_reads_return_untracked_templates_with_their_group_by_name()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var provider = ReadServices(options);
        await using var db = new AppDbContext(options);
        var group = new TemplateGroup { Id = Guid.NewGuid(), Name = "phase9-group", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var later = Template("phase9-zz-template", group.Id);
        var earlier = Template("phase9-aa-template", group.Id);
        db.TemplateGroups.Add(group);
        db.WorkflowTemplates.AddRange(later, earlier);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new WorkflowTemplateStore(db, provider.GetRequiredService<DatabaseResilienceExecutor>());

        var listed = (await store.ListAsync(default)).Where(t => t.Name.StartsWith("phase9-", StringComparison.Ordinal)).ToList();
        listed.Select(t => t.Id).ToArray().ShouldBe(new[] { earlier.Id, later.Id });
        listed.ShouldAllBe(t => t.TemplateGroup != null && t.TemplateGroup.Name == "phase9-group");

        var single = await store.GetAsync(later.Id, default);
        single.TemplateGroup.ShouldNotBeNull().Name.ShouldBe("phase9-group");
        await Should.ThrowAsync<NotFoundException>(() => store.GetAsync(Guid.NewGuid(), default));

        // The reads ran on their own contexts: nothing is tracked on the store's unit of work.
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task Added_template_loads_its_group_and_tracked_edits_save_through_the_unit_of_work()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var provider = ReadServices(options);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var first = new TemplateGroup { Id = Guid.NewGuid(), Name = "phase9-first", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var second = new TemplateGroup { Id = Guid.NewGuid(), Name = "phase9-second", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        writer.TemplateGroups.AddRange(first, second);
        await writer.SaveChangesAsync();
        writer.ChangeTracker.Clear();
        var store = new WorkflowTemplateStore(writer, provider.GetRequiredService<DatabaseResilienceExecutor>());
        var unitOfWork = new EfUnitOfWork(writer);

        // Create: add, save, then load the group the DTO names.
        var template = Template("phase9-update", first.Id);
        store.Add(template);
        await unitOfWork.SaveAsync(default);
        await store.LoadGroupAsync(template, default);
        template.TemplateGroup.ShouldNotBeNull().Name.ShouldBe("phase9-first");

        // Update: the tracked row with its group; the edit commits on the unit of work's save.
        writer.ChangeTracker.Clear();
        var tracked = (await store.FindWithGroupAsync(template.Id, default)).ShouldNotBeNull();
        tracked.TemplateGroup.ShouldNotBeNull().Name.ShouldBe("phase9-first");
        tracked.TemplateGroupId = second.Id;
        tracked.Name = "phase9-renamed";
        await unitOfWork.SaveAsync(default);
        var stored = await observer.WorkflowTemplates.AsNoTracking().SingleAsync(t => t.Id == template.Id);
        stored.TemplateGroupId.ShouldBe(second.Id);
        stored.Name.ShouldBe("phase9-renamed");

        // Delete: the same tracked instance, removed on the next save.
        var doomed = (await store.FindAsync(template.Id, default)).ShouldNotBeNull();
        doomed.ShouldBeSameAs(tracked);
        store.Remove(doomed);
        await unitOfWork.SaveAsync(default);
        (await observer.WorkflowTemplates.AnyAsync(t => t.Id == template.Id)).ShouldBeFalse();
    }

    private static WorkflowTemplate Template(string name, Guid groupId) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Description = "fixture",
        YamlDefinition = "stages: []\n",
        TemplateGroupId = groupId,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    // The executor resolves a fresh AppDbContext per attempt from its own scope. Resilience is switched off: the
    // retry policy has its own tests; these prove the store's queries and their admission (untracked, no writes).
    private static ServiceProvider ReadServices(DbContextOptions<AppDbContext> options)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOptionsMonitor<ResilienceSettings>>(
            new FixedOptionsMonitor(new ResilienceSettings { Enabled = false }));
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
            new DatabaseResilienceName("phase9-workflow-templates")));
        return services.BuildServiceProvider();
    }

    private sealed class FixedOptionsMonitor(ResilienceSettings value) : IOptionsMonitor<ResilienceSettings>
    {
        public ResilienceSettings CurrentValue => value;
        public ResilienceSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<ResilienceSettings, string?> listener) => null;
    }
}
