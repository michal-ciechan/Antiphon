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

    private static ServiceProvider BindDelegationSettings(IConfiguration configuration, bool isWindows) =>
        new ServiceCollection().AddDelegationSettings(configuration, isWindows).BuildServiceProvider();

    private static DelegationSettings ReadDelegationSettings(ServiceProvider provider) =>
        provider.GetRequiredService<IOptions<DelegationSettings>>().Value;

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
}
