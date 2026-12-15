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
using Microsoft.Extensions.Logging.Abstractions;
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

/// <summary>
/// CARD-2497: an options type bound to a configuration section (<c>Configure&lt;T&gt;(section)</c> or <c>AddOptions&lt;T&gt;().Bind(section)</c>);
/// CARD-2499: <see cref="Name"/> is the options name it is bound for.
/// </summary>
public sealed record BoundSettingsSection(string Path, Type OptionsType, string Name = "");

public sealed record SettingsCatalogView(bool OverridesEnabled, DateTime? LoadedAt, string? Error, IReadOnlyList<SettingCatalogEntry> Entries);
/// <summary>
/// GitHub #264: every configuration key any source sets, with its effective value, the source it comes from, whether
/// the server applies it live or at the next restart, and its database override. The process environment's own
/// variables (top-level keys with no section, such as <c>PATH</c>) are not settings and are left out. CARD-2497: every key of
/// a bound settings section is listed too; a key no source sets shows its code default with the source <c>default</c>, and that
/// default is also the value the process started with. CARD-2499: the default is a fresh options instance after the options
/// type's registered <c>PostConfigure</c> actions, read when the catalog is built (as the process starts).
/// </summary>
public sealed class SettingsCatalog
{
    private readonly IConfigurationRoot root;
    private readonly DatabaseSettingsSource database;
    private readonly IReadOnlyDictionary<string, string> startup;
    private readonly Func<IReadOnlyList<BoundSettingsSection>> bound;
    private readonly IServiceCollection? services;
    private readonly ILogger logger;
    private IReadOnlyDictionary<string, string?>? defaults;
    private int defaultsFailureLogged;

    /// <summary>How deep the walk of a bound section's nested settings goes.</summary>
    private const int MaxDefaultsDepth = 8;

    public SettingsCatalog(IConfiguration configuration, DatabaseSettingsSource database)
        : this(configuration, database, static () => [])
    {
    }

    public SettingsCatalog(IConfiguration configuration, DatabaseSettingsSource database, Func<IReadOnlyList<BoundSettingsSection>> bound,
        ILogger? logger = null)
        : this(configuration, database, bound, null, logger ?? NullLogger.Instance)
    {
    }

    /// <summary>CARD-2499: the server's catalog reads the bound sections and their <c>PostConfigure</c> actions from its service collection.</summary>
    public SettingsCatalog(IConfiguration configuration, DatabaseSettingsSource database, IServiceCollection services, ILogger<SettingsCatalog> logger)
        : this(configuration, database, () => BoundSections(services, logger), services, logger)
    {
    }

    private SettingsCatalog(IConfiguration configuration, DatabaseSettingsSource database, Func<IReadOnlyList<BoundSettingsSection>> bound,
        IServiceCollection? services, ILogger logger)
    {
        root = configuration as IConfigurationRoot
            ?? throw new InvalidOperationException("The settings catalog needs the configuration root.");
        this.database = database;
        this.bound = bound;
        this.services = services;
        this.logger = logger;
        startup = Effective();
        // CARD-2499 (A-2): a PostConfigure action may read configuration, so the defaults are read with the configuration the process
        // starts with. Only a failed read here is retried on a later read, with the configuration then.
        DefaultValues();
    }

    /// <summary>
    /// CARD-2497: the sections a service collection binds options types to: each <c>Configure&lt;T&gt;(section)</c> and
    /// <c>AddOptions&lt;T&gt;().Bind(section)</c> registers a <see cref="ConfigurationChangeTokenSource{TOptions}"/> holding its section
    /// beside the binder's <see cref="NamedConfigureFromConfigurationOptions{TOptions}"/> for the same name. An options type configured
    /// in code only binds none. CARD-2499 (A-1): a change token source with no binder for its options name is not a bound section: the
    /// framework watches <c>Logging</c> for <c>LoggerFilterOptions</c> and the root for <c>HostFilteringOptions</c>, which their own
    /// configure actions fill, so a key the binder would read there is read by nothing.
    /// </summary>
    public static IReadOnlyList<BoundSettingsSection> BoundSections(IServiceCollection collection) => BoundSections(collection, NullLogger.Instance);

    /// <inheritdoc cref="BoundSections(IServiceCollection)"/>
    public static IReadOnlyList<BoundSettingsSection> BoundSections(IServiceCollection collection, ILogger logger) =>
        BoundSections(collection, logger, ConfigurationField);

    /// <summary>
    /// <paramref name="field"/> finds a change token source's configuration field. CARD-2499 (A-3): when it finds none (a framework
    /// upgrade renamed or moved it), the source's section is left out and one warning names how many were.
    /// </summary>
    internal static IReadOnlyList<BoundSettingsSection> BoundSections(IServiceCollection collection, ILogger logger, Func<Type, FieldInfo?> field)
    {
        var binders = collection
            .Where(d => !d.IsKeyedService && Constructed(d.ImplementationInstance, typeof(NamedConfigureFromConfigurationOptions<>)))
            .Select(d => (Type: d.ImplementationInstance!.GetType().GetGenericArguments()[0], Name: OptionsName(d.ImplementationInstance)))
            .ToHashSet();
        var sections = new List<BoundSettingsSection>();
        var missed = 0;
        foreach (var descriptor in collection)
        {
            if (descriptor.IsKeyedService || !descriptor.ServiceType.IsGenericType
                || descriptor.ServiceType.GetGenericTypeDefinition() != typeof(IOptionsChangeTokenSource<>)
                || !Constructed(descriptor.ImplementationInstance, typeof(ConfigurationChangeTokenSource<>)))
                continue;
            var source = descriptor.ImplementationInstance!;
            var type = descriptor.ServiceType.GetGenericArguments()[0];
            var name = OptionsName(source);
            if (!binders.Contains((type, name)))
                continue;
            if (field(source.GetType()) is not { } configuration)
            {
                missed++;
                continue;
            }

            if (SectionPath(configuration.GetValue(source)) is { } path)
                sections.Add(new BoundSettingsSection(path, type, name ?? Options.DefaultName));
        }

        if (missed > 0)
            logger.LogWarning("The settings catalog found no configuration field on {Count} ConfigurationChangeTokenSource registrations "
                + "(a framework change?); their sections' code defaults are not listed.", missed);
        return sections.Distinct().ToList();
    }

    public SettingsCatalogView Read(IReadOnlyList<SettingOverride> overrides)
    {
        var current = Effective();
        var byKey = overrides.ToDictionary(o => o.Key, StringComparer.OrdinalIgnoreCase);
        var refused = database.Provider.Refused.ToDictionary(r => r.Key, r => r.Refusal, StringComparer.OrdinalIgnoreCase);
        var codeDefaults = DefaultValues();
        var keys = current.Keys.Concat(byKey.Keys).Concat(startup.Keys).Concat(codeDefaults.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);
        var entries = keys.Select(key => Entry(key, current, byKey, refused, codeDefaults)).ToList();
        return new SettingsCatalogView(database.Enabled, database.Provider.LoadedAt, database.Provider.LastError, entries);
    }

    public SettingCatalogEntry Entry(string key, IReadOnlyList<SettingOverride> overrides)
    {
        var refused = database.Provider.Refused.ToDictionary(r => r.Key, r => r.Refusal, StringComparer.OrdinalIgnoreCase);
        return Entry(key, Effective(), overrides.ToDictionary(o => o.Key, StringComparer.OrdinalIgnoreCase), refused, DefaultValues());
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
        IReadOnlyDictionary<string, SettingOverride> overrides, IReadOnlyDictionary<string, string> refused,
        IReadOnlyDictionary<string, string?> codeDefaults)
    {
        var secret = SettingKeys.IsSecret(key);
        var live = SettingKeys.IsLive(key);
        var value = current.TryGetValue(key, out var set) ? set : codeDefaults.GetValueOrDefault(key);
        var running = startup.TryGetValue(key, out var started) ? started : codeDefaults.GetValueOrDefault(key);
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
    /// The bound keys' code defaults, read once. CARD-2499 (A-3): a failed read logs one warning and is not kept, so the next read
    /// tries again; until one succeeds the catalog lists only the keys a source sets.
    /// </summary>
    private IReadOnlyDictionary<string, string?> DefaultValues()
    {
        if (Volatile.Read(ref defaults) is { } read)
            return read;
        try
        {
            var values = Defaults(bound(), PostConfigure);
            return Interlocked.CompareExchange(ref defaults, values, null) ?? values;
        }
        catch (Exception exception)
        {
            if (Interlocked.Exchange(ref defaultsFailureLogged, 1) == 0)
                logger.LogWarning(exception, "The settings catalog could not read the code defaults of the bound settings sections; it lists "
                    + "only the keys a source sets until a later read succeeds.");
            return new Dictionary<string, string?>();
        }
    }

    /// <summary>
    /// CARD-2499 (A-2): runs the options type's <c>PostConfigure</c> actions registered as instances (<c>PostConfigure</c>,
    /// <c>PostConfigureAll</c>, <c>AddOptions&lt;T&gt;().PostConfigure</c>) for the section's options name on the fresh instance, in
    /// registration order, as the options factory does after binding. One that throws is logged and the instance keeps what it has.
    /// </summary>
    private void PostConfigure(BoundSettingsSection section, object instance)
    {
        if (services is null)
            return;
        var service = typeof(IPostConfigureOptions<>).MakeGenericType(section.OptionsType);
        var method = service.GetMethod(nameof(IPostConfigureOptions<object>.PostConfigure))!;
        foreach (var action in services.Where(d => !d.IsKeyedService && d.ServiceType == service).Select(d => d.ImplementationInstance).OfType<object>().ToList())
        {
            try
            {
                method.Invoke(action, [section.Name, instance]);
            }
            catch (TargetInvocationException exception)
            {
                logger.LogWarning(exception.InnerException, "A PostConfigure action of {OptionsType} threw while the settings catalog read the "
                    + "code defaults of {Section}; the defaults listed are those before it.", section.OptionsType.FullName, section.Path);
            }
        }
    }

    /// <summary>
    /// CARD-2497: each bound key's code default, by the binder's rules: a public property with a public setter whose type converts from a
    /// string is a key; a nested settings class (set, or get-only and not null) is walked; collections are left out. CARD-2499: after
    /// <paramref name="postConfigure"/>; a secret key's default is not kept.
    /// </summary>
    internal static IReadOnlyDictionary<string, string?> Defaults(IEnumerable<BoundSettingsSection> sections,
        Action<BoundSettingsSection, object>? postConfigure = null)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in sections)
        {
            if (NewInstance(section.OptionsType) is not { } instance)
                continue;
            postConfigure?.Invoke(section, instance);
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
                    values.TryAdd(key, value is null || SettingKeys.IsSecret(key) ? null : converter.ConvertToInvariantString(value));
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

    /// <summary>The configuration a <see cref="ConfigurationChangeTokenSource{TOptions}"/> watches: its only configuration field.</summary>
    private static FieldInfo? ConfigurationField(Type source) =>
        source.GetFields(BindingFlags.Instance | BindingFlags.NonPublic).FirstOrDefault(f => typeof(IConfiguration).IsAssignableFrom(f.FieldType));

    /// <summary>The path of a watched configuration; the root is <c>""</c>.</summary>
    private static string? SectionPath(object? configuration) => configuration switch
    {
        IConfigurationSection section => section.Path,
        IConfigurationRoot => "",
        _ => null,
    };

    private static bool Constructed(object? instance, Type definition) =>
        instance is not null && instance.GetType().IsGenericType && instance.GetType().GetGenericTypeDefinition() == definition;

    /// <summary>The options name a change token source watches or a binder fills (<c>Name</c> on both).</summary>
    private static string? OptionsName(object instance) => instance.GetType().GetProperty("Name")?.GetValue(instance) as string;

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
