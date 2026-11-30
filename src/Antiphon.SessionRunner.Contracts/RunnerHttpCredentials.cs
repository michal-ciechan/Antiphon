using System.Security.Cryptography;
using System.Text;

namespace Antiphon.SessionRunner.Contracts;

public static class RunnerHttpCredentials
{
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

    public static string? Read(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return null;
        try
        {
            var file = new FileInfo(path);
            if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                || file.Length is 0 or > 4096)
                return null;
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var buffer = new char[4097];
            var count = reader.ReadBlock(buffer, 0, buffer.Length);
            var value = new string(buffer, 0, count).Trim();
            return count < buffer.Length && value.Length > 0 && value.All(ch => ch is >= '!' and <= '~') ? value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
