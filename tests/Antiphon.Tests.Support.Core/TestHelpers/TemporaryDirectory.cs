namespace Antiphon.Tests.TestHelpers;

/// <summary>A temp directory with a prefix of the caller. Dispose also deletes the read-only files that git leaves.</summary>
internal sealed class TemporaryDirectory(string prefix) : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory(prefix).FullName;

    public void Dispose()
    {
        try { ReadOnlyDirectory.Delete(Path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
