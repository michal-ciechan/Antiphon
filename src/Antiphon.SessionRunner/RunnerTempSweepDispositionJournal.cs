using System.Runtime.InteropServices;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

/// <summary>The runner keeps a disposition on its state volume until the server records it.</summary>
internal sealed class RunnerTempSweepDispositionJournal(string root,
    Func<TempSweepDisposition, CancellationToken, Task> reconcile)
{
    internal Action<TempSweepDisposition>? BeforeDebugCommit { get; init; }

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
                await reconcile(record, ct);
                RunnerWorkspaceNoFollowDelete.DeleteLinuxLeaf(path, leaf);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new RetentionAuthorityUnavailableException(ex);
        }
    }

    internal async Task RemoveAsync(PhoneHomeTempSweepRequest request, string path, string family,
        RunnerWorkspaceNoFollowDelete.LinuxLeaf leaf, long bytes, Func<Task> remove, CancellationToken ct,
        Guid? taskId = null, DateTime? newestWriteUtc = null, TimeProvider? clock = null,
        Action<TempSweepDisposition>? recorded = null)
    {
        ct.ThrowIfCancellationRequested();
        var run = request.Execution?.RunId ?? throw new RetentionAuthorityUnavailableException();
        var intent = new TempSweepDisposition(Guid.NewGuid(), run, request.RequestId, leaf.Identity, path, family,
            taskId.HasValue ? 0 : bytes, "intent", taskId, NewestWriteUtc: newestWriteUtc);
        Persist(intent, create: true);
        try
        {
            await remove();
        }
        catch
        {
            Finish(intent with { Outcome = "interrupted" });
            throw;
        }
        Finish(intent with { Outcome = TempSweepCodes.Removed, Bytes = bytes });

        void Finish(TempSweepDisposition disposition)
        {
            if (clock is not null)
                disposition = disposition with { CompletedAtUtc = clock.GetUtcNow().UtcDateTime };
            if (taskId.HasValue)
                BeforeDebugCommit?.Invoke(disposition);
            Persist(disposition, create: false);
            recorded?.Invoke(disposition);
        }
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
