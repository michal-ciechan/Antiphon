using System.Security.Cryptography;
using System.Text;

namespace Antiphon.SessionRunner.Contracts;

public static class RunnerHttpCredentials
{
    private const int MaxFileBytes = 4096;
    public const string WorkspaceSecretPathKey = "SessionRunner:WorkspaceSlotSecretPath";
    public const string OperatorHeader = "X-Antiphon-Operator-Token";
    public const string OperatorPathKey = "Operator:TokenPath";
    public const string LegacyOperatorPathKey = "PhoneHomeRunner:OperatorTokenPath";

    public static string DefaultOperatorPath()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Antiphon", "operator-token");

        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(dataHome))
            dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(dataHome, "antiphon", "operator-token");
    }

    public static bool Matches(string? expected, string? presented) =>
        !string.IsNullOrEmpty(expected) && !string.IsNullOrEmpty(presented)
        && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(expected)),
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)));

    public static bool IsLocalAbsolutePath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && !path.Contains('\0') && Path.IsPathFullyQualified(path)
        && !path.StartsWith("//", StringComparison.Ordinal)
        && (!OperatingSystem.IsWindows() || (char.IsAsciiLetter(path[0]) && path[1] == ':' && !path.AsSpan(2).Contains(':')
            && OwnerPrivateCredentialFile.IsFixedWindowsDrive(path)));

    public static string? Read(string? path, bool retryWindowsSharingViolations = false)
    {
        if (!IsLocalAbsolutePath(path))
            return null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = OwnerPrivateCredentialFile.OpenRead(Path.GetFullPath(path!));
                if (stream is null || stream.Length is 0 or > MaxFileBytes)
                    return null;

                // Check bytes before decoding or trimming, including growth after the length check.
                var bytes = new byte[MaxFileBytes + 1];
                var count = stream.ReadAtLeast(bytes, bytes.Length, false);
                if (count > MaxFileBytes)
                    return null;
                using var reader = new StreamReader(new MemoryStream(bytes, 0, count));
                var chars = new char[count];
                var decoded = reader.ReadBlock(chars);
                var value = new string(chars, 0, decoded).Trim();
                return value.Length > 0 && value.All(ch => ch is >= '!' and <= '~') ? value : null;
            }
            catch (IOException ex) when (retryWindowsSharingViolations && OperatingSystem.IsWindows()
                && (ex.HResult & 0xffff) is 32 or 33 && attempt < 40)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(25));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                or System.Security.SecurityException or EntryPointNotFoundException)
            {
                return null;
            }
        }
    }
}
