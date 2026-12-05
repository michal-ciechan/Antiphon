using System.Diagnostics;

namespace Antiphon.Checkpoints;

// Every SDK entry point in a clean row uses the same native host and explicit
// environment, including the graph evaluator and dotnet run --no-build.
internal sealed class CleanSdkEnvironment
{
    private readonly Dictionary<string, string> _environment = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _home;
    private readonly string _temp;
    private readonly string _nugetConfig;

    public CleanSdkEnvironment(string root, string output)
    {
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(directory => Path.IsPathFullyQualified(directory)).ToArray();
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var host = path.Select(directory => Path.Combine(directory, executable)).FirstOrDefault(File.Exists)
            ?? throw new IOException("could not find the .NET SDK host on PATH");
        Dotnet = CleanProjectPath.NativePath(host);
        Installation = Path.GetDirectoryName(Dotnet)!;
        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrWhiteSpace(packages))
            packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        if (!Path.IsPathFullyQualified(packages) || !Directory.Exists(packages))
            throw new IOException("clean SDK requires an existing absolute NuGet package cache");
        PackageRoot = Path.TrimEndingDirectorySeparator(CleanProjectPath.NativePath(packages));
        if (new CleanProjectPath(root).Contains(PackageRoot))
            throw new IOException("NuGet package cache must be outside the detached checkout");

        if (PackageRoot.IndexOfAny([';', ',', '%', '$', '"']) >= 0
            || output.IndexOfAny([';', ',', '%', '$', '"']) >= 0)
            throw new IOException("unsupported MSBuild characters in clean SDK paths");
        _home = Path.Combine(output, ".clean-sdk-home");
        _temp = Path.Combine(_home, "tmp");
        _nugetConfig = Path.Combine(_home, "NuGet.Config");
        _environment["PATH"] = string.Join(Path.PathSeparator, path);
        _environment["HOME"] = _home;
        _environment["USERPROFILE"] = _home;
        _environment["TEMP"] = _temp;
        _environment["TMP"] = _temp;
        _environment["TMPDIR"] = _temp;
        _environment["DOTNET_ROOT"] = Installation;
        _environment["DOTNET_CLI_HOME"] = _home;
        _environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        _environment["DOTNET_NOLOGO"] = "1";
        _environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        // The SDK's first run with a new DOTNET_CLI_HOME otherwise adds <home>\.dotnet\tools to the user's
        // persistent PATH (the Windows registry); DOTNET_SKIP_FIRST_TIME_EXPERIENCE no longer stops that. Every
        // clean row left one entry behind until cmd.exe's 8191-character PATH limit broke dotnet and npx.
        _environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        _environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        _environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true";
        _environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        // CLR diagnostic sockets and compiler servers cannot outlive the row in its owned output.
        _environment["DOTNET_EnableDiagnostics"] = "0";
        _environment["MSBUILDDISABLENODEREUSE"] = "1";
        _environment["MSBuildEnableWorkloadResolver"] = "false";
        _environment["NUGET_PACKAGES"] = PackageRoot;
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot)
            _environment["SystemRoot"] = systemRoot;
        if (OperatingSystem.IsWindows())
        {
            // NuGet resolves its per-user folders (NuGet\Migrations, plugin caches) from these.
            // Left unset, they resolve against the working directory: the detached checkout.
            _environment["LOCALAPPDATA"] = Path.Combine(_home, "AppData", "Local");
            _environment["APPDATA"] = Path.Combine(_home, "AppData", "Roaming");
            // NuGet's static configuration defaults combine the machine folders and throw when
            // they are unset. These name machine locations, not per-user state.
            foreach (var name in new[] { "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "ProgramData", "ALLUSERSPROFILE", "SystemDrive", "windir" })
                if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                    _environment[name] = value;
        }
    }

    public string Dotnet { get; }
    public string Installation { get; }
    public string PackageRoot { get; }

    public void Initialize()
    {
        Directory.CreateDirectory(_temp);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_environment["LOCALAPPDATA"]);
            Directory.CreateDirectory(_environment["APPDATA"]);
        }
        using var file = new FileStream(_nugetConfig, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write("<configuration><packageSources><clear /></packageSources><fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>"u8);
    }

    public void Apply(ProcessStartInfo start)
    {
        start.Environment.Clear();
        foreach (var (name, value) in _environment)
            start.Environment[name] = value;
    }

    public void AddProperties(List<string> properties)
    {
        properties.Add("--property:NuGetPackageRoot=" + PackageRoot + Path.DirectorySeparatorChar);
        properties.Add("--property:RestorePackagesPath=" + PackageRoot);
        properties.Add("--property:RestoreConfigFile=" + _nugetConfig);
        properties.Add("--property:DisableImplicitNuGetFallbackFolder=true");
        properties.Add("--property:NuGetAudit=false");
        properties.Add("--property:UseSharedCompilation=false");
        // The multi-build ledger guard has no work in a fresh detached checkout.
        properties.Add("--property:AntiphonCleanFileMaxBytes=0");
    }
}
