using Antiphon.Server.Composition;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-2497 (GitHub #264 item 2): the settings catalog lists every key of a bound settings section, not only the keys some
/// source sets. A key no source sets shows its code default with the source <c>default</c>; a key a source sets keeps that
/// source; a default is the value the process started with, so an override of a restart-only default key is pending.
/// </summary>
[Category("Unit")]
public sealed class C2497SettingsCatalogDefaultsTests
{
    [Test]
    public void The_catalog_lists_each_bound_key_no_source_sets_with_its_code_default()
    {
        var (configuration, source) = Configuration(new() { ["Defaults:Mode"] = "file" });
        var catalog = new SettingsCatalog(configuration, source, () => [new BoundSettingsSection("Defaults", typeof(DefaultsProbe))]);

        var entries = catalog.Read([]).Entries.ToDictionary(e => e.Key);

        Shape(entries["Defaults:Mode"]).ShouldBe(("file", "file", "memory", false), "a key a source sets keeps that source");
        Shape(entries["Defaults:Count"]).ShouldBe(("3", "3", "default", false));
        Shape(entries["Defaults:Enabled"]).ShouldBe(("True", "True", "default", false));
        Shape(entries["Defaults:Wait"]).ShouldBe(("00:05:00", "00:05:00", "default", false));
        Shape(entries["Defaults:Ratio"]).ShouldBe(("0.5", "0.5", "default", false));
        Shape(entries["Defaults:Kind"]).ShouldBe(("Second", "Second", "default", false));
        Shape(entries["Defaults:Limit"]).ShouldBe(((string?)null, (string?)null, "default", false), "a key with no default value is still a bound key");
        Shape(entries["Defaults:Child:Leaf"]).ShouldBe(("leaf", "leaf", "default", false), "a nested section's keys are listed too");
        Shape(entries["Defaults:Built:Leaf"]).ShouldBe(("leaf", "leaf", "default", false), "a null nested section lists the defaults binding would create");
        Shape(entries["Defaults:renamed"]).ShouldBe(("named", "named", "default", false), "the configuration key name the binder uses");
        var secret = entries["Defaults:ApiKey"];
        (secret.Value, secret.RunningValue, secret.Secret, secret.Source).ShouldBe(((string?)null, (string?)null, true, "default"), "a secret default is never shown");
        entries.Keys.ShouldNotContain("Defaults:Items", "a collection has no scalar default key");
        entries.Keys.ShouldNotContain("Defaults:ReadOnly", "the binder cannot set a get-only scalar");
        entries.Keys.ShouldNotContain("Defaults:Shared", "a static property is not bound");
        entries.Keys.ShouldNotContain("Defaults:Name", "the binder spells it renamed");
        entries.Keys.Count(k => k.StartsWith("Defaults:", StringComparison.Ordinal)).ShouldBe(11);
    }

    [Test]
    public void An_override_of_a_restart_only_default_key_is_pending_and_a_live_one_is_not()
    {
        var (configuration, source) = Configuration([]);
        var catalog = new SettingsCatalog(configuration, source, () =>
        [
            new BoundSettingsSection("Defaults", typeof(DefaultsProbe)),
            new BoundSettingsSection("Resilience", typeof(LiveProbe)),
        ]);
        source.Provider.Apply([new SettingOverrideRow("Defaults:Count", "4"), new SettingOverrideRow("Resilience:MaxRetryAttempts", "6")]);
        var now = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
        SettingOverride[] rows =
        [
            new() { Key = "Defaults:Count", Value = "4", Revision = 1, UpdatedBy = "lee", UpdatedAt = now },
            new() { Key = "Resilience:MaxRetryAttempts", Value = "6", Revision = 1, UpdatedBy = "lee", UpdatedAt = now },
        ];

        var entries = catalog.Read(rows).Entries.ToDictionary(e => e.Key);

        var count = entries["Defaults:Count"];
        (count.Value, count.RunningValue, count.Source, count.Live, count.PendingRestart).ShouldBe(("4", "3", "database", false, true),
            "the process started with the code default");
        var retries = entries["Resilience:MaxRetryAttempts"];
        (retries.Value, retries.RunningValue, retries.Source, retries.Live, retries.PendingRestart).ShouldBe(("6", "2", "database", true, false));
        Shape(entries["Resilience:Delay"]).ShouldBe(("00:00:01", "00:00:01", "default", false));
        catalog.Entry("Defaults:Count", rows).RunningValue.ShouldBe("3", "a single entry reads the same defaults");
        catalog.Entry("Defaults:Enabled", []).Value.ShouldBe("True");
    }

    [Test]
    public void The_bound_sections_are_read_from_the_service_collection()
    {
        var (configuration, _) = Configuration(new() { ["Defaults:Mode"] = "file" });
        var collection = new ServiceCollection();
        collection.Configure<DefaultsProbe>(configuration.GetSection("Defaults"));
        collection.AddOptions<LiveProbe>().Bind(configuration.GetSection("Resilience:Inner"));
        collection.Configure<LiveProbe>("named", configuration.GetSection("Elsewhere"));
        collection.Configure<SettingOverridesTests.Other>(o => o.Mode = "code");

        SettingsCatalog.BoundSections(collection).ShouldBe(
        [
            new BoundSettingsSection("Defaults", typeof(DefaultsProbe)),
            new BoundSettingsSection("Resilience:Inner", typeof(LiveProbe)),
            new BoundSettingsSection("Elsewhere", typeof(LiveProbe), "named"),
        ], ignoreOrder: true, "an options type configured in code only binds no section");
    }

    [Test]
    public void The_server_catalog_reads_the_bound_sections_of_its_own_services()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Settings:DatabaseOverrides:Enabled"] = "false" });
        builder.AddAntiphonSettingOverrides();
        builder.Services.Configure<DefaultsProbe>(builder.Configuration.GetSection("Defaults"));
        using var services = builder.Services.BuildServiceProvider();

        var entries = services.GetRequiredService<SettingsCatalog>().Read([]).Entries.ToDictionary(e => e.Key);

        Shape(entries["Defaults:Count"]).ShouldBe(("3", "3", "default", false), "a section registered after the override layer is listed");
    }

    private static (string? Value, string? Running, string Source, bool Pending) Shape(SettingCatalogEntry entry) =>
        (entry.Value, entry.RunningValue, entry.Source, entry.PendingRestart);

    private static (IConfigurationRoot Configuration, DatabaseSettingsSource Source) Configuration(Dictionary<string, string?> values)
    {
        var source = new DatabaseSettingsSource(enabled: false);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Add(source).Build();
        return (configuration, source);
    }

    public enum ProbeKind
    {
        First,
        Second,
    }

    public sealed class DefaultsProbe
    {
        public static string Shared { get; set; } = "static";

        public string Mode { get; set; } = "auto";

        public int Count { get; set; } = 3;

        public bool Enabled { get; set; } = true;

        public TimeSpan Wait { get; set; } = TimeSpan.FromMinutes(5);

        public double Ratio { get; set; } = 0.5;

        public ProbeKind Kind { get; set; } = ProbeKind.Second;

        public int? Limit { get; set; }

        public string ApiKey { get; set; } = "default-key";

        public ChildProbe Child { get; } = new();

        public ChildProbe? Built { get; set; }

        [ConfigurationKeyName("renamed")]
        public string Name { get; set; } = "named";

        public List<string> Items { get; set; } = ["a"];

        public int ReadOnly => 7;
    }

    public sealed class ChildProbe
    {
        public string Leaf { get; set; } = "leaf";
    }

    public sealed class LiveProbe
    {
        public int MaxRetryAttempts { get; set; } = 2;

        public TimeSpan Delay { get; set; } = TimeSpan.FromSeconds(1);
    }
}
