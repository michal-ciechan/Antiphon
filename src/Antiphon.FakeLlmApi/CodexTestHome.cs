using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.FakeLlmApi;

internal sealed record CodexTestHomeInputs(
    string TempRoot,
    string LocalAppData,
    string? ProfileHome,
    string? EnvironmentHome = null,
    string? EnvironmentUserProfile = null,
    string? ParentCodexHome = null,
    string? UserCodexHome = null,
    string? EnvironmentDriveHome = null,
    bool IgnorePathCase = false);

internal static class CodexTestHome
{
    internal static readonly AsyncLocal<CodexTestHomeInputs?> RuntimeInputsOverride = new();

    internal static CodexTestHomeInputs RuntimeInputs()
    {
        if (RuntimeInputsOverride.Value is { } inputs)
            return inputs;

        if (OperatingSystem.IsWindows())
        {
            var drive = Environment.GetEnvironmentVariable("HOMEDRIVE");
            var homePath = Environment.GetEnvironmentVariable("HOMEPATH");
            return new CodexTestHomeInputs(
                Path.GetTempPath(),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify),
                Environment.GetEnvironmentVariable("HOME"),
                Environment.GetEnvironmentVariable("USERPROFILE"),
                Environment.GetEnvironmentVariable("CODEX_HOME"),
                Environment.GetEnvironmentVariable("CODEX_HOME", EnvironmentVariableTarget.User),
                !string.IsNullOrEmpty(drive) && !string.IsNullOrEmpty(homePath) ? drive + homePath : null);
        }

        if (OperatingSystem.IsLinux())
        {
            return new CodexTestHomeInputs(
                Path.GetTempPath(),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
                LinuxProfileHome(),
                Environment.GetEnvironmentVariable("HOME"),
                ParentCodexHome: Environment.GetEnvironmentVariable("CODEX_HOME"));
        }

        throw Refusal("directory identity is unavailable on this platform");
    }

    internal static string ValidateDisposable(string candidate, CodexTestHomeInputs inputs)
    {
        var windows = OperatingSystem.IsWindows();
        var temp = ResolveDirectory(inputs.TempRoot, windows, requireExisting: true);
        var home = ResolveDirectory(candidate, windows);
        if (!IsAtOrBelow(home.Identity, temp.Identity, windows)
            || string.Equals(home.Identity, temp.Identity, windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw Refusal("the disposable home must be below the fixture temp root");
        }

        var headed = Path.Combine(inputs.LocalAppData, "Antiphon", "codex-test-home");
        RejectProtected(headed);
        RejectProtected(inputs.ParentCodexHome);
        RejectProtected(inputs.UserCodexHome);

        var profiles = new[] { inputs.ProfileHome, inputs.EnvironmentHome, inputs.EnvironmentUserProfile, inputs.EnvironmentDriveHome };
        if (profiles.All(string.IsNullOrEmpty))
            throw Refusal("the user profile could not be determined");
        foreach (var profile in profiles)
        {
            if (!string.IsNullOrEmpty(profile))
                RejectProtected(Path.Combine(profile, ".codex"));
        }

        return home.Path;

        void RejectProtected(string? protectedPath)
        {
            if (!string.IsNullOrEmpty(protectedPath)
                && IsAtOrBelow(home.Identity, ResolveDirectory(protectedPath, windows).Identity, windows))
            {
                throw Refusal("the disposable home resolves to a protected directory");
            }
        }
    }

    internal static bool IsAtOrBelow(string path, string root, bool windows)
    {
        var separator = windows ? '\\' : '/';
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (windows)
        {
            path = path.Replace('/', separator);
            root = root.Replace('/', separator);
        }

        var prefix = root.AsSpan().TrimEnd(separator);
        var selected = path.AsSpan().TrimEnd(separator);
        return selected.StartsWith(prefix, comparison)
            && (selected.Length == prefix.Length || selected[prefix.Length] == separator);
    }

    private readonly record struct ResolvedDirectory(string Path, string Identity);

    private static ResolvedDirectory ResolveDirectory(string path, bool windows, bool requireExisting = false)
    {
        try
        {
            if (windows)
                path = WindowsLocalPath(path);
            if (!Path.IsPathFullyQualified(path))
                throw Refusal("a fully qualified directory path is required");

            // A lexical collapse of '..' on POSIX would change the meaning after a linked component.
            if (!windows && path.Split('/').Contains(".."))
                throw Refusal("a directory path contains parent traversal");

            var ancestor = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var suffix = new Stack<string>();
            while (GetAttributesIfPresent(ancestor) is null)
            {
                // Some filesystems report a dangling reparse point as missing. Only an absent
                // component may be carried forward as part of the as-yet-uncreated suffix.
                if (requireExisting || new DirectoryInfo(ancestor).LinkTarget is not null
                    || Path.GetDirectoryName(ancestor) is not { } parent)
                {
                    throw Refusal("an existing directory ancestor could not be resolved");
                }

                suffix.Push(Path.GetFileName(ancestor));
                ancestor = parent;
            }

            if (!Directory.Exists(ancestor))
                throw Refusal("an existing directory ancestor could not be resolved");

            var resolved = windows ? ResolveWindows(ancestor) : ResolveLinux(ancestor);
            foreach (var component in suffix)
                resolved = new ResolvedDirectory(Path.Combine(resolved.Path, component), Path.Combine(resolved.Identity, component));

            return resolved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw Refusal("a directory path could not be resolved");
        }
    }

    internal static FileAttributes? GetAttributesIfPresent(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static string WindowsLocalPath(string path)
    {
        path = path.Replace('/', '\\');
        const string extendedPrefix = @"\\?\";
        var extended = path.StartsWith(extendedPrefix, StringComparison.Ordinal);
        if (extended)
            path = path[extendedPrefix.Length..];

        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw Refusal("the Windows directory does not name a comparable local drive path");

        var invalidCharacters = Path.GetInvalidFileNameChars();
        foreach (var component in path[3..].Split('\\'))
        {
            if (component.Length == 0 || (!extended && component is "." or ".."))
                continue;
            if (component.EndsWith('.') || component.EndsWith(' ')
                || component.IndexOfAny(invalidCharacters) >= 0)
            {
                throw Refusal("the Windows directory uses an ambiguous name");
            }
        }

        return path;
    }

    private static ResolvedDirectory ResolveWindows(string directory)
    {
        const uint readAttributes = 0x80, shareAll = 7, openExisting = 3, backupSemantics = 0x02000000;
        using var handle = CreateFileW(@"\\?\" + directory, readAttributes, shareAll, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
            throw Refusal("an existing directory ancestor could not be resolved");

        // The volume GUID identifies the filesystem even when it has multiple DOS names.
        var identity = FinalWindowsPath(handle, volumeName: 1);
        if (!identity.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            throw Refusal("the Windows directory does not have a comparable volume identity");

        var path = WindowsLocalPath(FinalWindowsPath(handle, volumeName: 0));
        if (!Directory.Exists(path))
            throw Refusal("the resolved Windows path is not a directory");
        return new ResolvedDirectory(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(identity));
    }

    private static string FinalWindowsPath(SafeFileHandle handle, uint volumeName)
    {
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, volumeName);
        if (length == 0 || length >= buffer.Capacity)
            throw Refusal("the Windows directory final path could not be determined");
        return buffer.ToString(0, (int)length);
    }

    private static ResolvedDirectory ResolveLinux(string directory)
    {
        var pointer = RealPath(directory, IntPtr.Zero);
        if (pointer == IntPtr.Zero)
            throw Refusal("the directory final path could not be determined");
        try
        {
            var path = Marshal.PtrToStringUTF8(pointer)
                ?? throw Refusal("the directory final path could not be determined");
            return new ResolvedDirectory(path, path);
        }
        finally
        {
            Free(pointer);
        }
    }

    // Environment.SpecialFolder.UserProfile follows HOME on Linux. Protect the account's
    // own profile as well, even when this process was launched with HOME overridden.
    private static string? LinuxProfileHome()
    {
        const int bufferSize = 16384;
        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            if (GetPasswordEntry(GetEffectiveUserId(), out var entry, buffer, bufferSize, out var result) != 0)
                throw Refusal("the Linux user profile could not be determined");
            return result == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(entry.Home);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxPasswordEntry
    {
        public IntPtr Name;
        public IntPtr Password;
        public uint UserId;
        public uint GroupId;
        public IntPtr Gecos;
        public IntPtr Home;
        public IntPtr Shell;
    }

    private static InvalidOperationException Refusal(string reason) => new($"Unsafe test CODEX_HOME: {reason}.");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(
        string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("libc", EntryPoint = "realpath")]
    private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolved);

    [DllImport("libc", EntryPoint = "free")]
    private static extern void Free(IntPtr pointer);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "getpwuid_r")]
    private static extern int GetPasswordEntry(
        uint uid, out LinuxPasswordEntry entry, IntPtr buffer, nuint length, out IntPtr result);
}
