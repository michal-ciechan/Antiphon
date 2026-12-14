using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Configuration;

namespace Antiphon.Server.Infrastructure.Configuration;

/// <summary>GitHub #264: one live override row of the server scope.</summary>
public sealed record SettingOverrideRow(string Key, string Value);

/// <summary>GitHub #264: an override row the provider did not apply, and why.</summary>
public sealed record RefusedSettingOverride(string Key, string Refusal);

/// <summary>
/// GitHub #264: the database configuration layer. Added last, so an override beats appsettings and environment
/// variables. It holds no keys until <see cref="DatabaseSettingsReloadService"/> applies the rows it reads through the
/// application's own database context, once the schema is current; <see cref="Apply"/> swaps the whole key set and raises
/// the configuration reload token, so options monitors see a change at once. Secret and bootstrap keys are never applied
/// (<see cref="SettingKeys.Refusal"/>).
/// </summary>
public sealed class DatabaseSettingsProvider : ConfigurationProvider
{
    private readonly object gate = new();

    public DateTime? LoadedAt { get; private set; }

    /// <summary>The last read failure, cleared by the next good read.</summary>
    public string? LastError { get; private set; }

    public IReadOnlyList<RefusedSettingOverride> Refused { get; private set; } = [];

    /// <summary>Nothing to load while the configuration is built: the database is read once the host exists.</summary>
    public override void Load()
    {
    }

    /// <summary>Applies freshly read rows; true when the effective key set changed.</summary>
    public bool Apply(IReadOnlyList<SettingOverrideRow> rows)
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var refused = new List<RefusedSettingOverride>();
        foreach (var row in rows)
        {
            if (SettingKeys.Refusal(row.Key) is { } refusal)
                refused.Add(new RefusedSettingOverride(row.Key, refusal));
            else
                data[row.Key] = row.Value;
        }

        bool changed;
        lock (gate)
        {
            changed = !Same(Data, data);
            if (changed)
                Data = data;
            Refused = refused;
            LoadedAt = DateTime.UtcNow;
            LastError = null;
        }

        if (changed)
            OnReload();
        return changed;
    }

    public void Fail(Exception e)
    {
        lock (gate)
            LastError = $"{e.GetType().Name}: {e.Message}";
    }

    private static bool Same(IDictionary<string, string?> current, Dictionary<string, string?> next) =>
        current.Count == next.Count
        && current.All(pair => next.TryGetValue(pair.Key, out var value) && string.Equals(value, pair.Value, StringComparison.Ordinal));
}

/// <summary>GitHub #264: the source that hands the one provider instance to the configuration builder.</summary>
public sealed class DatabaseSettingsSource(bool enabled) : IConfigurationSource
{
    /// <summary><see cref="SettingKeys.OverridesEnabledKey"/> (default on); off, the layer never holds a key.</summary>
    public bool Enabled { get; } = enabled;

    public DatabaseSettingsProvider Provider { get; } = new();

    public IConfigurationProvider Build(IConfigurationBuilder builder) => Provider;

    /// <summary>
    /// Adds the database layer as the last configuration source. It reads nothing here: the configuration is built before the
    /// service provider, and a test host swaps its database in only when the host is built, so the rows are read later through
    /// the application's database context.
    /// </summary>
    public static DatabaseSettingsSource AddTo(IConfigurationManager configuration)
    {
        var source = new DatabaseSettingsSource(configuration.GetValue(SettingKeys.OverridesEnabledKey, true));
        configuration.Sources.Add(source);
        return source;
    }
}
