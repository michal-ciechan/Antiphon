using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Infrastructure.Security;

/// <summary>
/// CARD-0653: the credential behind the operator-only force-release routes. A random value in a
/// file only the operator's own account can read (Windows: owner-only ACL, set at creation; else
/// mode 0600). The server creates it; the <c>runner-slots</c> command reads it and sends it as
/// <see cref="Header"/>. A loopback address is not a credential: the public vhost reaches Kestrel
/// through Caddy and Vite as a loopback connection. The value is never logged or echoed.
/// </summary>
public static class OperatorTokenFile
{
    public const string Header = RunnerHttpCredentials.OperatorHeader;

    /// <summary>CARD-0676 F-1: the setting. It guards every operator surface, not only the runner.</summary>
    public const string PathKey = RunnerHttpCredentials.OperatorPathKey;

    /// <summary>The CARD-0653 key, still honoured when <see cref="PathKey"/> is not set.</summary>
    public const string LegacyPathKey = RunnerHttpCredentials.LegacyOperatorPathKey;

    /// <summary>The configured token path: <see cref="PathKey"/>, else its legacy alias, else empty.</summary>
    public static string ConfiguredPath(IConfiguration configuration)
    {
        var current = configuration[PathKey];
        return string.IsNullOrWhiteSpace(current) ? configuration[LegacyPathKey] ?? "" : current;
    }

    /// <summary>The configured path, or <see cref="DefaultPath"/> when none is set.</summary>
    public static string ResolvePath(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? DefaultPath() : configured;

    public static string DefaultPath() => RunnerHttpCredentials.DefaultOperatorPath();

    /// <summary>Read an already provisioned operator token, failing closed when it is unavailable.</summary>
    internal static string? ReadExisting(string path) => RunnerHttpCredentials.Read(path);

    /// <summary>
    /// Read the token, creating it with a fresh random value on first use. The value is written
    /// to an owner-only temp file and published under the final name only if that name does not
    /// exist yet, so a concurrent reader sees either no file or the whole token, and exactly one
    /// first-use caller's token wins (CARD-0676). Every other caller reads the winner's file.
    /// </summary>
    public static string ReadOrCreate(string path)
    {
        if (!RunnerHttpCredentials.IsLocalAbsolutePath(path))
            throw new InvalidOperationException("The operator token path must be absolute and local.");

        var full = Path.GetFullPath(path);
        var existing = RunnerHttpCredentials.Read(full, retryWindowsSharingViolations: true);
        if (existing is not null)
            return existing;

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = OwnerPrivateCredentialFile.Create(temp))
            {
                stream.Write(Encoding.ASCII.GetBytes(token));
                stream.Flush(flushToDisk: true);
            }

            if (TryPublish(temp, full))
                return token;
        }
        catch (IOException) when (File.Exists(full))
        {
            // Windows: another caller's no-overwrite move took the name first.
        }
        finally
        {
            File.Delete(temp);
        }

        // Another caller published theirs first; theirs is the token.
        return RunnerHttpCredentials.Read(full, retryWindowsSharingViolations: true)
            ?? throw new InvalidOperationException("The operator token file is unavailable or not owner-private.");
    }

    /// <summary>
    /// Give <paramref name="temp"/> the name <paramref name="full"/> only if that name is free, as
    /// one atomic step; false when another caller holds it. Windows' no-overwrite move is that
    /// step. On POSIX, use the platform's exclusive rename because the managed move checks
    /// then renames and hard-link publication would briefly give the credential two links.
    /// </summary>
    private static bool TryPublish(string temp, string full)
    {
        if (OperatingSystem.IsWindows())
        {
            File.Move(temp, full, overwrite: false);
            return true;
        }

        const int currentDirectory = -100;
        const uint noReplace = 1;
        const uint renameExclusive = 4;
        var result = OperatingSystem.IsMacOS() ? RenameExclusive(temp, full, renameExclusive)
            : OperatingSystem.IsLinux() ? RenameAt2(currentDirectory, temp, currentDirectory, full, noReplace)
            : throw new PlatformNotSupportedException("Operator token publication requires an exclusive rename.");
        if (result == 0)
            return true;
        var errno = Marshal.GetLastPInvokeError();
        if (errno == EEXIST)
            return false;
        throw new IOException($"Could not publish the operator token file (errno {errno}).");
    }

    private const int EEXIST = 17;

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int fromDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string from,
        int toDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);

    [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int RenameExclusive([MarshalAs(UnmanagedType.LPUTF8Str)] string from,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);

    /// <summary>Constant-time comparison. An empty expectation never matches.</summary>
    public static bool Matches(string expected, string? provided) => RunnerHttpCredentials.Matches(expected, provided);

}
