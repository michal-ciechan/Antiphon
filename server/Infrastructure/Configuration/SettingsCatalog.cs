using System.Globalization;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.Memory;

namespace Antiphon.Server.Infrastructure.Configuration;

/// <summary>GitHub #264: who set a database override, when and why.</summary>
public sealed record SettingOverrideInfo(string Value, int Revision, string UpdatedBy, DateTime UpdatedAt, string? Reason);

/// <summary>
/// GitHub #264: one configuration key. <see cref="Value"/> is the effective configuration value now and
/// <see cref="RunningValue"/> the value the process started with; they differ for a restart-only key changed since the
/// start (<see cref="PendingRestart"/>). Secrets carry no values.
/// </summary>
public sealed record SettingCatalogEntry(
    string Key,
    string? Value,
    string? RunningValue,
    bool Secret,
    string Source,
    bool Live,
    bool PendingRestart,
    SettingOverrideInfo? Override,
    string? Refused);

/// <summary>CARD-2497: an options type bound to a configuration section (<c>Configure&lt;T&gt;(section)</c> or <c>AddOptions&lt;T&gt;().Bind(section)</c>).</summary>
public sealed record BoundSettingsSection(string Path, Type OptionsType);

public sealed record SettingsCatalogView(bool OverridesEnabled, DateTime? LoadedAt, string? Error, IReadOnlyList<SettingCatalogEntry> Entries);

/// <summary>
/// GitHub #264: every configuration key any source sets, with its effective value, the source it comes from, whether
/// the server applies it live or at the next restart, and its database override. The process environment's own
/// variables (top-level keys with no section, such as <c>PATH</c>) are not settings and are left out.
/// </summary>
public sealed class SettingsCatalog
{
    private readonly IConfigurationRoot root;
    private readonly DatabaseSettingsSource database;
    private readonly IReadOnlyDictionary<string, string> startup;

    public SettingsCatalog(IConfiguration configuration, DatabaseSettingsSource database)
        : this(configuration, database, static () => [])
    {
    }

    public SettingsCatalog(IConfiguration configuration, DatabaseSettingsSource database, Func<IReadOnlyList<BoundSettingsSection>> bound)
    {
        root = configuration as IConfigurationRoot
            ?? throw new InvalidOperationException("The settings catalog needs the configuration root.");
        this.database = database;
        startup = Effective();
    }

    /// <summary>CARD-2497: the sections a service collection binds options types to (red seam: none yet).</summary>
    public static IReadOnlyList<BoundSettingsSection> BoundSections(IServiceCollection collection) => [];

    public SettingsCatalogView Read(IReadOnlyList<SettingOverride> overrides)
    {
        var current = Effective();
        var byKey = overrides.ToDictionary(o => o.Key, StringComparer.OrdinalIgnoreCase);
        var refused = database.Provider.Refused.ToDictionary(r => r.Key, r => r.Refusal, StringComparer.OrdinalIgnoreCase);
        var keys = current.Keys.Concat(byKey.Keys).Concat(startup.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);
        var entries = keys.Select(key => Entry(key, current, byKey, refused)).ToList();
        return new SettingsCatalogView(database.Enabled, database.Provider.LoadedAt, database.Provider.LastError, entries);
    }

    public SettingCatalogEntry Entry(string key, IReadOnlyList<SettingOverride> overrides)
    {
        var refused = database.Provider.Refused.ToDictionary(r => r.Key, r => r.Refusal, StringComparer.OrdinalIgnoreCase);
        return Entry(key, Effective(), overrides.ToDictionary(o => o.Key, StringComparer.OrdinalIgnoreCase), refused);
    }

    /// <summary>
    /// Why <paramref name="value"/> cannot be stored for <paramref name="key"/>, or null when it can: a refused key, a spelling
    /// other than configuration's, or a value of another kind than the key's current one (a flag, a whole number, a number or
    /// a time span).
    /// </summary>
    public string? Check(string key, string value)
    {
        if (SettingKeys.Refusal(key) is { } refusal)
            return $"{key} cannot be overridden: it is {refusal}.";
        if (value.Length > 4000)
            return "An override value is at most 4000 characters.";
        var current = Effective();
        var spelled = current.Keys.FirstOrDefault(known => known.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (spelled is not null && !spelled.Equals(key, StringComparison.Ordinal))
            return $"Configuration spells this key {spelled}; use that spelling.";
        if (current.Keys.Any(known => known.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase)))
            return $"{key} is a section, not a key; override one of its keys.";
        if (spelled is null || current[spelled] is not { Length: > 0 } existing)
            return null;
        if (bool.TryParse(existing, out _) && !bool.TryParse(value, out _))
            return $"{key} is a flag (now {existing}); use true or false.";
        if (long.TryParse(existing, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            && !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            return $"{key} is a whole number (now {existing}).";
        if (double.TryParse(existing, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
            && !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            return $"{key} is a number (now {existing}).";
        if (existing.Contains(':') && TimeSpan.TryParse(existing, CultureInfo.InvariantCulture, out _)
            && !TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out _))
            return $"{key} is a time span (now {existing}), such as 00:05:00.";
        return null;
    }

    private SettingCatalogEntry Entry(string key, IReadOnlyDictionary<string, string> current,
        IReadOnlyDictionary<string, SettingOverride> overrides, IReadOnlyDictionary<string, string> refused)
    {
        var secret = SettingKeys.IsSecret(key);
        var live = SettingKeys.IsLive(key);
        current.TryGetValue(key, out var value);
        startup.TryGetValue(key, out var running);
        var pending = !live && !string.Equals(value, running, StringComparison.Ordinal);
        var info = overrides.TryGetValue(key, out var row) && !secret
            ? new SettingOverrideInfo(row.Value, row.Revision, row.UpdatedBy, row.UpdatedAt, row.Reason)
            : null;
        return new SettingCatalogEntry(
            key,
            secret ? null : value,
            secret ? null : running,
            secret,
            Supplier(key) is { } provider ? Label(provider) : "default",
            live,
            pending,
            info,
            refused.GetValueOrDefault(key));
    }

    /// <summary>Every key with a value, by the effective (last-source-wins) configuration, without the process environment's own variables.</summary>
    private Dictionary<string, string> Effective()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in root.AsEnumerable())
        {
            if (value is null)
                continue;
            if (!key.Contains(':') && Supplier(key) is EnvironmentVariablesConfigurationProvider)
                continue;
            values[key] = value;
        }

        return values;
    }

    private IConfigurationProvider? Supplier(string key) => root.Providers.Reverse().FirstOrDefault(provider => provider.TryGet(key, out _));

    internal static string Label(IConfigurationProvider provider) => provider switch
    {
        DatabaseSettingsProvider => "database",
        JsonConfigurationProvider json => Path.GetFileName(json.Source.Path) is { Length: > 0 } file ? file : "json file",
        EnvironmentVariablesConfigurationProvider => "environment",
        CommandLineConfigurationProvider => "command line",
        MemoryConfigurationProvider => "memory",
        ChainedConfigurationProvider => "host",
        _ => provider.GetType().Name,
    };
}
