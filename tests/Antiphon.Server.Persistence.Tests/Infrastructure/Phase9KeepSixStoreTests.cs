using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9KeepSixStoreTests
{
    [Test]
    public async Task Duplicate_insert_and_stale_update_preserve_the_settings_conflict()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var winner = new AppDbContext(options);
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "keep-six", WorkingDirectory = Path.GetTempPath(),
            Slug = "keep-six", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        winner.Agents.Add(agent);
        var winningStore = new KeepSixStore(winner);
        winningStore.Add(new KeepSixOrchestrator { AgentId = agent.Id, Revision = 1 });
        await winningStore.SaveSettingsAsync(0, default);

        await using var loser = new AppDbContext(options);
        var losingStore = new KeepSixStore(loser);
        losingStore.Add(new KeepSixOrchestrator { AgentId = agent.Id, Revision = 1 });
        var duplicate = await Should.ThrowAsync<ConflictException>(() => losingStore.SaveSettingsAsync(0, default));
        duplicate.Message.ShouldBe("Keep-six revision is no longer 0.");
        new EfUnitOfWork(loser).Discard();

        var stale = (await losingStore.FindForWriteAsync(agent.Id, default)).ShouldNotBeNull();
        var current = (await winningStore.FindForWriteAsync(agent.Id, default)).ShouldNotBeNull();
        current.Revision = 2;
        await winningStore.SaveExistingAsync(default);
        stale.Revision = 2;
        stale.HoldReason = "stale hold";
        var conflict = await Should.ThrowAsync<ConflictException>(() => losingStore.SaveExistingAsync(default));
        conflict.Message.ShouldBe("Keep-six revision changed during the write.");
        var stored = (await losingStore.ReadRowsAsync([agent.Id], default))[agent.Id];
        stored.Revision.ShouldBe(2);
        stored.HoldReason.ShouldBeNull();
    }
}
