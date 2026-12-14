using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// GitHub #264: the database configuration layer. It beats the sources before it, swaps its keys at once (options monitors see
/// the change), never applies a secret or a bootstrap key, and the catalog says where each value comes from, whether it is
/// live, and when a restart-only key changed since the start.
/// </summary>
[Category("Unit")]
public sealed class SettingOverridesTests
{
    [Test]
    [Arguments("GitHub:Token")]
    [Arguments("Llm:Providers:0:ApiKey")]
    [Arguments("WebPush:PrivateKey")]
    [Arguments("ConnectionStrings:DefaultConnection")]
    [Arguments("GITHUB_TOKEN")]
    [Arguments("Review:GitHubPat")]
    [Arguments("Review:App:ClientSecret")]
    [Arguments("Smtp:Password")]
    public void Secret_keys_are_never_overridden_or_shown(string key)
    {
        SettingKeys.IsSecret(key).ShouldBeTrue(key);
        SettingKeys.Refusal(key).ShouldNotBeNull().ShouldStartWith("a secret");
    }

    [Test]
    [Arguments("Review:MaxOutputTokens")]
    [Arguments("Review:TokenBudget")]
    [Arguments("Serilog:LogPath")]
    [Arguments("Review:Credentials:Profiles:0:Name")]
    [Arguments("Resilience:MaxRetryAttempts")]
    public void Ordinary_keys_can_be_overridden(string key)
    {
        SettingKeys.IsSecret(key).ShouldBeFalse(key);
        SettingKeys.Refusal(key).ShouldBeNull(key);
    }

    [Test]
    public void Bootstrap_and_malformed_keys_are_refused_and_only_audited_sections_are_live()
    {
        SettingKeys.Refusal("Postgres:DisableJit").ShouldBe("read before the database layer loads");
        SettingKeys.Refusal(SettingKeys.OverridesEnabledKey).ShouldBe("read before the database layer loads");
        foreach (var bad in new[] { "", " Review:X", "Review:", ":X", "Review::X" })
            SettingKeys.Refusal(bad).ShouldBe("not a configuration key", $"'{bad}'");
        SettingKeys.IsLive("Resilience:MaxRetryAttempts").ShouldBeTrue();
        SettingKeys.IsLive("Review:Credentials:Profiles:0:Name").ShouldBeTrue();
        SettingKeys.IsLive("ResilienceExtra:X").ShouldBeFalse("a section prefix is matched on a whole segment");
        SettingKeys.IsLive("Review:MaxOutputTokens").ShouldBeFalse();
    }

    [Test]
    public void The_database_layer_beats_earlier_sources_and_an_options_monitor_sees_a_change_at_once()
    {
        var (configuration, source) = Configuration(new() { ["Probe:Mode"] = "file", ["Probe:Count"] = "2" });
        var services = new ServiceCollection().AddOptions().Configure<Probe>(configuration.GetSection("Probe")).BuildServiceProvider();
        var monitor = services.GetRequiredService<IOptionsMonitor<Probe>>();
        monitor.CurrentValue.Mode.ShouldBe("file");
        var changes = 0;
        using var subscription = monitor.OnChange(_ => changes++);

        source.Provider.Apply([new SettingOverrideRow("Probe:Mode", "database"), new SettingOverrideRow("GitHub:Token", "leak")]).ShouldBeTrue();

        monitor.CurrentValue.Mode.ShouldBe("database");
        monitor.CurrentValue.Count.ShouldBe(2, "keys the database does not set keep their earlier source");
        configuration["GitHub:Token"].ShouldBeNull("a secret row is never applied");
        source.Provider.Refused.ShouldHaveSingleItem().Key.ShouldBe("GitHub:Token");
        changes.ShouldBe(1);

        source.Provider.Apply([new SettingOverrideRow("Probe:Mode", "database"), new SettingOverrideRow("GitHub:Token", "leak")])
            .ShouldBeFalse("the same rows change nothing and raise no reload");
        changes.ShouldBe(1);

        source.Provider.Apply([]).ShouldBeTrue();
        monitor.CurrentValue.Mode.ShouldBe("file", "a cleared override falls back to the earlier source");
    }

    [Test]
    public void A_failed_read_keeps_the_last_good_set_and_is_reported_until_the_next_good_read()
    {
        var (configuration, source) = Configuration(new() { ["Probe:Mode"] = "file" });
        source.Provider.Apply([new SettingOverrideRow("Probe:Mode", "database")]);

        source.Provider.Fail(new TimeoutException("database down"));

        configuration["Probe:Mode"].ShouldBe("database");
        source.Provider.LastError.ShouldBe("TimeoutException: database down");
        source.Provider.Apply([new SettingOverrideRow("Probe:Mode", "database")]);
        source.Provider.LastError.ShouldBeNull();
    }

    [Test]
    public void The_catalog_names_each_source_hides_secrets_and_marks_a_changed_restart_only_key_pending()
    {
        var (configuration, source) = Configuration(new()
        {
            ["Probe:Mode"] = "file",
            ["Resilience:MaxRetryAttempts"] = "6",
            ["GitHub:Token"] = "configured",
        });
        var catalog = new SettingsCatalog(configuration, source);
        var now = new DateTime(2026, 12, 14, 16, 0, 0, DateTimeKind.Utc);
        source.Provider.Apply([new SettingOverrideRow("Probe:Mode", "database"), new SettingOverrideRow("Resilience:MaxRetryAttempts", "3")]);
        SettingOverride[] rows =
        [
            new() { Key = "Probe:Mode", Value = "database", Revision = 2, UpdatedBy = "lee", UpdatedAt = now, Reason = "trial" },
            new() { Key = "Resilience:MaxRetryAttempts", Value = "3", Revision = 1, UpdatedBy = "lee", UpdatedAt = now },
        ];

        var view = catalog.Read(rows);

        view.OverridesEnabled.ShouldBeFalse("this source was built switched off");
        var mode = view.Entries.Single(e => e.Key == "Probe:Mode");
        (mode.Value, mode.RunningValue, mode.Source, mode.Live, mode.PendingRestart).ShouldBe(("database", "file", "database", false, true));
        mode.Override.ShouldBe(new SettingOverrideInfo("database", 2, "lee", now, "trial"));
        var retries = view.Entries.Single(e => e.Key == "Resilience:MaxRetryAttempts");
        (retries.Value, retries.Source, retries.Live, retries.PendingRestart).ShouldBe(("3", "database", true, false));
        var token = view.Entries.Single(e => e.Key == "GitHub:Token");
        (token.Value, token.RunningValue, token.Secret, token.Source).ShouldBe(((string?)null, (string?)null, true, "memory"));
    }

    [Test]
    public void An_override_must_keep_the_key_spelling_and_the_kind_of_its_current_value()
    {
        var (configuration, source) = Configuration(new()
        {
            ["Probe:Enabled"] = "true",
            ["Probe:Count"] = "2",
            ["Probe:Ratio"] = "0.5",
            ["Probe:Wait"] = "00:05:00",
            ["Probe:Nested:Leaf"] = "x",
        });
        var catalog = new SettingsCatalog(configuration, source);

        catalog.Check("Probe:Enabled", "false").ShouldBeNull();
        catalog.Check("Probe:Enabled", "maybe").ShouldBe("Probe:Enabled is a flag (now true); use true or false.");
        catalog.Check("probe:enabled", "false").ShouldBe("Configuration spells this key Probe:Enabled; use that spelling.");
        catalog.Check("Probe:Count", "3").ShouldBeNull();
        catalog.Check("Probe:Count", "three").ShouldBe("Probe:Count is a whole number (now 2).");
        catalog.Check("Probe:Ratio", "0.75").ShouldBeNull();
        catalog.Check("Probe:Ratio", "most").ShouldBe("Probe:Ratio is a number (now 0.5).");
        catalog.Check("Probe:Wait", "00:01:00").ShouldBeNull();
        catalog.Check("Probe:Wait", "soon").ShouldBe("Probe:Wait is a time span (now 00:05:00), such as 00:05:00.");
        catalog.Check("Probe:Nested", "x").ShouldBe("Probe:Nested is a section, not a key; override one of its keys.");
        catalog.Check("Probe:New", "anything").ShouldBeNull("a key no source sets yet takes any value");
        catalog.Check("GitHub:Token", "x").ShouldBe("GitHub:Token cannot be overridden: it is a secret: secrets are never stored in the database.");
        catalog.Check("Probe:Mode", new string('x', 4001)).ShouldBe("An override value is at most 4000 characters.");
    }

    private static (IConfigurationRoot Configuration, DatabaseSettingsSource Source) Configuration(Dictionary<string, string?> values)
    {
        var source = new DatabaseSettingsSource(enabled: false);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Add(source).Build();
        return (configuration, source);
    }

    public sealed class Probe
    {
        public string Mode { get; set; } = "";

        public int Count { get; set; }
    }
}
