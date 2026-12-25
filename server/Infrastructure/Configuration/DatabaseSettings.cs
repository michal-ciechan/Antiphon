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

    /// <summary>
    /// Candidate overrides seen only by the async flow that set them (<see cref="Trial(string, string?)"/>): a write is checked against
    /// the settings' own options validation with the candidates in place, while every other reader keeps seeing the rows in force.
    /// </summary>
    private static readonly AsyncLocal<Candidate?> trial = new();

    /// <summary>The candidate keys (case-insensitive, as configuration keys are) and their values; a null value reads as cleared.</summary>
    private sealed record Candidate(DatabaseSettingsProvider Provider, IReadOnlyDictionary<string, string?> Values);

    public DateTime? LoadedAt { get; private set; }

    /// <summary>The last read failure, cleared by the next good read.</summary>
    public string? LastError { get; private set; }

    public IReadOnlyList<RefusedSettingOverride> Refused { get; private set; } = [];

    /// <summary>
    /// GitHub #264 slice 4: what the reload listeners threw on the last change (an options monitor whose section now fails its
    /// validation rebuilds it inside the reload), or null. The rows are applied and every listener ran; the section keeps its last
    /// valid value where it is read live (<c>LiveOptions</c>).
    /// </summary>
    public string? ListenerError { get; private set; }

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
        {
            // Every reload callback runs before the token throws, as one AggregateException: the change is applied either way.
            try
            {
                OnReload();
                ListenerError = null;
            }
            catch (AggregateException e)
            {
                ListenerError = string.Join("; ", e.Flatten().InnerExceptions.Select(inner => inner.Message).Distinct(StringComparer.Ordinal));
            }
        }

        return changed;
    }

    /// <summary>
    /// Until disposed, this async flow alone reads <paramref name="key"/> as <paramref name="value"/> (null: as cleared, so an earlier
    /// source's value shows). No reload token is raised and no other reader sees it.
    /// </summary>
    public IDisposable Trial(string key, string? value) => Trial([new KeyValuePair<string, string?>(key, value)]);

    /// <summary>
    /// CARD-2543: as <see cref="Trial(string, string?)"/> for several keys at once (a batch write), so a list row whose fields are only
    /// valid together is checked with all of them in place. A key given twice takes its last value.
    /// </summary>
    public IDisposable Trial(IReadOnlyList<KeyValuePair<string, string?>> values)
    {
        var previous = trial.Value;
        var candidates = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
            candidates[key] = value;
        trial.Value = new Candidate(this, candidates);
        return new Restore(previous);
    }

    public override bool TryGet(string key, out string? value)
    {
        if (trial.Value is { } candidate && candidate.Provider == this && candidate.Values.TryGetValue(key, out var candidateValue))
        {
            value = candidateValue;
            return value is not null;
        }

        return base.TryGet(key, out value);
    }

    public override IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath)
    {
        if (trial.Value is not { } candidate || candidate.Provider != this)
            return base.GetChildKeys(earlierKeys, parentPath);

        var keys = new HashSet<string>(Data.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in candidate.Values)
        {
            if (value is null)
                keys.Remove(key);
            else
                keys.Add(key);
        }
        var prefix = parentPath is null ? "" : parentPath + ConfigurationPath.KeyDelimiter;
        var children = keys.Where(k => k.Length > prefix.Length && k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(k => k.IndexOf(ConfigurationPath.KeyDelimiter, prefix.Length, StringComparison.Ordinal) is var end and >= 0
                ? k[prefix.Length..end]
                : k[prefix.Length..])
            .Concat(earlierKeys)
            .ToList();
        children.Sort(ConfigurationKeyComparer.Instance);
        return children;
    }

    private sealed class Restore(Candidate? previous) : IDisposable
    {
        public void Dispose() => trial.Value = previous;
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
