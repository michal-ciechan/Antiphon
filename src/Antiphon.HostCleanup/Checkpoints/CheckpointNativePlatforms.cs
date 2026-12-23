namespace Antiphon.HostCleanup.Checkpoints;

/// <summary>
/// Chooses this process's <see cref="CheckpointNativePlatform"/> once. Which OS projects this build includes is the
/// MSBuild property AntiphonNativePlatforms (Directory.Build.props; env ANTIPHON_NATIVE_PLATFORMS): each included one
/// defines ANTIPHON_NATIVE_&lt;OS&gt;. An OS that is not included, or has no project, gets
/// <see cref="UnsupportedCheckpointNativePlatform"/>, which refuses every native operation (docs/native-platforms.md).
/// </summary>
public static class CheckpointNativePlatforms
{
    private static readonly Lazy<CheckpointNativePlatform> Selected = new(Create, LazyThreadSafetyMode.ExecutionAndPublication);

    public static CheckpointNativePlatform Current => Selected.Value;

    // The OS projects compiled into this build, lower case: what AntiphonNativePlatforms resolved to.
    public static IReadOnlyList<string> Included { get; } =
    [
#if ANTIPHON_NATIVE_WINDOWS
        "windows",
#endif
#if ANTIPHON_NATIVE_LINUX
        "linux",
#endif
#if ANTIPHON_NATIVE_MACOS
        "macos",
#endif
    ];

    private static CheckpointNativePlatform Create()
    {
#if ANTIPHON_NATIVE_WINDOWS
        if (OperatingSystem.IsWindows()) return new WindowsCheckpointNativePlatform(Diagnostics.WindowsFileUseHolder.Find);
#endif
#if ANTIPHON_NATIVE_LINUX
        if (OperatingSystem.IsLinux()) return new LinuxCheckpointNativePlatform();
#endif
#if ANTIPHON_NATIVE_MACOS
        if (OperatingSystem.IsMacOS()) return new MacOSCheckpointNativePlatform();
#endif
        return new UnsupportedCheckpointNativePlatform();
    }
}
