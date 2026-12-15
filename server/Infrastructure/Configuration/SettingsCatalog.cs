using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.Options;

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
public sealed record BoundSettingsSection(string Path, Type OptionsType, string Name = "");

public sealed record SettingsCatalogView(bool OverridesEnabled, DateTime? LoadedAt, string? Error, IReadOnlyList<SettingCatalogEntry> Entries);

/// <summary>
/// GitHub #264: every configuration key any source sets, with its effective value, the source it comes from, whether
/// the server applies it live or at the next restart, and its database override. The process environment's own
/// variables (top-level keys with no section, such as <c>PATH</c>) are not settings and are left out. CARD-2497: every key of
/// a bound settings section is listed too; a key no source sets shows its code default (the value a fresh options instance
/// holds) with the source <c>default</c>, and that default is also the value the process started with.
/// </summary>
public sealed class SettingsCatalog
{
    private readonly IConfigurationRoot root;
    private readonly DatabaseSettingsSource database;
    private readonly IReadOnlyDictionary<string, string> startup;
    private readonly Lazy<IReadOnlyDictionary<string, string?>> defaults;

    /// <summary>How deep the walk of a bound section's nested settings goes.</summary>
    private const int MaxDefaultsDepth = 8;

    public SettingsCatalog(IConfiguration configuration, DatabaseSettingsSource database)
        : this(configuration, database, static () => [])
    {
    }

    public SettingsCatalog(IConfiguration configuration, DatabaseSettingsSource database, Func<IReadOnlyList<BoundSettingsSection>> bound,
        ILogger? logger = null)
    {
        root = configuration as IConfigurationRoot
            ?? throw new InvalidOperationException("The settings catalog needs the configuration root.");
        this.database = database;
        startup = Effective();
        defaults = new(() => Defaults(bound()));
    }

    /// <summary>
    /// CARD-2497: the sections a service collection binds options types to: each <c>Configure&lt;T&gt;(section)</c> and
    /// <c>AddOptions&lt;T&gt;().Bind(section)</c> registers a <see cref="ConfigurationChangeTokenSource{TOptions}"/> holding its section.
    /// An options type configured in code only binds none.
    /// </summary>
    public static IReadOnlyList<BoundSettingsSection> BoundSections(IServiceCollection collection) =>
        collection
            .Where(d => !d.IsKeyedService && d.ServiceType.IsGenericType
                && d.ServiceType.GetGenericTypeDefinition() == typeof(IOptionsChangeTokenSource<>))
            .Select(d => SectionPath(d.ImplementationInstance) is { } path
                ? new BoundSettingsSection(path, d.ServiceType.GetGenericArguments()[0])
                : null)
            .OfType<BoundSettingsSection>()
            .Distinct()
            .ToList();

    /// <summary>CARD-2499 red seam: the logger and the field lookup are not used yet.</summary>
    public static IReadOnlyList<BoundSettingsSection> BoundSections(IServiceCollection collection, ILogger logger) => BoundSections(collection);

    /// <summary>CARD-2499 red seam: the logger and the field lookup are not used yet.</summary>
    internal static IReadOnlyList<BoundSettingsSection> BoundSections(IServiceCollection collection, ILogger logger, Func<Type, FieldInfo?> field) =>
        BoundSections(collection);

    public SettingsCatalogView Read(IReadOnlyList<SettingOverride> overrides)
    {
        var current = Effective();
        var byKey = overrides.ToDictionary(o => o.Key, StringComparer.OrdinalIgnoreCase);
        var refused = database.Provider.Refused.ToDictionary(r => r.Key, r => r.Refusal, StringComparer.OrdinalIgnoreCase);
        var keys = current.Keys.Concat(byKey.Keys).Concat(startup.Keys).Concat(defaults.Value.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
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
        var value = current.TryGetValue(key, out var set) ? set : defaults.Value.GetValueOrDefault(key);
        var running = startup.TryGetValue(key, out var started) ? started : defaults.Value.GetValueOrDefault(key);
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

    /// <summary>
    /// CARD-2497: each bound key's code default, by the binder's rules: a public property with a public setter whose type converts from a
    /// string is a key; a nested settings class (set, or get-only and not null) is walked; collections are left out.
    /// </summary>
    internal static IReadOnlyDictionary<string, string?> Defaults(IEnumerable<BoundSettingsSection> sections)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in sections)
        {
            if (NewInstance(section.OptionsType) is { } instance)
                WalkDefaults(instance, section.Path, values, [section.OptionsType], 0);
        }

        return values;
    }

    private static void WalkDefaults(object instance, string path, Dictionary<string, string?> values, HashSet<Type> walking, int depth)
    {
        foreach (var property in instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0 || property.GetMethod is not { IsPublic: true })
                continue;
            var name = property.GetCustomAttribute<ConfigurationKeyNameAttribute>()?.Name ?? property.Name;
            var key = path.Length == 0 ? name : path + ConfigurationPath.KeyDelimiter + name;
            var settable = property.SetMethod is { IsPublic: true };
            var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            object? value;
            try
            {
                value = property.GetValue(instance);
            }
            catch (TargetInvocationException)
            {
                continue;
            }

            if (type == typeof(object) || (type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type)))
                continue;
            var converter = TypeDescriptor.GetConverter(type);
            if (converter.CanConvertFrom(typeof(string)))
            {
                if (settable)
                    values.TryAdd(key, value is null ? null : converter.ConvertToInvariantString(value));
                continue;
            }

            if (depth + 1 >= MaxDefaultsDepth || !walking.Add(type))
                continue;
            if ((value ?? (settable ? NewInstance(type) : null)) is { } child)
                WalkDefaults(child, key, values, walking, depth + 1);
            walking.Remove(type);
        }
    }

    private static object? NewInstance(Type type)
    {
        if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters || type.GetConstructor(Type.EmptyTypes) is null)
            return null;
        try
        {
            return Activator.CreateInstance(type);
        }
        catch (TargetInvocationException)
        {
            return null;
        }
    }

    /// <summary>The section a <see cref="ConfigurationChangeTokenSource{TOptions}"/> watches (its only configuration field); the root is <c>""</c>.</summary>
    private static string? SectionPath(object? source)
    {
        if (source is null || !source.GetType().IsGenericType
            || source.GetType().GetGenericTypeDefinition() != typeof(ConfigurationChangeTokenSource<>))
            return null;
        var field = source.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .FirstOrDefault(f => typeof(IConfiguration).IsAssignableFrom(f.FieldType));
        return field?.GetValue(source) switch
        {
            IConfigurationSection section => section.Path,
            IConfigurationRoot => "",
            _ => null,
        };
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
