using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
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
                || !string.Equals(SdkDirectory, NativePath(SdkDirectory), PathComparison))
                return false;
            foreach (var file in Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(file.Path, NativePath(file.Path), PathComparison)) return false;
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

    // The final, link-resolved spelling of an existing path: a recorded input must still name itself.
    internal static string NativePath(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            var pointer = realpath(path, IntPtr.Zero);
            if (pointer == IntPtr.Zero)
                throw new IOException("realpath failed for " + path + " (errno " + Marshal.GetLastPInvokeError() + ")");
            try { return Marshal.PtrToStringUTF8(pointer)!; }
            finally { free(pointer); }
        }

        const uint ReadAttributes = 0x80, ShareAll = 7, OpenExisting = 3, BackupSemantics = 0x02000000;
        using var handle = CreateFileW(path, ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            var buffer = new StringBuilder(512);
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length >= buffer.Capacity)
            {
                buffer.EnsureCapacity(checked((int)length + 1));
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            }
            if (length > 0 && length < buffer.Capacity)
                return StripWindowsPrefix(buffer.ToString(0, (int)length));
        }
        throw new IOException("GetFinalPathNameByHandle failed for " + path + " (error " + Marshal.GetLastPInvokeError() + ")");
    }

    private static string StripWindowsPrefix(string path) =>
        path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..] :
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolved);

    [DllImport("libc")]
    private static extern void free(IntPtr pointer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
}
