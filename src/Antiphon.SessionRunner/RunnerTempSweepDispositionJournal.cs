using System.Runtime.InteropServices;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

/// <summary>The runner keeps a disposition on its state volume until the server records it.</summary>
internal sealed class RunnerTempSweepDispositionJournal(string root,
    Func<TempSweepDisposition, CancellationToken, Task> reconcile, Action<string>? beforeMutation = null)
{
    internal async Task ReconcileAsync(CancellationToken ct)
    {
        try
        {
            if (!Directory.Exists(root))
                return;
            VerifyRoot();
            foreach (var path in Directory.EnumerateFiles(root, "*.json").Order(StringComparer.Ordinal).Take(256))
            {
                ct.ThrowIfCancellationRequested();
                var leaf = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(path);
                if (leaf.Kind != 0x8000 || leaf.Size is < 1 or > 32_768)
                    throw new IOException("Unsupported disposition record.");
                await using var stream = new AgentPinPosixReader().Open(path);
                if (stream.Length != leaf.Size || RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(path) != leaf)
                    throw new IOException("Disposition record changed before read.");
                var record = await JsonSerializer.DeserializeAsync<TempSweepDisposition>(stream, cancellationToken: ct)
                    ?? throw new JsonException("Missing disposition record.");
                if (Path.GetFileNameWithoutExtension(path) != record.Id.ToString("N"))
                    throw new IOException("Disposition filename and identity disagree.");
                // A legacy Debug journal is operator evidence. Leave it in place.
                if (record.Family == DebugEvidenceRetentionRequest.Family
                    || DebugEvidenceRetentionRequest.IncludesProductionPath(record.Path))
                    continue;
                await reconcile(record, ct);
                beforeMutation?.Invoke(path);
                RunnerWorkspaceNoFollowDelete.DeleteLinuxLeaf(path, leaf);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new RetentionAuthorityUnavailableException(ex);
        }
    }

    internal async Task RemoveAsync(PhoneHomeTempSweepRequest request, string path, string family,
        RunnerWorkspaceNoFollowDelete.LinuxLeaf leaf, long bytes, Func<Task> remove, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var run = request.Execution?.RunId ?? throw new RetentionAuthorityUnavailableException();
        var intent = new TempSweepDisposition(Guid.NewGuid(), run, request.RequestId, leaf.Identity, path, family,
            bytes, "intent");
        Persist(intent, create: true);
        try
        {
            await remove();
        }
        catch
        {
            Persist(intent with { Outcome = "interrupted" }, create: false);
            throw;
        }
        Persist(intent with { Outcome = TempSweepCodes.Removed }, create: false);
    }

    private void VerifyRoot()
    {
        if (!RunnerCompletedCardWorkspaceRemoval.UnlinkedPath(root)
            || TempSweepNative.LstatUid(root) != TempSweepNative.EffectiveUid()
            || (File.GetUnixFileMode(root) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new IOException("Disposition directory custody is unknown.");
    }

    private void Persist(TempSweepDisposition record, bool create)
    {
        try
        {
            beforeMutation?.Invoke(root);
            var existed = Directory.Exists(root);
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            VerifyRoot();
            if (!existed)
                SyncDirectory(Path.GetDirectoryName(root)!);
            var final = Path.Combine(root, record.Id.ToString("N") + ".json");
            var staging = final + "." + Guid.NewGuid().ToString("N") + ".part";
            using (var stream = new FileStream(staging, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
                JsonSerializer.Serialize(stream, record);
                stream.Flush(flushToDisk: true);
            }
            File.Move(staging, final, overwrite: !create);
            SyncDirectory(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            throw new RetentionAuthorityUnavailableException(ex);
        }
    }

    private static void SyncDirectory(string path)
    {
        using var handle = new SafeFileHandle((IntPtr)Open(path, 0x10000 | 0x20000 | 0x80000), ownsHandle: true);
        if (handle.IsInvalid || Fsync(handle) != 0)
            throw new IOException("Disposition directory flush failed.");
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(SafeFileHandle handle);
}
