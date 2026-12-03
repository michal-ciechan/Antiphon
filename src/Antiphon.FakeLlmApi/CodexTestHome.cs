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
    bool IgnorePathCase = false,
    IReadOnlyList<string?>? XdgRoots = null);

internal static partial class CodexTestHome
{
    internal static readonly AsyncLocal<CodexTestHomeInputs?> RuntimeInputsOverride = new();

    private static CodexTestHomeInputs RuntimeInputs()
    {
        if (RuntimeInputsOverride.Value is { } inputs)
            return inputs;

        var temp = Path.GetTempPath();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        var home = Environment.GetEnvironmentVariable("HOME");
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (OperatingSystem.IsWindows())
        {
            var drive = Environment.GetEnvironmentVariable("HOMEDRIVE");
            var homePath = Environment.GetEnvironmentVariable("HOMEPATH");
            return new(temp, appData, profile, home, Environment.GetEnvironmentVariable("USERPROFILE"), codexHome,
                Environment.GetEnvironmentVariable("CODEX_HOME", EnvironmentVariableTarget.User),
                !string.IsNullOrEmpty(drive) && !string.IsNullOrEmpty(homePath) ? drive + homePath : null);
        }

        return new(temp, appData, profile, home, ParentCodexHome: codexHome, IgnorePathCase: OperatingSystem.IsMacOS(),
            XdgRoots:
            [
                Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
                Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
                Environment.GetEnvironmentVariable("XDG_STATE_HOME"),
                Environment.GetEnvironmentVariable("XDG_CACHE_HOME"),
            ]);
    }

    private static (string Fixture, string Home) ValidateDisposable(
        string? candidate, DirectoryInfo? fixtureRoot, CodexTestHomeInputs inputs)
    {
        var windows = OperatingSystem.IsWindows();
        var temp = ResolveDirectory(inputs.TempRoot, windows, requireExisting: true).Path;
        var fixture = fixtureRoot is null
            ? ResolveDirectory(Path.Combine(temp, $"antiphon-codex-stub-{Guid.NewGuid():N}"), windows)
            : ResolveDirectory(fixtureRoot.FullName, windows, requireExisting: true, rejectLeafAlias: true);
        if (!Below(fixture.Path, temp))
            throw Refusal("the disposable home must be below the fixture temp root");

        var home = ResolveDirectory(candidate ?? Path.Combine(fixture.Path, "home"), windows);

        if (!string.IsNullOrEmpty(inputs.LocalAppData))
            RejectProtected(Path.Combine(inputs.LocalAppData, "Antiphon", "codex-test-home"));
        RejectProtected(inputs.ParentCodexHome);
        RejectProtected(inputs.UserCodexHome);

        var profiles = new[] { inputs.ProfileHome, inputs.EnvironmentHome, inputs.EnvironmentUserProfile, inputs.EnvironmentDriveHome };
        if (profiles.All(string.IsNullOrEmpty))
            throw Refusal("the user profile could not be determined");
        foreach (var profile in profiles)
        {
            if (string.IsNullOrEmpty(profile))
                continue;

            if (SamePath(fixture.Path, ResolveDirectory(profile, windows).Path))
                throw Refusal("the fixture temp root is a protected directory");

            RejectProtected(Path.Combine(profile, ".codex"));
            if (!windows)
            {
                RejectProtected(Path.Combine(profile, ".config", "codex"));
                RejectProtected(Path.Combine(profile, ".local", "share", "codex"));
                RejectProtected(Path.Combine(profile, ".local", "state", "codex"));
                RejectProtected(Path.Combine(profile, ".cache", "codex"));
            }
        }

        foreach (var xdgRoot in inputs.XdgRoots ?? [])
        {
            if (!string.IsNullOrEmpty(xdgRoot) && Path.IsPathFullyQualified(xdgRoot))
                RejectProtected(Path.Combine(xdgRoot, "codex"));
        }

        if (!Below(home.Path, fixture.Path))
            throw Refusal("the disposable home must be below the fixture temp root");
        if (home.Exists)
            throw Refusal("the disposable home already exists");
        if (fixtureRoot is null && fixture.Exists)
            throw Refusal("the disposable fixture root already exists");
        if (fixtureRoot is not null)
            ResolveDirectory(Path.GetDirectoryName(home.Path)!, windows, requireExisting: true);

        return (fixture.Path, home.Path);

        bool AtOrBelow(string path, string root) => IsAtOrBelow(path, root, windows, inputs.IgnorePathCase);

        bool SamePath(string first, string second) => AtOrBelow(first, second) && AtOrBelow(second, first);

        bool Below(string path, string root) => AtOrBelow(path, root) && !AtOrBelow(root, path);

        void RejectProtected(string? protectedPath)
        {
            if (string.IsNullOrEmpty(protectedPath))
                return;

            var path = ResolveDirectory(protectedPath, windows).Path;
            if (AtOrBelow(home.Path, path) || AtOrBelow(path, home.Path)
                || AtOrBelow(fixture.Path, path) || AtOrBelow(path, fixture.Path))
            {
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

    private static (string Path, bool Exists) ResolveDirectory(
        string path, bool windows, bool requireExisting = false, bool rejectLeafAlias = false)
    {
        var links = 0;
        try
        {
            var result = Walk(path, rejectLeafAlias);
            if (requireExisting && !result.Exists)
                throw Refusal("an existing directory ancestor could not be resolved");
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw Refusal("a directory path could not be resolved");
        }

        // Walk from the root, including when a link target has links in its own ancestors.
        (string Path, bool Exists) Walk(string requested, bool rejectLeafLink)
        {
            if (windows)
                requested = WindowsLocalPath(requested);
            if (!Path.IsPathFullyQualified(requested))
                throw Refusal("a fully qualified directory path is required");
            // Collapsing '..' lexically before resolving a POSIX link can change its meaning.
            if (!windows && requested.Split('/').Contains(".."))
                throw Refusal("a directory path contains parent traversal");

            var full = Path.GetFullPath(requested);
            var current = Path.GetPathRoot(full)!;
            var components = full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            var exists = Directory.Exists(current);
            if (!exists)
                throw Refusal("an existing directory ancestor could not be resolved");

            for (var index = 0; index < components.Length; index++)
            {
                current = Path.Combine(current, components[index]);
                if (!exists)
                    continue;

                var directory = new DirectoryInfo(current);
                var attributes = GetAttributesIfPresent(current);
                if ((attributes is { } value && value.HasFlag(FileAttributes.ReparsePoint))
                    || (attributes is null && directory.LinkTarget is not null))
                {
                    if (rejectLeafLink && index == components.Length - 1)
                        throw Refusal("the fixture temp root must be owned directly");
                    if (++links > 40 || directory.ResolveLinkTarget(returnFinalTarget: true) is not { } target)
                        throw Refusal("an existing directory ancestor could not be resolved");
                    (current, exists) = Walk(target.FullName, rejectLeafLink: false);
                    if (!exists)
                        throw Refusal("an existing directory ancestor could not be resolved");
                }
                else if (attributes is null)
                {
                    exists = false;
                }
                else if (!attributes.Value.HasFlag(FileAttributes.Directory))
                {
                    throw Refusal("an existing directory ancestor could not be resolved");
                }
            }

            return (current, exists);
        }
    }

    private static FileAttributes? GetAttributesIfPresent(string path)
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

    private static InvalidOperationException Refusal(string reason) => new($"Unsafe test CODEX_HOME: {reason}.");
}
