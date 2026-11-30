using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

public sealed record CleanExternalInput(string Path, long Size, string Sha256);

public readonly record struct CleanExternalInputs(string SdkVersion, string SdkDirectory, FilesystemIdentity SdkIdentity,
    string PackageRoot, IReadOnlyList<CleanExternalInput> Files)
{
    private const long MaxImportBytes = 8 * 1024 * 1024;
    private static readonly Regex VersionShape = new(@"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Sha256Shape = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    [JsonIgnore]
    internal string Digest => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, CheckpointApp.Json)));

    internal static bool ValidVersion(string value) => VersionShape.IsMatch(value);

    internal bool IsComplete()
    {
        if (SdkVersion is null || !ValidVersion(SdkVersion) || !Canonical(SdkDirectory) || !Canonical(PackageRoot)
            || !SdkIdentity.IsBound || Path.GetFileName(SdkDirectory) != SdkVersion || Files is not { Count: > 0 and <= 5000 })
            return false;
        var previous = "";
        var seenSdk = false;
        foreach (var file in Files)
        {
            if (file is null || !Canonical(file.Path) || string.CompareOrdinal(previous, file.Path) >= 0
                || file.Size is < 0 or > MaxImportBytes || file.Sha256 is null || !Sha256Shape.IsMatch(file.Sha256))
                return false;
            var sdk = Inside(SdkDirectory, file.Path);
            if (!sdk && !Inside(PackageRoot, file.Path)) return false;
            seenSdk |= sdk;
            previous = file.Path;
        }
        return seenSdk;
    }

    internal bool MatchesDisk(CancellationToken cancellationToken = default)
    {
        if (!IsComplete()) return false;
        var context = CheckpointCleanupDefaults.Context;
        try
        {
            if (!SdkIdentity.SameAs(FilesystemIdentityReader.Read(context.Io, SdkDirectory))
                || !string.Equals(SdkDirectory, CleanProjectPath.NativePath(SdkDirectory), PathComparison))
                return false;
            foreach (var file in Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(file.Path, CleanProjectPath.NativePath(file.Path), PathComparison)) return false;
                if (Capture(file.Path, cancellationToken) != file) return false;
            }
            return true;
        }
        catch (IOException) when (cancellationToken.IsCancellationRequested) { cancellationToken.ThrowIfCancellationRequested(); throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal static CleanExternalInput Capture(string path, CancellationToken cancellationToken)
    {
        var (size, sha256) = CheckpointFileReader.Digest(CheckpointCleanupDefaults.Context,
            Path.GetDirectoryName(path)!, path, MaxImportBytes, cancellationToken);
        return new CleanExternalInput(path, size, sha256.ToLowerInvariant());
    }

    private static bool Canonical(string? path)
    {
        if (path is null || !Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0
            || Path.EndsInDirectorySeparator(path)) return false;
        try { return Path.GetFullPath(path) == path; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private static bool Inside(string root, string path) => path.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);
}
