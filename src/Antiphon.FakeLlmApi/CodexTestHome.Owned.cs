namespace Antiphon.FakeLlmApi;

internal static partial class CodexTestHome
{
    internal sealed class OwnedHome(string path) : IDisposable
    {
        private int _disposed;

        internal string Path { get; } = path;

        internal static OwnedHome Create(string? candidate, DirectoryInfo? fixtureRoot, CodexTestHomeInputs? inputs)
        {
            var (fixture, home) = ValidateDisposable(candidate, fixtureRoot, inputs ?? RuntimeInputs());
            if (fixtureRoot is null)
                CreateFreshDirectory(fixture);

            CreateFreshDirectory(home);
            return new OwnedHome(home);
        }

        private static void CreateFreshDirectory(string path)
        {
            RequireCanonicalDirectory(System.IO.Path.GetDirectoryName(path)!);
            RequireMissing(path);
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(path);
            else
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        internal void RequireLaunchPath() => RequireCanonicalDirectory(Path);

        private static void RequireCanonicalDirectory(string path)
        {
            var windows = OperatingSystem.IsWindows();
            var resolved = ResolveDirectory(path, windows, requireExisting: true, rejectLeafAlias: true).Path;
            if (!string.Equals(resolved, path, windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw Refusal("the disposable home or its parent changed");
        }

        private static void RequireMissing(string path)
        {
            if (GetAttributesIfPresent(path) is not null || new FileInfo(path).LinkTarget is not null)
                throw Refusal("the disposable home or a seed destination already exists");
        }

        internal void PreflightSeed(string name) => RequireMissing(System.IO.Path.Combine(Path, name));

        internal void WriteSeed(string name, string contents, Action<string>? beforeSeedCreate)
        {
            var destination = System.IO.Path.Combine(Path, name);
            beforeSeedCreate?.Invoke(destination);
            RequireLaunchPath();
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var stream = new FileStream(destination, options);
            using var writer = new StreamWriter(stream);
            writer.Write(contents);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Console.Error.WriteLine($"Retained disposable test CODEX_HOME: {Path}");
        }
    }
}
