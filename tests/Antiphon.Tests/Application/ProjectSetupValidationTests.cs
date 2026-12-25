using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class ProjectSetupValidationTests
{
    [Test]
    public Task Setup_rejects_a_subdirectory_before_opening_a_database_connection() =>
        ProjectSetupServiceTests.RejectRepositorySubdirectoryAsync();
}
