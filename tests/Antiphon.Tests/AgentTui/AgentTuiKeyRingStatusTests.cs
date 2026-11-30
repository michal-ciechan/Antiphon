using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.Tui;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog.Events;
using Serilog.Parsing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.AgentTui;

/// <summary>GitHub #84: an unready key ring is reported once at startup, in plain words, instead of a stack trace per start.</summary>
[Category("Unit")]
public class AgentTuiKeyRingStatusTests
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
            var settings = new AgentTuiSettings
            {
                KeyProtection = new AgentTuiKeyProtectionSettings
                {
                    Mode = AgentTuiKeyProtectionMode.X509Certificate,
                    CertificatePath = Path.Combine(root, "missing-certificate.pfx"),
                },
            };
            var platform = OperatingSystem.IsWindows() ? AgentTuiPlatform.Windows : OperatingSystem.IsLinux() ? AgentTuiPlatform.Linux : AgentTuiPlatform.MacOS;
            var services = new ServiceCollection();
            AgentTuiDataProtectionSetup.Configure(services, settings, platform, keyRingPath, contentRootPath).ShouldBeFalse();
            using var provider = services.BuildServiceProvider();

            var status = provider.GetRequiredService<AgentTuiKeyRingStatus>();
            status.Ready.ShouldBeFalse();
            status.KeyRingPath.ShouldBe(keyRingPath);
            status.Reason.ShouldBe("no key protection at rest is available (AgentTui:KeyProtection:Mode X509Certificate)");

            var signedIn = new ReviewSettings();
            signedIn.Auth.Mode = ReviewAuthModes.GitHub;
            var logger = new CapturingLogger();
            await new AgentTuiKeyRingStartupNotice(status, Options.Create(signedIn), logger).StartAsync(CancellationToken.None);
            var (level, message) = logger.Entries.ShouldHaveSingleItem();
            level.ShouldBe(LogLevel.Error, "sign-in on the server's own ring cannot issue cookies");
            message.ShouldContain("Stored API keys and agent TUI managed secrets cannot be saved or read");
            message.ShouldContain("set Review:Auth:KeyRingPath");

            signedIn.Auth.KeyRingPath = Path.Combine(root, "signin");
            logger.Entries.Clear();
            await new AgentTuiKeyRingStartupNotice(status, Options.Create(signedIn), logger).StartAsync(CancellationToken.None);
            logger.Entries.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Warning);

            logger.Entries.Clear();
            await new AgentTuiKeyRingStartupNotice(status with { Ready = true, Reason = null }, Options.Create(new ReviewSettings()), logger)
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

        AgentTuiKeyRingStatus.IsPreloadFailure(Event("Microsoft.AspNetCore.DataProtection.KeyManagement.KeyRingProvider", 66)).ShouldBeTrue();
        AgentTuiKeyRingStatus.IsPreloadFailure(Event("Microsoft.AspNetCore.DataProtection.KeyManagement.KeyRingProvider", 65)).ShouldBeFalse();
        AgentTuiKeyRingStatus.IsPreloadFailure(Event("Antiphon.Server.Something", 66)).ShouldBeFalse();
    }

    private sealed class CapturingLogger : ILogger<AgentTuiKeyRingStartupNotice>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
