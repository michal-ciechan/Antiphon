using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Feeds <see cref="ClassTeardownTracker.Default"/> from TUnit's global class hooks. Every project that has an After(Class)
/// and the shared database compiles this file (ClassTeardownWaitGuardTests).
/// </summary>
internal static class ClassTeardownTrackerHooks
{
    [BeforeEvery(Class)]
    public static void Enter(ClassHookContext context) =>
        ClassTeardownTracker.Default.Enter(ClassTeardownTracker.NameOf(context));

    [AfterEvery(Class)]
    public static void Exit(ClassHookContext context) =>
        ClassTeardownTracker.Default.Exit(ClassTeardownTracker.NameOf(context));
}
