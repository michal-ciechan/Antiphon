namespace Antiphon.Tests.TestHelpers;

/// <summary>A disposable temp directory (no server types, so the scripts tests can link it).</summary>
internal sealed class ReportTempWorkspace : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-c419-").FullName;
    public void Dispose() => ReadOnlyDirectory.Delete(Path); // git fixtures leave read-only objects
}
