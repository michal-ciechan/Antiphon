using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentTuiProfileImportStoreTests
{
    [Test]
    public async Task Duplicate_profile_is_retryable_and_rollback_removes_the_first_insert()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new AgentTuiProfileImportStore(db);
        var unitOfWork = new EfUnitOfWork(db);
        var ct = CancellationToken.None;
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;

        await using (var tx = await unitOfWork.BeginAsync(ct, IsolationLevel.Serializable))
        {
            var first = Profile(id);
            store.AddProfile(first);
            await unitOfWork.SaveAsync(ct);
            store.GetTrackedProfile(id).ShouldBeSameAs(first);
            (await store.ProfilesExistAsync(ct)).ShouldBeTrue();
            (await store.LoadDefaultAsync(ct)).ShouldBeSameAs(first);

            store.AddProfile(Profile(Guid.NewGuid()));
            var conflict = await Should.ThrowAsync<DbUpdateException>(() => unitOfWork.SaveAsync(ct));
            store.ClassifyFailure(conflict).ShouldBe(AgentTuiImportFailure.Retryable);
            await tx.RollbackAsync(ct);
        }

        unitOfWork.Discard();
        (await store.ProfilesExistAsync(ct)).ShouldBeFalse();

        AgentTuiProfile Profile(Guid profileId) => new()
        {
            Id = profileId, DisplayName = "Phase 9 importer", Kind = AgentKind.ClaudeCode,
            IsEnabled = true, IsDefault = true, Source = AgentTuiProfileSource.ImportedFile,
            SourceDefinitionName = "phase9", CreatedAt = now, UpdatedAt = now,
        };
    }
}
