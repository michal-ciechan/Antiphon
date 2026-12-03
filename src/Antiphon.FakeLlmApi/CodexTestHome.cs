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

internal static partial class CodexTestHome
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

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return new CodexTestHomeInputs(
                Path.GetTempPath(),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
                PosixProfileHome(),
                Environment.GetEnvironmentVariable("HOME"),
                ParentCodexHome: Environment.GetEnvironmentVariable("CODEX_HOME"),
                IgnorePathCase: OperatingSystem.IsMacOS());
        }

        throw Refusal("directory identity is unavailable on this platform");
    }

    private static (string Home, DirectoryAnchor Parent) ValidateDisposable(
        string candidate, DirectoryInfo? fixtureRoot, CodexTestHomeInputs inputs)
    {
        var windows = OperatingSystem.IsWindows();
        var temp = ResolveDirectory(inputs.TempRoot, windows, requireExisting: true);
        var fixture = fixtureRoot is null
            ? temp
            : ResolveDirectory(fixtureRoot.FullName, windows, requireExisting: true, rejectLeafAlias: true);
        var home = ResolveDirectory(candidate, windows);
        if ((fixtureRoot is not null && !IsStrictlyBelow(fixture.Identity, temp.Identity))
            || !IsStrictlyBelow(home.Identity, fixture.Identity))
        {
            throw Refusal("the disposable home must be below the fixture temp root");
        }

        if (!windows && (!temp.FileIdentity.SameMount(fixture.FileIdentity)
                        || !fixture.FileIdentity.SameMount(home.FileIdentity)))
        {
            throw Refusal("the disposable home crosses a filesystem mount");
        }

        string? homeMountPath = null;
        var headed = Path.Combine(inputs.LocalAppData, "Antiphon", "codex-test-home");
        RejectProtected(headed);
        RejectProtected(inputs.ParentCodexHome);
        RejectProtected(inputs.UserCodexHome);

        var profiles = new[] { inputs.ProfileHome, inputs.EnvironmentHome, inputs.EnvironmentUserProfile, inputs.EnvironmentDriveHome };
        if (profiles.All(string.IsNullOrEmpty))
            throw Refusal("the user profile could not be determined");
        foreach (var profile in profiles)
        {
            if (string.IsNullOrEmpty(profile))
                continue;

            RejectProtected(Path.Combine(profile, ".codex"));
            if (fixtureRoot is not null)
            {
                var resolvedProfile = ResolveDirectory(profile, windows);
                if (SamePath(fixture.Identity, resolvedProfile.Identity)
                    || (resolvedProfile.ExistingPath == resolvedProfile.Path
                        && (windows ? fixture.WindowsIdentity.Equals(resolvedProfile.WindowsIdentity)
                            : fixture.FileIdentity.Device == resolvedProfile.FileIdentity.Device
                                && fixture.FileIdentity.Inode == resolvedProfile.FileIdentity.Inode)))
                {
                    throw Refusal("the fixture temp root is a protected directory");
                }
            }
        }

        if (home.ExistingPath == home.Path)
            throw Refusal("the disposable home already exists");
        if (Path.GetDirectoryName(home.Path) is not { } parent || !SamePath(parent, home.ExistingPath))
            throw Refusal("the disposable home requires an existing parent directory");

        // A single missing leaf means ResolveDirectory got these identities from its parent.
        return (home.Path, new DirectoryAnchor(home.ExistingPath, home.FileIdentity, home.WindowsIdentity));

        bool SamePath(string first, string second)
            => IsAtOrBelow(first, second, windows, inputs.IgnorePathCase)
                && IsAtOrBelow(second, first, windows, inputs.IgnorePathCase);

        bool IsStrictlyBelow(string path, string boundary)
            => IsAtOrBelow(path, boundary, windows) && !IsAtOrBelow(boundary, path, windows);

        bool Overlap(string first, string second)
            => IsAtOrBelow(first, second, windows, inputs.IgnorePathCase)
                || IsAtOrBelow(second, first, windows, inputs.IgnorePathCase);

        void RejectProtected(string? protectedPath)
        {
            if (string.IsNullOrEmpty(protectedPath))
                return;

            var protectedHome = ResolveDirectory(protectedPath, windows);
            var protectedFixture = fixtureRoot is not null
                && (IsAtOrBelow(fixture.Identity, protectedHome.Identity, windows, inputs.IgnorePathCase)
                    || (protectedHome.Path == protectedHome.ExistingPath && Overlap(fixture.Identity, protectedHome.Identity)));
            if (Overlap(home.Identity, protectedHome.Identity) || protectedFixture)
                throw Refusal("the disposable home resolves to a protected directory");

            if (windows || home.FileIdentity.Device != protectedHome.FileIdentity.Device)
                return;

            if (home.FileIdentity.Inode == protectedHome.FileIdentity.Inode
                && (home.ExistingPath == home.Path || protectedHome.ExistingPath == protectedHome.Path))
            {
                throw Refusal("the disposable home resolves to a protected directory");
            }

            // A bind mount can expose a descendant using a path with neither protected prefix.
            if (home.FileIdentity.Mount != protectedHome.FileIdentity.Mount)
            {
                homeMountPath ??= LinuxPathOnFilesystem(home);
                if (Overlap(homeMountPath, LinuxPathOnFilesystem(protectedHome)))
                    throw Refusal("the disposable home resolves to a protected directory");
            }
        }
    }

    internal static bool IsAtOrBelow(string path, string root, bool windows, bool ignoreCase = false)
    {
        var separator = windows ? '\\' : '/';
        var comparison = windows || ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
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

    private readonly record struct DirectoryAnchor(string Path, PosixFileIdentity Posix, WindowsFileIdentity Windows);

    private readonly record struct ResolvedDirectory(
        string Path, string Identity, string ExistingPath, PosixFileIdentity FileIdentity = default,
        WindowsFileIdentity WindowsIdentity = default);

    private static ResolvedDirectory ResolveDirectory(
        string path, bool windows, bool requireExisting = false, bool rejectLeafAlias = false)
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
            var attributes = GetAttributesIfPresent(ancestor);
            while (attributes is null)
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
                attributes = GetAttributesIfPresent(ancestor);
            }

            if (rejectLeafAlias && (attributes.Value & FileAttributes.ReparsePoint) != 0)
                throw Refusal("the fixture temp root must be owned directly");

            if (!Directory.Exists(ancestor))
                throw Refusal("an existing directory ancestor could not be resolved");

            var resolved = windows ? ResolveWindows(ancestor) : ResolvePosix(ancestor);
            foreach (var component in suffix)
            {
                resolved = resolved with
                {
                    Path = Path.Combine(resolved.Path, component),
                    Identity = Path.Combine(resolved.Identity, component),
                };
            }

            return resolved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or EntryPointNotFoundException or DllNotFoundException)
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
        path = Path.TrimEndingDirectorySeparator(path);
        return new ResolvedDirectory(path, Path.TrimEndingDirectorySeparator(identity), path, WindowsIdentity: WindowsIdentity(handle));
    }

    internal static bool IsSingleLinkWindowsFile(string path)
    {
        const uint readAttributes = 0x80, shareAll = 7, openExisting = 3, openReparsePoint = 0x00200000;
        const int fileStandardInfo = 1;
        using var handle = CreateFileW(path, readAttributes, shareAll, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        return !handle.IsInvalid
            && GetFileInformationByHandleEx(handle, fileStandardInfo, out var info, 24)
            && info.NumberOfLinks == 1;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct WindowsFileStandardInfo
    {
        [FieldOffset(16)] public uint NumberOfLinks;
    }

    private static string FinalWindowsPath(SafeFileHandle handle, uint volumeName)
    {
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, volumeName);
        if (length == 0 || length >= buffer.Capacity)
            throw Refusal("the Windows directory final path could not be determined");
        return buffer.ToString(0, (int)length);
    }

    private static InvalidOperationException Refusal(string reason) => new($"Unsafe test CODEX_HOME: {reason}.");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(
        string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle handle, int informationClass, out WindowsFileStandardInfo info, uint length);
}
