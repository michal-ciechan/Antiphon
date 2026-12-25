using System.Collections.Concurrent;
using Antiphon.Server.Composition;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Infrastructure.C2497SettingsCatalogDefaultsTests;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-2499 (Review 9eae21a9 of CARD-2497): the settings catalog lists only sections the configuration binder fills (A-1), shows a
/// bound key's default after the options type's PostConfigure actions as the process started (A-2), and logs a missed reflection or
/// a failed defaults read once without caching the failure (A-3).
/// </summary>
[Category("Unit")]
public sealed class C2499SettingsCatalogFollowUpTests
{
    [Test]
    public void The_web_host_catalog_lists_no_framework_options_defaults()
    {
        var root = Directory.CreateTempSubdirectory("c2499-host-");
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root.FullName, EnvironmentName = "Production" });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Settings:DatabaseOverrides:Enabled"] = "false" });
            builder.AddAntiphonSettingOverrides();
            builder.Services.Configure<DefaultsProbe>(builder.Configuration.GetSection("Defaults"));
            using var services = builder.Services.BuildServiceProvider();

            var entries = services.GetRequiredService<SettingsCatalog>().Read([]).Entries;

            entries.Single(e => e.Key == "Defaults:Count").Source.ShouldBe("default", "the control: a bound section is listed on the real host");
            entries.Where(e => e.Source == "default" && !e.Key.StartsWith("Defaults:", StringComparison.Ordinal)).Select(e => e.Key)
                .ShouldBeEmpty("LoggerFilterOptions and HostFilteringOptions watch a section the binder never fills");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public void A_change_token_source_without_the_binder_for_its_name_is_not_a_bound_section()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = "Warning" }).Build();
        var collection = new ServiceCollection();
        collection.AddLogging(logging => logging.AddConfiguration(configuration.GetSection("Logging")));
        collection.Configure<LiveProbe>("bound", configuration.GetSection("Bound"));
        collection.AddSingleton<IOptionsChangeTokenSource<LiveProbe>>(new ConfigurationChangeTokenSource<LiveProbe>("watched", configuration.GetSection("Watched")));
        collection.Configure<LiveProbe>("watched", probe => probe.MaxRetryAttempts = 9);

        SettingsCatalog.BoundSections(collection).ShouldBe(
            [new BoundSettingsSection("Bound", typeof(LiveProbe), "bound")],
            "LoggerFilterOptions is filled by LoggerFilterConfigureOptions, and a watched name configured in code binds nothing");
    }

    [Test]
    public void A_bound_default_shows_the_post_configured_value_the_process_started_with()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Settings:DatabaseOverrides:Enabled"] = "false" });
        builder.AddAntiphonSettingOverrides();
        var section = builder.Configuration.GetSection("Defaults");
        // The shape of Review:DemoSeedEnabled: absent, the value follows the environment (here off), not the code default (on).
        builder.Services.AddOptions<DefaultsProbe>().Bind(section).PostConfigure(p => p.Enabled = section.GetValue<bool?>("Enabled") ?? false);
        builder.Services.PostConfigure<DefaultsProbe>("other", p => p.Count = 9);
        builder.Services.PostConfigureAll<DefaultsProbe>(p => p.Ratio = 0.25);
        using var services = builder.Services.BuildServiceProvider();
        var catalog = services.GetRequiredService<SettingsCatalog>();
        services.GetRequiredService<IOptions<DefaultsProbe>>().Value.Enabled.ShouldBeFalse("the control: the server runs with the post-configured value");

        services.GetRequiredService<DatabaseSettingsSource>().Provider.Apply([new SettingOverrideRow("Defaults:Enabled", "true")]);
        var now = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
        var entries = catalog.Read([new() { Key = "Defaults:Enabled", Value = "true", Revision = 1, UpdatedBy = "lee", UpdatedAt = now }])
            .Entries.ToDictionary(e => e.Key);

        var enabled = entries["Defaults:Enabled"];
        (enabled.Value, enabled.RunningValue, enabled.Source, enabled.PendingRestart).ShouldBe(("true", "False", "database", true),
            "the process started with the post-configured default, read when the catalog recorded the start");
        (entries["Defaults:Ratio"].Value, entries["Defaults:Ratio"].Source).ShouldBe(("0.25", "default"), "a PostConfigureAll action applies");
        entries["Defaults:Count"].Value.ShouldBe("3", "another name's PostConfigure does not apply");
    }

    [Test]
    public void A_throwing_post_configure_is_logged_and_the_other_defaults_stay_listed()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Settings:DatabaseOverrides:Enabled"] = "false" });
        var logs = new ListLoggerProvider();
        builder.Services.AddSingleton<ILoggerProvider>(logs);
        builder.AddAntiphonSettingOverrides();
        builder.Services.AddOptions<LiveProbe>().Bind(builder.Configuration.GetSection("Resilience"))
            .PostConfigure(_ => throw new InvalidOperationException("post-configure broke"));
        builder.Services.Configure<DefaultsProbe>(builder.Configuration.GetSection("Defaults"));
        using var services = builder.Services.BuildServiceProvider();

        var entries = services.GetRequiredService<SettingsCatalog>().Read([]).Entries.ToDictionary(e => e.Key);

        entries["Defaults:Count"].Value.ShouldBe("3");
        entries["Resilience:Delay"].Value.ShouldBe("00:00:01", "the code default stands when a PostConfigure throws");
        logs.Warnings().ShouldHaveSingleItem().ShouldContain(nameof(LiveProbe));
    }

    [Test]
    public void A_change_token_source_without_its_configuration_field_is_logged_once()
    {
        var configuration = new ConfigurationBuilder().Build();
        var collection = new ServiceCollection();
        collection.Configure<DefaultsProbe>(configuration.GetSection("Defaults"));
        collection.Configure<LiveProbe>(configuration.GetSection("Resilience"));
        var logs = new ListLoggerProvider();

        SettingsCatalog.BoundSections(collection, logs.CreateLogger("catalog"), _ => null).ShouldBeEmpty();

        logs.Warnings().ShouldHaveSingleItem().ShouldContain("ConfigurationChangeTokenSource");
        SettingsCatalog.BoundSections(collection, logs.CreateLogger("catalog")).Count.ShouldBe(2, "the control: the real field is found");
        logs.Warnings().Count.ShouldBe(1);
    }

    [Test]
    public void A_failed_defaults_read_is_logged_once_and_retried()
    {
        var source = new DatabaseSettingsSource(enabled: false);
        var configuration = new ConfigurationBuilder().Add(source).Build();
        var logs = new ListLoggerProvider();
        var calls = 0;
        var catalog = new SettingsCatalog(configuration, source, () => ++calls switch
        {
            <= 2 => throw new InvalidOperationException("bound sections unreadable"),
            _ => [new BoundSettingsSection("Defaults", typeof(DefaultsProbe))],
        }, logs.CreateLogger("catalog"));

        catalog.Read([]).Entries.ShouldNotContain(e => e.Key == "Defaults:Count", "a failed read lists only the keys sources set");
        var entries = catalog.Read([]).Entries;

        entries.ShouldContain(e => e.Key == "Defaults:Count", "the failure is not cached: a later read lists the defaults");
        catalog.Read([]).Entries.Count.ShouldBe(entries.Count);
        calls.ShouldBe(3, "the defaults are read once they are read successfully");
        logs.Warnings().ShouldHaveSingleItem().ShouldContain("bound sections unreadable");
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> entries = new();

        public IReadOnlyList<string> Warnings() => entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();

        public ILogger CreateLogger(string categoryName) => new ListLogger(entries);

        public void Dispose()
        {
        }

        private sealed class ListLogger(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((logLevel, formatter(state, exception) + (exception is null ? "" : " " + exception.Message)));
        }
    }
}
