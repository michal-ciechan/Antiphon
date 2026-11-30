using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace Antiphon.Checkpoints;

internal sealed class CleanProjectPath(string root)
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    private readonly string _nativeRoot = Path.TrimEndingDirectorySeparator(NativePath(root));

    public bool Contains(string path) => Contains(_root, Separators(path));

    public string Resolve(string path)
    {
        var raw = Walk(path);
        if (Attributes(raw) is not null)
            RequireInside(_nativeRoot, NativePath(raw), path);

        // MSBuild also canonicalizes import names before opening them. Inspect that
        // spelling as well, after checking the original traversal.
        var normalized = Path.GetFullPath(path);
        if (!string.Equals(normalized, path, Comparison))
        {
            var actual = Walk(normalized);
            if (Attributes(actual) is not null)
                RequireInside(_nativeRoot, NativePath(actual), path);
            return actual;
        }
        return raw;
    }

    private string Walk(string path)
    {
        // Windows opens '/' as a separator, and output layouts are spelled with it.
        path = Separators(path);
        var pending = new Stack<string>();
        AddComponents(RequireInside(_root, path, path));
        var current = _root;
        var links = 0;
        while (pending.TryPop(out var component))
        {
            if (component == ".") continue;
            if (component == "..")
            {
                var parent = Path.GetDirectoryName(current) ?? current;
                RequireInside(_root, parent, path);
                current = parent;
                continue;
            }

            var next = Path.Combine(current, component);
            if (Attributes(next) is not { } attributes || (attributes & FileAttributes.ReparsePoint) == 0)
            {
                current = next;
                continue;
            }

            if (++links > 40)
                throw new IOException("project link depth exceeded: " + path);
            var entry = (attributes & FileAttributes.Directory) != 0 ? (FileSystemInfo)new DirectoryInfo(next) : new FileInfo(next);
            var target = entry.LinkTarget ?? throw new IOException("unresolvable project path: " + next);
            if (OperatingSystem.IsWindows()) target = StripWindowsPrefix(target).Replace('/', '\\');
            if (Path.IsPathRooted(target))
            {
                AddComponents(RequireInside(_root, target, path));
                current = _root;
            }
            else
                AddComponents(target);
        }
        return current;

        void AddComponents(string relative)
        {
            var components = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            for (var index = components.Length - 1; index >= 0; index--)
                pending.Push(components[index]);
        }
    }

    private static string Separators(string path) =>
        OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;

    private static string RequireInside(string root, string path, string original)
    {
        if (!Contains(root, path))
            throw new OutsideCleanProject(original + " -> " + path);
        return path.Length == root.Length ? "" : path[(root.Length + 1)..];
    }

    private static bool Contains(string root, string path) =>
        string.Equals(root, path, Comparison) || path.StartsWith(root + Path.DirectorySeparatorChar, Comparison);

    internal static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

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

internal sealed class OutsideCleanProject(string path) : IOException(path);
