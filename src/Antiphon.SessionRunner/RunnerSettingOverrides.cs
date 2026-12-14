using System.Text.Json;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// GitHub #264: the runner's database setting overrides, pushed by the server over phone-home
/// (<see cref="PhoneHomeOperation.ApplySettings"/>). It is the runner's last configuration source, so an override beats appsettings,
/// environment variables and the command line. Each push replaces the whole set and is written to <c>setting-overrides.json</c> beside
/// <see cref="PhoneHomeSettings.StoreIdPath"/> before it applies, so a restart starts with the last set even before the server
/// reconnects. A changed set raises the reload token: options monitors (<see cref="SettingOverrideRules.RunnerLiveKeys"/>) see it at
/// once, every other key at the next restart. <c>Settings:DatabaseOverrides:Enabled=false</c> turns it off (no feature advertised, the
/// file is not read).
/// </summary>
public sealed class RunnerSettingOverridesSource : IConfigurationSource
{
    public const string FileName = "setting-overrides.json";

    public RunnerSettingOverridesSource(string path, bool enabled)
    {
        Path = path;
        Enabled = enabled;
        Provider = new RunnerSettingOverridesProvider(this);
    }

    public string Path { get; }

    public bool Enabled { get; }

    public RunnerSettingOverridesProvider Provider { get; }

    public IConfigurationProvider Build(IConfigurationBuilder builder) => Provider;

    /// <summary>Adds the source as the last one, its file beside the configured <c>PhoneHome:StoreIdPath</c>.</summary>
    public static RunnerSettingOverridesSource AddTo(IConfigurationManager configuration)
    {
        var storeIdPath = configuration["PhoneHome:StoreIdPath"] is { Length: > 0 } configured ? configured : new PhoneHomeSettings().StoreIdPath;
        var directory = System.IO.Path.GetDirectoryName(storeIdPath);
        var source = new RunnerSettingOverridesSource(
            string.IsNullOrEmpty(directory) ? FileName : System.IO.Path.Combine(directory, FileName),
            configuration.GetValue("Settings:DatabaseOverrides:Enabled", true));
        configuration.Sources.Add(source);
        return source;
    }
}

public sealed class RunnerSettingOverridesProvider : ConfigurationProvider
{
    private readonly RunnerSettingOverridesSource _source;
    private readonly object _gate = new();
    private Dictionary<string, string?>? _startup;

    internal RunnerSettingOverridesProvider(RunnerSettingOverridesSource source) => _source = source;

    /// <summary>The digest of the set in force (the server's), or null before the first push.</summary>
    public string? Digest { get; private set; }

    /// <summary>Reads the persisted set; keys the rules refuse are dropped. A missing or unreadable file is an empty set.</summary>
    public override void Load()
    {
        lock (_gate)
        {
            var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            if (_source.Enabled && File.Exists(_source.Path))
            {
                try
                {
                    var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(_source.Path), Json);
                    foreach (var (key, value) in stored?.Values ?? [])
                    {
                        if (SettingOverrideRules.RunnerRefusal(key) is null && value is { Length: <= SettingOverrideRules.MaxValueLength })
                            data[key] = value;
                    }

                    Digest = stored?.Digest;
                }
                catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
                {
                    // An unreadable file is an empty set until the server pushes again.
                }
            }

            Data = data;
            _startup ??= new Dictionary<string, string?>(data, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Replaces the set with <paramref name="request"/>'s values: refused keys are dropped, the rest written to the file and then applied.
    /// A write that fails throws, leaving the set in force unchanged.
    /// </summary>
    public PhoneHomeApplySettingsResult Apply(PhoneHomeApplySettingsRequest request)
    {
        var refused = new List<PhoneHomeRefusedSetting>();
        var next = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in request.Values)
        {
            var refusal = SettingOverrideRules.RunnerRefusal(key)
                ?? (value is null ? "no value"
                    : value.Length > SettingOverrideRules.MaxValueLength ? $"longer than {SettingOverrideRules.MaxValueLength} characters" : null);
            if (refusal is null)
                next[key] = value;
            else
                refused.Add(new PhoneHomeRefusedSetting(key, refusal));
        }

        bool changed;
        lock (_gate)
        {
            _startup ??= new Dictionary<string, string?>(Data, StringComparer.OrdinalIgnoreCase);
            Persist(next, request.Digest);
            changed = next.Count != Data.Count
                || next.Any(pair => !Data.TryGetValue(pair.Key, out var current) || current != pair.Value);
            Data = next;
            Digest = request.Digest;
        }

        if (changed)
            OnReload();

        return new PhoneHomeApplySettingsResult(request.Digest, [.. next.Keys.Order(StringComparer.OrdinalIgnoreCase)], refused, PendingRestart(next));
    }

    /// <summary>Keys a runner reads only at start whose override differs from the one in force when it started (set, changed or cleared).</summary>
    private List<string> PendingRestart(Dictionary<string, string?> next) =>
        next.Keys.Concat(_startup!.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(key => !SettingOverrideRules.IsRunnerLive(key)
                          && (next.TryGetValue(key, out var now) ? now : null) != (_startup.TryGetValue(key, out var then) ? then : null))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void Persist(Dictionary<string, string?> values, string digest)
    {
        var directory = System.IO.Path.GetDirectoryName(_source.Path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        var temp = _source.Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Stored(digest, values), Json));
        File.Move(temp, _source.Path, overwrite: true);
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private sealed record Stored(string? Digest, Dictionary<string, string?>? Values);
}
