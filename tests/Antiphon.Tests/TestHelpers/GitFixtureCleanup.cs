namespace Antiphon.Tests.TestHelpers;

internal static class GitFixtureCleanup
{
    // Some callers clean up in both the test body and finally.
    public static void Delete(string root)
    {
        if (Directory.Exists(root)) ReadOnlyDirectory.Delete(root);
    }
}
