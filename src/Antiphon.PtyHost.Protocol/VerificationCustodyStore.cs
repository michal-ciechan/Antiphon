using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.PtyHost.Protocol;

public sealed record CustodyStamp(long Revision, DateTime AtUtc);
public sealed record CustodyRoot(long Revision, int Pid, DateTime StartTimeUtc, Guid ContainerId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? LinuxBootId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? LinuxStartTicks = null);
public sealed record CustodyFailure(string Reason, DateTime AtUtc);

/// <summary>
/// CARD-1614. The namespace observed before native intent. Guid.Empty is a legacy or unreadable marker.
/// </summary>
public sealed record LinuxNamespaceRecord(int Revision, Guid NamespaceId, Guid ContainerId);

/// <summary>Original host's pre-exec placement proof. Revision 1 lacks generation authority.</summary>
public sealed record LinuxPlacementRecord(int Revision, int Pid, DateTime StartTimeUtc, Guid ContainerId, Guid NamespaceId,
    Guid StoreId = default, Guid ExecutionId = default, Guid HostInstanceId = default,
    VerificationSessionGeneration? Generation = null, Guid BootId = default, ulong StartTicks = 0, uint ControllerMask = 0);

/// <summary>
/// CARD-1614. Explicit Linux release that observed zero when a receipt is impossible.
/// Release evidence only. Never a receipt and never source-clean.
/// </summary>
public sealed record LinuxReleaseDisposition(
    int Revision, Guid StoreId, Guid ExecutionId, Guid NamespaceId,
    Guid HostInstanceId, Guid ContainerId, DateTime ReleasedAtUtc);

/// <summary>CARD-1614. First time an execution was observed Draining or post-seal Unknown. Written once.</summary>
public sealed record LinuxUnresolvedRecord(int Revision, DateTime FirstSeenUtc, string State);

/// <summary>CARD-1614. The one warning emitted after the unresolved state has lasted 30 minutes.</summary>
public sealed record LinuxUnresolvedWarning(int Revision, DateTime FirstSeenUtc, DateTime WarnedAtUtc, string State);

/// <summary>CARD-1614. Dead-host helper attempt. Written once. The response stays Unknown.</summary>
public sealed record LinuxRecoveryRecord(int Revision, Guid ContainerId, bool KillSucceeded, int KillError, DateTime AtUtc);

/// <summary>External I/O seam for durable custody writes, including the pre-rename fault boundary.</summary>
public interface IVerificationCustodyFiles
{
    byte[]? Read(string path);
    void CommitImmutable(string path, byte[] bytes);
}

public interface IVerificationCustodyWriteOperations
{
    FileStream CreateTemporary(string path);
    void Publish(string temporary, string final);
}

public sealed class VerificationCustodyWriteOperations : IVerificationCustodyWriteOperations
{
    public FileStream CreateTemporary(string path) => new(path, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, 4096, FileOptions.WriteThrough);
    public void Publish(string temporary, string final) => File.Move(temporary, final, overwrite: false);
}

public sealed class VerificationCustodyFiles(IVerificationCustodyWriteOperations? writes = null) : IVerificationCustodyFiles
{
    private readonly IVerificationCustodyWriteOperations _writes = writes ?? new VerificationCustodyWriteOperations();
    public byte[]? Read(string path)
    {
        try { return ReadPublishedBytes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static byte[] ReadPublishedBytes(string path)
    {
        // Windows can expose the final name before the publishing rename releases DELETE access.
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var length = stream.Length;
        if (length > Array.MaxLength)
            throw new IOException("Custody file is too large to read into a byte array.");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public void CommitImmutable(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = _writes.CreateTemporary(temporary))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            try { _writes.Publish(temporary, path); }
            catch (IOException) when (File.Exists(path))
            {
                // A concurrent identical replay is harmless. Never replace terminal bytes.
                if (!ReadPublishedBytes(path).AsSpan().SequenceEqual(bytes))
                    throw new VerificationCustodyException("verification_custody_integrity_error");
            }
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

/// <summary>
/// Execution-keyed append-only runtime ledger. The runner initializes the store and reservation;
/// the host opens that exact identity. Temporary files are never evidence. No TTL or delete API.
/// </summary>
public sealed class VerificationCustodyStore
{
    private readonly IVerificationCustodyFiles _files;
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
    public string Root { get; }
    public string IdentityAnchorPath => Path.TrimEndingDirectorySeparator(Root) + ".identity.json";
    public Guid StoreId { get; }

    public VerificationCustodyStore(string root, Guid? expectedStoreId = null,
        IVerificationCustodyFiles? files = null)
    {
        Root = Path.GetFullPath(root);
        _files = files ?? new VerificationCustodyFiles();
        Directory.CreateDirectory(Root);
        var identityPath = Path.Combine(Root, "store.json");
        var anchor = Read<StoreIdentity>(IdentityAnchorPath);
        // Serialize store initialization across runner processes. Losing an existing identity
        // cannot turn an old ledger into a freshly empty runner.
        var identity = Read<StoreIdentity>(identityPath);
        if (identity is null)
        {
            using var identityLock = new FileStream(Path.Combine(Root, "store.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            identity = Read<StoreIdentity>(identityPath);
            if (identity is null)
            {
                if (expectedStoreId is not null || anchor is not null || Directory.EnumerateDirectories(Root).Any()
                    || Directory.EnumerateFiles(Root).Any(p => Path.GetFileName(p) != "store.lock"))
                    throw new VerificationCustodyException("verification_custody_store_identity_missing");
                identity = new(1, Guid.NewGuid());
                Write(IdentityAnchorPath, identity);
                anchor = identity;
                Write(identityPath, identity);
            }
        }
        if (identity.SchemaVersion != 1 || identity.StoreId == Guid.Empty
            || anchor != identity
            || (expectedStoreId is { } expected && expected != identity.StoreId))
            throw new VerificationCustodyException("verification_custody_identity_mismatch");
        StoreId = identity.StoreId;
    }

    /// <summary>
    /// CARD-2791: every launch reads all reservations and takes a directory without a binding for a corrupt
    /// store. So the directory gets its name when the binding is in it. It is made beside the store, not in
    /// it: a runner that ends here leaves nothing that this or an older version reads.
    /// </summary>
    public void Reserve(VerificationExecutionBinding binding)
    {
        ValidateBinding(binding);
        var path = PathFor(binding.ExecutionId, "binding.json");
        var directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
        {
            var staging = Path.Combine(Path.TrimEndingDirectorySeparator(Root) + ".staging", Guid.NewGuid().ToString("N"));
            try
            {
                Write(Path.Combine(staging, "binding.json"), binding);
                if (TryPublishDirectory(staging, directory))
                    return;
            }
            finally
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        Write(path, binding); // Only the same binding is accepted again.
    }

    /// <returns>False when another caller has reserved the execution.</returns>
    private static bool TryPublishDirectory(string staging, string directory)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(staging, directory);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (Directory.Exists(directory)) return false;
                // Windows refuses the rename while a scanner reads the new file.
                if (attempt == 50) throw;
                Thread.Sleep(20);
            }
        }
    }

    public VerificationExecutionBinding RequireBinding(VerificationExecutionBinding expected)
    {
        ValidateBinding(expected);
        var actual = Read<VerificationExecutionBinding>(PathFor(expected.ExecutionId, "binding.json"));
        if (actual != expected)
            throw new VerificationCustodyException("verification_custody_identity_mismatch");
        return actual;
    }

    public IEnumerable<VerificationExecutionBinding> ReadReservations()
    {
        RequireStoreIdentity();
        foreach (var directory in Directory.EnumerateDirectories(Root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var id))
                throw new VerificationCustodyException("verification_custody_corrupt_store");
            var binding = Read<VerificationExecutionBinding>(PathFor(id, "binding.json"))
                ?? throw new VerificationCustodyException("verification_custody_corrupt_store");
            ValidateBinding(binding);
            if (binding.ExecutionId != id)
                throw new VerificationCustodyException("verification_custody_identity_mismatch");
            yield return binding;
        }
    }

    public T? ReadRecord<T>(VerificationExecutionBinding binding, string name) where T : class
    {
        RequireBinding(binding);
        return Read<T>(PathFor(binding.ExecutionId, name));
    }

    public bool MatchesLinuxPlacement(VerificationExecutionBinding binding, LinuxPlacementRecord expected)
    {
        RequireBinding(binding);
        var bytes = _files.Read(PathFor(binding.ExecutionId, "linux-placement.json"));
        if (bytes is null)
            return false;
        if (!bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(expected, _json)))
            throw new VerificationCustodyException("verification_custody_integrity_error");
        return true;
    }

    public void WriteRecord<T>(VerificationExecutionBinding binding, string name, T value)
    {
        RequireBinding(binding);
        Write(PathFor(binding.ExecutionId, name), value);
    }

    public byte[]? ReadReceipt(VerificationExecutionBinding binding, VerificationHostIdentity host, bool accepted)
    {
        RequireBinding(binding);
        var bytes = _files.Read(PathFor(binding.ExecutionId,
            accepted ? "accepted-receipt.json" : "producer-receipt.json"));
        if (bytes is not null) ValidateReceipt(bytes, binding, host);
        return bytes;
    }

    public byte[] SaveProducer(VerificationCustodyReceipt receipt)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, _json);
        ValidateReceipt(bytes, receipt.Binding, receipt.Host);
        RequireBinding(receipt.Binding);
        _files.CommitImmutable(PathFor(receipt.Binding.ExecutionId, "producer-receipt.json"), bytes);
        return bytes;
    }

    public void AcceptReceipt(byte[] bytes, VerificationExecutionBinding binding, VerificationHostIdentity host)
    {
        RequireBinding(binding);
        ValidateReceipt(bytes, binding, host);
        _files.CommitImmutable(PathFor(binding.ExecutionId, "accepted-receipt.json"), bytes);
    }

    public VerificationCustodyReceipt ValidateReceipt(byte[] bytes,
        VerificationExecutionBinding binding, VerificationHostIdentity host)
    {
        VerificationCustodyReceipt receipt;
        try
        {
            // Require every structural field even when its CLR default could look valid.
            using var document = JsonDocument.Parse(bytes);
            foreach (var name in new[] { "schemaVersion", "binding", "host", "stateRevision",
                         "sealedAtUtc", "observedAtUtc", "observationMethod", "activeProcesses",
                         "outputDrained", "disposition", "rootPid", "rootStartTimeUtc" })
                if (!document.RootElement.TryGetProperty(name, out _))
                    throw new JsonException("Incomplete custody receipt");
            receipt = JsonSerializer.Deserialize<VerificationCustodyReceipt>(bytes, _json)
                ?? throw new JsonException("Empty custody receipt");
        }
        catch (JsonException ex) { throw new VerificationCustodyException("verification_custody_invalid_receipt", ex); }
        ValidateBinding(binding);
        if (receipt.SchemaVersion != 1 || receipt.StateRevision < 3
            || receipt.SealedAtUtc.Kind != DateTimeKind.Utc || receipt.SealedAtUtc == default
            || receipt.ObservedAtUtc.Kind != DateTimeKind.Utc || receipt.ObservedAtUtc < receipt.SealedAtUtc
            || !receipt.OutputDrained)
            throw new VerificationCustodyException("verification_custody_invalid_receipt");
        if (receipt.Binding != binding || receipt.Host != host || host.RunnerStoreId != StoreId
            || host.HostInstanceId == Guid.Empty || host.ContainerId == Guid.Empty
            || host.HostPid <= 0 || host.HostStartTimeUtc.Kind != DateTimeKind.Utc
            || host.HostStartTimeUtc == default)
            throw new VerificationCustodyException("verification_custody_identity_mismatch");
        var exited = receipt.Disposition == VerificationCustodyState.Exited
            && receipt.ObservationMethod == VerificationCustodyBackends.ObservationMethodFor(binding.Backend)
            && receipt.ActiveProcesses == 0 && receipt.RootPid > 0
            && receipt.RootStartTimeUtc is { Kind: DateTimeKind.Utc };
        var neverStarted = receipt.Disposition == VerificationCustodyState.NeverStarted
            && receipt.ObservationMethod == VerificationCustodyBackends.NeverStartedMethod
            && receipt.ActiveProcesses is null && receipt.RootPid is null && receipt.RootStartTimeUtc is null;
        if (!exited && !neverStarted)
            throw new VerificationCustodyException("verification_custody_invalid_receipt");
        return receipt;
    }

    public string PathFor(Guid executionId, string name)
    {
        if (executionId == Guid.Empty || Path.GetFileName(name) != name || !name.EndsWith(".json", StringComparison.Ordinal))
            throw new ArgumentException("Invalid custody ledger coordinate");
        return Path.Combine(Root, executionId.ToString("N"), name);
    }

    /// <summary>
    /// CARD-0604 D-19. Membership is not enough on its own: a runner that accepted any supported
    /// backend would happily execute a Windows binding it can never honour. When the caller knows
    /// which backend this store's runner advertises, it passes it and the binding must equal it.
    /// </summary>
    public void ValidateBinding(VerificationExecutionBinding binding, string? expectedBackend = null)
    {
        RequireStoreIdentity();
        if (binding.RunnerStoreId != StoreId)
            throw new VerificationCustodyException("verification_custody_identity_mismatch");
        if (binding.ExecutionId == Guid.Empty || binding.Source is null || binding.Generation is null
            || binding.Creation is null || binding.Source.TaskId == Guid.Empty || binding.Source.SourceOperationId == Guid.Empty
            || binding.Source.LandedSha is not { Length: 40 } sha || !sha.All(Uri.IsHexDigit)
            || binding.Generation.SessionId == Guid.Empty || binding.Generation.AcceptedStartedAt.Kind != DateTimeKind.Utc
            || binding.Generation.AcceptedStartedAt == default || binding.Generation.AcceptedStartedAt.Ticks % 10 != 0
            || binding.CustodyContractVersion != 1 || !VerificationCustodyBackends.IsSupported(binding.Backend)
            || expectedBackend is not null && binding.Backend != expectedBackend
            || binding.Creation.CreationId == Guid.Empty || string.IsNullOrWhiteSpace(binding.Creation.Branch))
            throw new VerificationCustodyException("verification_custody_invalid_binding");
        foreach (var path in new[] { binding.Creation.RepositoryPath, binding.Creation.CommonGitDirectory,
                     binding.Creation.WorktreePath, binding.Creation.WorktreeGitDirectory })
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
                || !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), path, StringComparison.Ordinal))
                throw new VerificationCustodyException("verification_custody_invalid_binding");
        RequireOutsideSnapshot(Root, binding);
    }

    public void RequireOutsideSnapshot(string path, VerificationExecutionBinding binding)
    {
        var relative = Path.GetRelativePath(binding.Creation.WorktreePath, Path.GetFullPath(path));
        if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            throw new VerificationCustodyException("verification_custody_storage_inside_snapshot");
    }

    private T? Read<T>(string path) where T : class
    {
        try
        {
            var bytes = _files.Read(path);
            return bytes is null ? null : JsonSerializer.Deserialize<T>(bytes, _json)
                ?? throw new JsonException("Empty ledger record");
        }
        catch (JsonException ex) { throw new VerificationCustodyException("verification_custody_corrupt_store", ex); }
    }

    private void Write<T>(string path, T value) =>
        _files.CommitImmutable(path, JsonSerializer.SerializeToUtf8Bytes(value, _json));

    private void RequireStoreIdentity()
    {
        if (Read<StoreIdentity>(Path.Combine(Root, "store.json")) != new StoreIdentity(1, StoreId))
            throw new VerificationCustodyException("verification_custody_identity_mismatch");
        if (Read<StoreIdentity>(IdentityAnchorPath) != new StoreIdentity(1, StoreId))
            throw new VerificationCustodyException("verification_custody_identity_mismatch");
    }

    private sealed record StoreIdentity(int SchemaVersion, Guid StoreId);
}
