using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
public sealed class AddReviewApprovalIntentsMigrationTests
{
    [Test]
    public void C2294_ApprovalIntentsUpgrade()
    {
        using var metadata = MigrationDatabase.Open("Host=localhost;Database=metadata_only");
        metadata.Database.GetMigrations().Count(id => id.EndsWith("_AddReviewApprovalIntents", StringComparison.Ordinal))
            .ShouldBe(1, "approval intent migration");
    }
}
