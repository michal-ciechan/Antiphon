using System.Data;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TuiProfileStoreTests
{
    [Test]
    public async Task Profile_reads_are_detached_and_a_conflicting_write_rolls_back_the_tracked_default()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var cancellationToken = CancellationToken.None;
        var original = NewProfile("phase9 default", isDefault: true);
        await using (var db = new AppDbContext(options))
        {
            var store = new AgentTuiProfileStore(db);
            store.AddProfile(original);
            await new EfUnitOfWork(db).SaveAsync(cancellationToken);
        }

        await using (var db = new AppDbContext(options))
        {
            var store = new AgentTuiProfileStore(db);
            var unitOfWork = new EfUnitOfWork(db);
            var read = (await store.ReadProfileAsync(original.Id, cancellationToken)).ShouldNotBeNull();
            db.Entry(read).State.ShouldBe(EntityState.Detached);

            await using var transaction = await unitOfWork.BeginAsync(cancellationToken, IsolationLevel.Serializable);
            var previousDefault = (await store.LoadOtherDefaultsAsync(null, cancellationToken)).ShouldHaveSingleItem();
            previousDefault.IsDefault = false;
            await unitOfWork.SaveAsync(cancellationToken);
            (await store.HasDefaultAsync(cancellationToken)).ShouldBeFalse();

            store.AddProfile(NewProfile(original.DisplayName, isDefault: true));
            var failure = await Should.ThrowAsync<DbUpdateException>(() => unitOfWork.SaveAsync(cancellationToken));
            store.IsWriteConflict(failure).ShouldBeTrue();
            await transaction.RollbackAsync(cancellationToken);
        }

        await using (var db = new AppDbContext(options))
        {
            var store = new AgentTuiProfileStore(db);
            var restored = (await store.ListProfilesAsync(cancellationToken)).ShouldHaveSingleItem();
            restored.Id.ShouldBe(original.Id);
            restored.IsDefault.ShouldBeTrue();
        }
    }

    private static AgentTuiProfile NewProfile(string name, bool isDefault)
    {
        var now = DateTime.UtcNow;
        return new AgentTuiProfile
        {
            Id = Guid.NewGuid(),
            DisplayName = name,
            Kind = AgentKind.OpenCode,
            IsEnabled = true,
            IsDefault = isDefault,
            Source = AgentTuiProfileSource.Operator,
            CreatedAt = now,
            UpdatedAt = now
        };
    }
}
