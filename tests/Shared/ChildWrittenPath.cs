using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Antiphon.TestSupport;

/// <summary>A fixture marker whose exact destination is written once by its child launcher.</summary>
[SupportedOSPlatform("linux")]
internal sealed class ChildWrittenPath
{
    private const string MarkerName = "fake-host.pid";
    public string WriterPath { get; }

    public ChildWrittenPath(string fixtureRoot) => WriterPath = Path.Combine(Path.GetFullPath(fixtureRoot), MarkerName);

    public static async Task<Publication> WriteSiblingAsync(string destination, string text, CancellationToken ct)
    {
        var sibling = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var stream = new FileStream(sibling, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (stream)
                await stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
            return new Publication(sibling, destination);
        }
        catch
        {
            File.Delete(sibling);
            throw;
        }
    }

    internal sealed class Publication(string sibling, string destination) : IDisposable
    {
        private bool _committed;

        public void Commit()
        {
            const int atCwd = -100;
            const uint renameNoReplace = 1;
            if (RenameAt2(atCwd, sibling, atCwd, destination, renameNoReplace) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not publish the fixture PID at its exact destination.");
            _committed = true;
        }

        public void Dispose()
        {
            if (!_committed)
                File.Delete(sibling);
        }
    }

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int oldDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        int newDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath, uint flags);
}
