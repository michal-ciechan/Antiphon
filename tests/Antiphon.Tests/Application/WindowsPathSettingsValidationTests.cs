using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class WindowsPathSettingsValidationTests
{
    private const string GitPathKey = "Git:WorktreeBasePath";
    private const string FallbackPath = "/tmp/antiphon-worktrees";
    private const string CheckDirectoryKey = "Delegation:CheckInterpreterWorkingDirectory";
    private const string DiagnoseDirectoryKey = "Delegation:DiagnoseWorkingDirectory";
    private const string CensusLogPathKey = "ZombieCensus:SessionLogPath";

    [Test]
    public void Rejects_explicit_windows_git_forward_slashes()
    {
        foreach (var path in new[] { "C:/worktrees", @"C:\Antiphon/worktrees", FallbackPath })
        {
            using var provider = BindGitPath(path, isWindows: true);

            var error = Should.Throw<OptionsValidationException>(() => _ = ReadGitSettings(provider));

            error.Failures.ShouldBe(["Git:WorktreeBasePath must use backslashes on Windows."]);
        }
    }

    [Test]
    public void Accepts_windows_git_backslashes()
    {
        const string path = @"C:\Antiphon\worktrees";
        using var provider = BindGitPath(path, isWindows: true);

        ReadGitSettings(provider).WorktreeBasePath.ShouldBe(path);
    }

    [Test]
    public void Accepts_linux_git_path()
    {
        const string path = "/work/worktrees";
        using var provider = BindGitPath(path, isWindows: false);

        ReadGitSettings(provider).WorktreeBasePath.ShouldBe(path);
    }

    [Test]
    public void Preserves_absent_git_fallback()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        configuration.GetSection(GitPathKey).Exists().ShouldBeFalse();

        foreach (var isWindows in new[] { true, false })
        {
            using var provider = BindGitSettings(configuration, isWindows);
            using var blankProvider = BindGitPath("", isWindows);

            ReadGitSettings(provider).WorktreeBasePath.ShouldBe(FallbackPath);
            ReadGitSettings(blankProvider).WorktreeBasePath.ShouldBe("");
        }
    }

    [Test]
    public void Preserves_git_numeric_validation()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Git:WorktreeBaseInspectionTimeoutSeconds"] = "0",
            ["Git:IndexLockStaleAfterSeconds"] = "29",
        }).Build();
        using var provider = BindGitSettings(configuration, isWindows: true);

        var error = Should.Throw<OptionsValidationException>(() => _ = ReadGitSettings(provider));

        error.Failures.ShouldBe([
            "Git inspection limits must be positive; inventory rows must be at least the candidate limit.",
            "Git:IndexLockStaleAfterSeconds must be at least 30.",
        ], ignoreOrder: true);
    }

    [Test]
    public void Rejects_windows_specialist_forward_slashes()
    {
        foreach (var key in new[] { CheckDirectoryKey, DiagnoseDirectoryKey })
        {
            foreach (var path in new[] { "C:/logs/specialist", @"C:\logs/specialist" })
            {
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [key] = path,
                }).Build();
                configuration[key].ShouldBe(path);
                using var provider = BindDelegationSettings(configuration, isWindows: true);

                var error = Should.Throw<OptionsValidationException>(() => _ = ReadDelegationSettings(provider));

                error.Failures.ShouldBe([key + " must use backslashes on Windows."]);
            }
        }
    }

    [Test]
    public void Accepts_windows_specialist_backslashes() =>
        AssertSpecialistPaths(@"C:\logs\check-interpreter", @"C:\logs\diagnose", isWindows: true);

    [Test]
    public void Accepts_linux_specialist_paths() =>
        AssertSpecialistPaths("/work/specialists/check-interpreter", "/work/specialists/diagnose", isWindows: false);

    [Test]
    public void Rejects_windows_census_forward_slashes()
    {
        foreach (var enabled in new[] { true, false })
        {
            using var provider = BindCensusPath("C:/logs/session-runner", isWindows: true, enabled: enabled);

            var error = Should.Throw<OptionsValidationException>(() => _ = ReadCensusSettings(provider));

            error.Failures.ShouldBe(["ZombieCensus:SessionLogPath must use backslashes on Windows."]);
        }
    }

    [Test]
    public void Accepts_windows_census_backslashes()
    {
        const string path = @"C:\logs\antiphon\session-runner";
        using var provider = BindCensusPath(path, isWindows: true, enabled: true);

        ReadCensusSettings(provider).SessionLogPath.ShouldBe(path);
    }

    [Test]
    public void Accepts_linux_census_path_when_disabled()
    {
        const string path = "/runner-state/session-runner";
        using var provider = BindCensusPath(path, isWindows: false, enabled: false);

        var settings = ReadCensusSettings(provider);
        settings.Enabled.ShouldBeFalse();
        settings.SessionLogPath.ShouldBe(path);
    }

    [Test]
    public void Preserves_optional_specialist_directories()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        configuration.GetSection(CheckDirectoryKey).Exists().ShouldBeFalse();
        configuration.GetSection(DiagnoseDirectoryKey).Exists().ShouldBeFalse();
        using var provider = BindDelegationSettings(configuration, isWindows: true);

        var settings = ReadDelegationSettings(provider);
        settings.CheckInterpreterWorkingDirectory.ShouldBeNull();
        settings.DiagnoseWorkingDirectory.ShouldBeNull();

        AssertSpecialistPaths("", "", isWindows: true);
    }

    [Test]
    public void Preserves_census_linux_omission_and_blank_failure()
    {
        using var linux = BindCensusPath("/runner-state/session-runner", isWindows: false, enabled: true);
        using var blank = BindCensusPath("", isWindows: true, enabled: false);

        var linuxError = Should.Throw<OptionsValidationException>(() => _ = ReadCensusSettings(linux));
        linuxError.Failures.ShouldBe([
            "Zombie census is a supported omission off Windows. Set ZombieCensus:Enabled to false.",
        ]);
        var blankError = Should.Throw<OptionsValidationException>(() => _ = ReadCensusSettings(blank));
        blankError.Failures.ShouldBe(["ZombieCensus:SessionLogPath must not be empty."]);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ZombieCensus:TimeZoneId"] = "UTC",
        }).Build();
        configuration.GetSection(CensusLogPathKey).Exists().ShouldBeFalse();
        using var absent = BindCensusSettings(configuration, isWindows: true);

        ReadCensusSettings(absent).SessionLogPath.ShouldBe(@"C:\logs\antiphon\session-runner");
    }

    private static ServiceProvider BindGitPath(string path, bool isWindows)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [GitPathKey] = path,
        }).Build();
        configuration[GitPathKey].ShouldBe(path);
        return BindGitSettings(configuration, isWindows);
    }

    private static ServiceProvider BindGitSettings(IConfiguration configuration, bool isWindows) =>
        new ServiceCollection().AddGitSettings(configuration, isWindows).BuildServiceProvider();

    private static GitSettings ReadGitSettings(ServiceProvider provider) =>
        provider.GetRequiredService<IOptions<GitSettings>>().Value;

    private static void AssertSpecialistPaths(string checkPath, string diagnosePath, bool isWindows)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [CheckDirectoryKey] = checkPath,
            [DiagnoseDirectoryKey] = diagnosePath,
        }).Build();
        configuration[CheckDirectoryKey].ShouldBe(checkPath);
        configuration[DiagnoseDirectoryKey].ShouldBe(diagnosePath);
        using var provider = BindDelegationSettings(configuration, isWindows);

        var settings = ReadDelegationSettings(provider);
        settings.CheckInterpreterWorkingDirectory.ShouldBe(checkPath);
        settings.DiagnoseWorkingDirectory.ShouldBe(diagnosePath);
    }

    private static ServiceProvider BindDelegationSettings(IConfiguration configuration, bool isWindows) =>
        new ServiceCollection().AddDelegationSettings(configuration, isWindows).BuildServiceProvider();

    private static DelegationSettings ReadDelegationSettings(ServiceProvider provider) =>
        provider.GetRequiredService<IOptions<DelegationSettings>>().Value;

    private static ServiceProvider BindCensusPath(string path, bool isWindows, bool enabled)
    {
        var enabledValue = enabled ? "true" : "false";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [CensusLogPathKey] = path,
            ["ZombieCensus:Enabled"] = enabledValue,
            ["ZombieCensus:TimeZoneId"] = "UTC",
        }).Build();
        configuration[CensusLogPathKey].ShouldBe(path);
        configuration["ZombieCensus:Enabled"].ShouldBe(enabledValue);
        return BindCensusSettings(configuration, isWindows);
    }

    private static ServiceProvider BindCensusSettings(IConfiguration configuration, bool isWindows) =>
        new ServiceCollection().AddZombieCensusSettings(configuration, isWindows).BuildServiceProvider();

    private static ZombieCensusSettings ReadCensusSettings(ServiceProvider provider) =>
        provider.GetRequiredService<IOptions<ZombieCensusSettings>>().Value;
}
