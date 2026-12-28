namespace Antiphon.Tests.TestHelpers;

/// <summary>Unique NTFS scratch; the links it made are removed before the directory.</summary>
internal sealed class NativeJunctionScratch : IDisposable
{
    internal string Root { get; }
    private readonly HashSet<string> _createdEntries = [];
    internal NativeJunctionScratch()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Native Windows qualification required.");
        Root = Directory.CreateTempSubdirectory("c1061-junction-").FullName;
        NativeHardLink.RequireNtfs(Root);
    }
    internal void ExpectAbsent(string path)
    {
        if (File.Exists(path) || Directory.Exists(path) || DirectoryLink.IsLink(path))
            throw new IOException("Fixture link name must be absent.");
        _createdEntries.Add(path);
    }
    internal Task<DirectoryLink?> CreateAsync(string path, string target)
    {
        ExpectAbsent(path);
        return Task.FromResult(DirectoryLink.TryCreate(path, target));
    }
    internal void RemoveCreatedLink(string path)
    {
        if (!_createdEntries.Contains(path)) throw new InvalidOperationException("Not a fixture-owned link name.");
        if (DirectoryLink.IsLink(path)) Directory.Delete(path, recursive: false);
    }
    public void Dispose()
    {
        foreach (var path in _createdEntries) RemoveCreatedLink(path);
        Directory.Delete(Root, true);
    }
}
