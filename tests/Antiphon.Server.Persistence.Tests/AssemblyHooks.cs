using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 decision 4. A <c>[Before(Assembly)]</c> in another assembly does not run here, so this
/// mirror owns the boot guard and the database lifecycle. It starts no pty and no checkpoint run.
/// </summary>
internal static class AssemblyHooks
{
    [Before(Assembly)]
    public static async Task InitializeAsync(AssemblyHookContext context)
    {
        ProductionRunnerGuard.PointEveryProgramBootAwayFromTheProductionRunner();
        await TestDbFixture.InitializeAsync(context);
    }

    [After(Assembly)]
    public static async Task DisposeAsync()
    {
        await TestDbFixture.DisposeAsync();
    }
}