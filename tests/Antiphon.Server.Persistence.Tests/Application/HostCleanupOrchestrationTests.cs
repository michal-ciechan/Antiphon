using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class HostCleanupOrchestrationTests
{
    [Test]
    public void Cleanup_model_has_namespace_uniqueness_and_candidate_custody()
    {
        using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var run = db.Model.FindEntityType("Antiphon.Server.Domain.Entities.HostCleanupRun");
        run.ShouldNotBeNull("C826.cleanup-run-model");
        run.GetTableName().ShouldBe("HostCleanupRuns");
        run.GetIndexes().ShouldContain(index => index.IsUnique &&
            index.Properties.Select(p => p.Name).SequenceEqual(new[] { "StorageId", "LocalDate" }) &&
            index.GetFilter() == "\"Daily\" = TRUE", "C826.daily-namespace-uniqueness");
        var candidate = db.Model.FindEntityType("Antiphon.Server.Domain.Entities.HostCleanupCandidate");
        candidate.ShouldNotBeNull("C826.cleanup-candidate-model");
        candidate.GetForeignKeys().ShouldContain(key => key.PrincipalEntityType == run &&
            key.DeleteBehavior == DeleteBehavior.Restrict, "C826.protected-candidate-custody");
        foreach (var name in new[] { "HostCleanupHold", "HostMaintenanceActivity" })
            db.Model.FindEntityType("Antiphon.Server.Domain.Entities." + name)
                .ShouldNotBeNull("C826.cleanup-owned-table:" + name);
    }

}
