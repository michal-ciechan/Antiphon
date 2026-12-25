using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog.Events;
using Serilog.Parsing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Security;

/// <summary>GitHub #84: an unready key ring is reported once at startup, in plain words, instead of a stack trace per start.</summary>
[Category("Unit")]
public class DataProtectionKeyRingStatusTests
{
    [Test]
    public async Task An_unready_ring_records_why_and_the_notice_names_what_will_not_work()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-keyring-status-" + Guid.NewGuid().ToString("N"));
        var keyRingPath = Path.Combine(root, "keys");
        var contentRootPath = Path.Combine(root, "repository");
        try
        {
            Directory.CreateDirectory(contentRootPath);
            var settings = new DataProtectionSettings
            {
                KeyProtection = new DataProtectionKeyProtectionSettings
                {
                    Mode = DataProtectionKeyProtectionMode.X509Certificate,
                    CertificatePath = Path.Combine(root, "missing-certificate.pfx"),
                },
            };
            var platform = OperatingSystem.IsWindows() ? AgentTuiPlatform.Windows : OperatingSystem.IsLinux() ? AgentTuiPlatform.Linux : AgentTuiPlatform.MacOS;
            var services = new ServiceCollection();
            DataProtectionKeyRingSetup.Configure(services, settings, platform, keyRingPath, contentRootPath).ShouldBeFalse();
            using var provider = services.BuildServiceProvider();

            var status = provider.GetRequiredService<DataProtectionKeyRingStatus>();
            status.Ready.ShouldBeFalse();
            status.KeyRingPath.ShouldBe(keyRingPath);
            status.Reason.ShouldBe("no key protection at rest is available (DataProtection:KeyProtection:Mode X509Certificate)");

            var signedIn = new ReviewSettings();
            signedIn.Auth.Mode = ReviewAuthModes.GitHub;
            var logger = new CapturingLogger();
            await new DataProtectionKeyRingStartupNotice(status, Options.Create(signedIn), logger).StartAsync(CancellationToken.None);
            var (level, message) = logger.Entries.ShouldHaveSingleItem();
            level.ShouldBe(LogLevel.Error, "sign-in on the server's own ring cannot issue cookies");
            message.ShouldContain("Stored API keys and agent TUI managed secrets cannot be saved or read");
            message.ShouldContain("set Review:Auth:KeyRingPath");

            signedIn.Auth.KeyRingPath = Path.Combine(root, "signin");
            logger.Entries.Clear();
            await new DataProtectionKeyRingStartupNotice(status, Options.Create(signedIn), logger).StartAsync(CancellationToken.None);
            logger.Entries.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Warning);

            logger.Entries.Clear();
            await new DataProtectionKeyRingStartupNotice(status with { Ready = true, Reason = null }, Options.Create(new ReviewSettings()), logger)
                .StartAsync(CancellationToken.None);
            logger.Entries.ShouldBeEmpty("a ready ring says nothing");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void Only_the_data_protection_preload_event_is_recognised()
    {
        static LogEvent Event(string source, int id) => new(DateTimeOffset.UtcNow, LogEventLevel.Information, null,
            new MessageTemplateParser().Parse("Key ring failed to load during application startup."),
            [
                new LogEventProperty("SourceContext", new ScalarValue(source)),
                new LogEventProperty("EventId", new StructureValue([new LogEventProperty("Id", new ScalarValue(id))])),
            ]);

        DataProtectionKeyRingStatus.IsPreloadFailure(Event("Microsoft.AspNetCore.DataProtection.KeyManagement.KeyRingProvider", 66)).ShouldBeTrue();
        DataProtectionKeyRingStatus.IsPreloadFailure(Event("Microsoft.AspNetCore.DataProtection.KeyManagement.KeyRingProvider", 65)).ShouldBeFalse();
        DataProtectionKeyRingStatus.IsPreloadFailure(Event("Antiphon.Server.Something", 66)).ShouldBeFalse();
    }

    [Test]
    public void Configure_registers_the_notice_as_a_hosted_service()
    {
        var root = NewRoot();
        try
        {
            var services = Services();
            DataProtectionKeyRingSetup.Configure(services, MissingCertificate(root), Platform(), Path.Combine(root, "keys"),
                Repository(root)).ShouldBeFalse();
            using var provider = services.BuildServiceProvider();

            provider.GetServices<IHostedService>().OfType<DataProtectionKeyRingStartupNotice>().ShouldHaveSingleItem(
                "without the registration the unready ring is never reported");
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Test]
    public async Task A_ready_ring_from_the_real_Configure_logs_nothing()
    {
        var root = NewRoot();
        try
        {
            var certificatePath = Path.Combine(root, "key-protection.pfx");
            WriteTestCertificate(certificatePath);
            var settings = new DataProtectionSettings
            {
                KeyProtection = new DataProtectionKeyProtectionSettings
                {
                    Mode = DataProtectionKeyProtectionMode.X509Certificate,
                    CertificatePath = certificatePath,
                },
            };
            var services = Services();
            var logger = new CapturingLogger();
            services.AddSingleton<ILogger<DataProtectionKeyRingStartupNotice>>(logger);
            DataProtectionKeyRingSetup.Configure(services, settings, Platform(), Path.Combine(root, "keys"), Repository(root))
                .ShouldBeTrue();
            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<DataProtectionKeyRingStatus>().Ready.ShouldBeTrue();

            await provider.GetServices<IHostedService>().OfType<DataProtectionKeyRingStartupNotice>().ShouldHaveSingleItem()
                .StartAsync(CancellationToken.None);

            logger.Entries.ShouldBeEmpty("a ready ring says nothing");
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Test]
    public async Task The_server_log_filter_drops_the_preload_failure_only_while_the_ring_is_unready()
    {
        var preload = PreloadEvent(DataProtectionKeyRingStatus.KeyRingFailedToLoadOnStartupEventId);
        var unready = new DataProtectionKeyRingStatus(false, "/keys", "not ready");

        DataProtectionKeyRingStatus.PreloadFailureExclusion(unready)(preload).ShouldBeTrue("an unready ring drops event 66");
        DataProtectionKeyRingStatus.PreloadFailureExclusion(unready)(PreloadEvent(65)).ShouldBeFalse("only event 66");
        DataProtectionKeyRingStatus.PreloadFailureExclusion(unready with { Ready = true, Reason = null })(preload)
            .ShouldBeFalse("a ready ring keeps event 66: it is then a real failure");
        DataProtectionKeyRingStatus.PreloadFailureExclusion(null)(preload).ShouldBeFalse("no status, no filtering");

        var program = await File.ReadAllTextAsync(Path.Combine(DockerStackDocuments.RepoRoot, "server", "Program.cs"));
        program.ShouldContain(".Filter.ByExcluding(DataProtectionKeyRingStatus.PreloadFailureExclusion(services.GetService<DataProtectionKeyRingStatus>()))",
            customMessage: "the server's Serilog pipeline installs the exclusion with the registered status");
    }

    [Test]
    public async Task A_deprecated_key_in_use_is_warned_once_naming_the_old_and_the_new_key()
    {
        var status = new DataProtectionKeyRingStatus(true, "/keys", null)
        {
            DeprecatedKeysUsed = [new DataProtectionKeyAlias("AgentTui:KeyRingPath", "DataProtection:KeyRingPath")],
        };
        var logger = new CapturingLogger();

        await new DataProtectionKeyRingStartupNotice(status, Options.Create(new ReviewSettings()), logger)
            .StartAsync(CancellationToken.None);

        var (level, message) = logger.Entries.ShouldHaveSingleItem("a ready ring logs only the deprecation");
        level.ShouldBe(LogLevel.Warning);
        message.ShouldContain("AgentTui:KeyRingPath");
        message.ShouldContain("DataProtection:KeyRingPath");
        message.ShouldContain("DataProtection__KeyRingPath");
    }

    [Test]
    public void Conflicting_old_and_new_keys_refuse_the_ring_without_touching_any_folder()
    {
        var root = NewRoot();
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DataProtection:KeyRingPath"] = Path.Combine(root, "new-keys"),
                    ["AgentTui:KeyRingPath"] = Path.Combine(root, "old-keys"),
                })
                .Build();
            var resolution = DataProtectionSettingsBinder.Resolve(configuration);
            var services = Services();

            DataProtectionKeyRingSetup.Configure(
                services, resolution, Platform(), resolution.Settings.KeyRingPath, Repository(root)).ShouldBeFalse();
            using var provider = services.BuildServiceProvider();

            var status = provider.GetRequiredService<DataProtectionKeyRingStatus>();
            status.Ready.ShouldBeFalse();
            status.KeyRingPath.ShouldBeNull("neither folder is used while the configuration is ambiguous");
            status.Reason.ShouldNotBeNull();
            status.Reason.ShouldContain("DataProtection:KeyRingPath");
            status.Reason.ShouldContain("AgentTui:KeyRingPath");
            provider.GetRequiredService<DataProtectionKeyRingReadiness>().IsReady.ShouldBeFalse();
            Directory.Exists(Path.Combine(root, "new-keys")).ShouldBeFalse();
            Directory.Exists(Path.Combine(root, "old-keys")).ShouldBeFalse();
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Test]
    public void The_application_name_is_still_the_one_every_stored_secret_was_protected_under()
    {
        // Renaming it would make every stored API key and agent TUI profile secret unreadable.
        DataProtectionKeyRingSetup.ApplicationName.ShouldBe("Antiphon.AgentTui");
    }

    private static LogEvent PreloadEvent(int id) => new(DateTimeOffset.UtcNow, LogEventLevel.Information, null,
        new MessageTemplateParser().Parse("Key ring failed to load during application startup."),
        [
            new LogEventProperty("SourceContext", new ScalarValue("Microsoft.AspNetCore.DataProtection.KeyManagement.KeyRingProvider")),
            new LogEventProperty("EventId", new StructureValue([new LogEventProperty("Id", new ScalarValue(id))])),
        ]);

    private static ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<ReviewSettings>();
        return services;
    }

    private static DataProtectionSettings MissingCertificate(string root) => new()
    {
        KeyProtection = new DataProtectionKeyProtectionSettings
        {
            Mode = DataProtectionKeyProtectionMode.X509Certificate,
            CertificatePath = Path.Combine(root, "missing-certificate.pfx"),
        },
    };

    private static AgentTuiPlatform Platform() =>
        OperatingSystem.IsWindows() ? AgentTuiPlatform.Windows : OperatingSystem.IsLinux() ? AgentTuiPlatform.Linux : AgentTuiPlatform.MacOS;

    private static string NewRoot() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "antiphon-keyring-status-" + Guid.NewGuid().ToString("N"))).FullName;

    private static string Repository(string root) => Directory.CreateDirectory(Path.Combine(root, "repository")).FullName;

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private static void WriteTestCertificate(string path)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Antiphon Key Ring Status Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx));
    }

    private sealed class CapturingLogger : ILogger<DataProtectionKeyRingStartupNotice>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
