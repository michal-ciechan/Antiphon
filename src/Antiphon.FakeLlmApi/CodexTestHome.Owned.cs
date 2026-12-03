using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.FakeLlmApi;

internal static partial class CodexTestHome
{
    // The child needs a pathname. Until handoff, every write is relative to a held
    // directory and the canonical pathname is checked against that same directory.
    internal sealed class OwnedHome : IDisposable
    {
        private readonly string _name;
        private readonly SafeFileHandle _parent;
        private readonly SafeFileHandle _directory;
        private readonly Dictionary<string, SafeFileHandle> _seeds = new(StringComparer.Ordinal);
        private bool _disposed;

        private OwnedHome(string path, SafeFileHandle parent, SafeFileHandle directory)
        {
            Path = path;
            _name = System.IO.Path.GetFileName(path);
            _parent = parent;
            _directory = directory;
        }

        internal string Path { get; }

        internal static OwnedHome Create(string? candidate, DirectoryInfo? fixtureRoot,
            CodexTestHomeInputs? inputs, Action? beforeHomeCreate)
        {
            if (!OperatingSystem.IsWindows())
            {
                var platform = OperatingSystem.IsLinux() ? OSPlatform.Linux
                    : OperatingSystem.IsMacOS() ? OSPlatform.OSX : default;
                RequireSupportedPosixOwnedHome(platform, RuntimeInformation.OSArchitecture);
                RequireSupportedPosixOwnedHome(platform, RuntimeInformation.ProcessArchitecture);
            }

            inputs ??= RuntimeInputs();
            candidate ??= System.IO.Path.Combine(inputs.TempRoot, "antiphon-codex-stub-" + Guid.NewGuid().ToString("N"));
            var (home, parent) = ValidateDisposable(candidate, fixtureRoot, inputs);
            var anchor = OpenDirectory(parent.Path);
            try
            {
                if (!Matches(anchor, parent))
                    throw Refusal("the fixture directory changed before creation");

                beforeHomeCreate?.Invoke();
                RequireNamedDirectory(parent.Path, anchor);
                var directory = CreateDirectoryAt(anchor, System.IO.Path.GetFileName(home));
                var owned = new OwnedHome(home, anchor, directory);
                try
                {
                    if (!SameFilesystem(anchor, directory))
                        throw Refusal("the disposable home crosses a filesystem mount");

                    owned.RequireLaunchPath();
                    return owned;
                }
                catch
                {
                    owned.Dispose();
                    throw;
                }
            }
            catch
            {
                anchor.Dispose();
                throw;
            }
        }

        internal void RequireLaunchPath() => RequireNamedDirectory(Path, _directory);

        private static void RequireNamedDirectory(string path, SafeFileHandle expected)
        {
            using var named = OpenDirectory(path);
            if (!SameEntry(expected, named))
                throw Refusal("the disposable home or its parent changed");
        }

        internal void PreflightSeed(string name)
        {
            using var existing = OpenEntryAt(_directory, name, allowMissing: true);
            if (!existing.IsInvalid)
                throw new InvalidOperationException("A disposable CODEX_HOME seed destination already exists.");
        }

        internal void WriteSeed(string name, string contents, Action<string>? beforeSeedCreate)
        {
            beforeSeedCreate?.Invoke(System.IO.Path.Combine(Path, name));
            RequireLaunchPath();
            using var created = CreateSeedAt(_directory, name);
            var identity = OpenEntryAt(_directory, name);
            try
            {
                if (!SameEntry(created, identity))
                    throw Refusal("the disposable home seed changed during creation");
                _seeds.Add(name, identity);
            }
            catch
            {
                identity.Dispose();
                throw;
            }
            using var stream = new FileStream(created, FileAccess.Write);
            using var writer = new StreamWriter(stream);
            writer.Write(contents);
        }

        internal void RequireNamedSeeds()
        {
            foreach (var (name, expected) in _seeds)
            {
                using var named = OpenEntryAt(_directory, name);
                if (!SameEntry(expected, named))
                    throw Refusal("the disposable home seed changed before launch");
            }
        }

        public void Dispose() => Dispose(beforeDirectoryRemove: null);

        internal void Dispose(Action? beforeDirectoryRemove)
        {
            if (_disposed)
                return;
            _disposed = true;

            try
            {
                foreach (var (name, expected) in _seeds)
                    TryRemoveOwnedEntry(_directory, name, expected, directory: false);

                // Entries written by the CLI or another writer have no creation receipt here.
                // A nonempty home is retained without enumerating or traversing any of them.
                TryRemoveOwnedEntry(_parent, _name, _directory, directory: true, beforeDirectoryRemove);
            }
            finally
            {
                foreach (var seed in _seeds.Values)
                    seed.Dispose();
                _directory.Dispose();
                _parent.Dispose();
            }
        }

        private static SafeFileHandle OpenDirectory(string path)
            => OperatingSystem.IsWindows() ? OpenWindowsOwnedDirectory(path) : OpenPosixOwnedDirectory(path);

        private static bool Matches(SafeFileHandle handle, DirectoryAnchor expected)
            => OperatingSystem.IsWindows()
                ? WindowsIdentity(handle).Equals(expected.Windows)
                : PosixIdentity(handle) == expected.Posix;

        private static bool SameEntry(SafeFileHandle first, SafeFileHandle second)
            => OperatingSystem.IsWindows()
                ? WindowsIdentity(first).Equals(WindowsIdentity(second))
                : PosixIdentity(first) == PosixIdentity(second);

        private static bool SameFilesystem(SafeFileHandle first, SafeFileHandle second)
            => OperatingSystem.IsWindows()
                ? WindowsIdentity(first).Volume == WindowsIdentity(second).Volume
                : PosixIdentity(first).SameMount(PosixIdentity(second));

        private static SafeFileHandle CreateDirectoryAt(SafeFileHandle parent, string name)
            => OperatingSystem.IsWindows()
                ? OpenWindowsAt(parent, name, directory: true, create: true)
                : CreatePosixDirectoryAt(parent, name);

        private static SafeFileHandle CreateSeedAt(SafeFileHandle parent, string name)
            => OperatingSystem.IsWindows()
                ? OpenWindowsAt(parent, name, create: true)
                : CreatePosixSeedAt(parent, name);

        private static SafeFileHandle OpenEntryAt(SafeFileHandle parent, string name, bool allowMissing = false)
            => OperatingSystem.IsWindows()
                ? OpenWindowsAt(parent, name, allowMissing: allowMissing)
                : OpenPosixEntryAt(parent, name, allowMissing: allowMissing);

        private static void TryRemoveOwnedEntry(SafeFileHandle parent, string name, SafeFileHandle expected, bool directory,
            Action? beforeDirectoryRemove = null)
        {
            var windows = OperatingSystem.IsWindows();
            try
            {
                if (windows)
                {
                    beforeDirectoryRemove?.Invoke();
                    using var named = OpenWindowsAt(parent, name, directory: directory, delete: true);
                    if (SameEntry(expected, named))
                        TryDeleteWindowsHandle(named);
                }
                else if (TryRemovePosixEntry(parent, name, expected, directory, beforeDirectoryRemove))
                {
                    return;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                or EntryPointNotFoundException)
            {
                // Metadata unavailable, an unexpected entry, or a live child: retain the artifact.
            }

            if (!windows && directory)
                Console.Error.WriteLine("Retained disposable test CODEX_HOME after its directory could not be safely removed.");
        }
    }
}
