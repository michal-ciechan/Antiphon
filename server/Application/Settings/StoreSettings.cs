using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #323: section <c>Store</c>, Antiphon's on-disk store for cached remote data and tracked state. Everything but
/// <see cref="Root"/> is read on each use, so a database override applies at once; <see cref="Root"/> is read at startup.
/// </summary>
public sealed partial class StoreSettings
{
    public const string SectionName = "Store";

    /// <summary>The built-in namespace of CODEOWNERS files (7 days; at a commit they never go stale, so the time is only for space).</summary>
    public const string CodeOwners = "codeowners";

    /// <summary>GitHub #324: the built-in namespace of tracked pull requests' state (7 days from the last write, archived 7 more).</summary>
    public const string PrState = "pr-state";

    /// <summary>GitHub #324: the built-in namespace of ETag-validated code-host answers (unread for 7 days: deleted; at most 256 MiB).</summary>
    public const string CodeHost = "code-host";

    /// <summary>
    /// The store's directory, absolute. Empty: <c>%LOCALAPPDATA%\Antiphon\store</c> on Windows, else
    /// <c>$XDG_DATA_HOME/antiphon/store</c> (or <c>~/.local/share/antiphon/store</c>). Put it on the persistent volume. Read at startup.
    /// </summary>
    public string? Root { get; set; }

    /// <summary>The whole store's byte cap; past it the least recently read entries are evicted. Default 1 GiB.</summary>
    public long MaxBytes { get; set; } = 1L << 30;

    /// <summary>How often the sweeper runs. Default one hour.</summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>False stops the sweeper (the store still reads and writes).</summary>
    public bool SweepEnabled { get; set; } = true;

    /// <summary>Per namespace: its time to live, unread delete, archive retention and byte cap.</summary>
    public Dictionary<string, StoreNamespaceSettings> Namespaces { get; set; } = new(StringComparer.Ordinal);

    /// <summary>A namespace's settings: what is set for it, over the built-in defaults.</summary>
    public StoreNamespaceSettings For(string ns)
    {
        var builtIn = ns switch
        {
            CodeOwners => new StoreNamespaceSettings { Ttl = TimeSpan.FromDays(7) },
            // GitHub #324: a tracked pull request's state lives 7 days from its last write (the daily reconcile rewrites every tracked
            // one), then the archive keeps it 7 more.
            PrState => new StoreNamespaceSettings { Ttl = TimeSpan.FromDays(7), ArchiveRetention = TimeSpan.FromDays(7) },
            // GitHub #324: persisted code-host answers are only worth their ETag: never archived, and at most 256 MiB.
            CodeHost => new StoreNamespaceSettings { ArchiveRetention = TimeSpan.Zero, MaxBytes = 256L << 20 },
            _ => new StoreNamespaceSettings(),
        };
        if (!Namespaces.TryGetValue(ns, out var set))
            return builtIn;
        return new StoreNamespaceSettings
        {
            Ttl = set.Ttl ?? builtIn.Ttl,
            UnreadDeleteAfter = set.UnreadDeleteAfter ?? builtIn.UnreadDeleteAfter,
            ArchiveRetention = set.ArchiveRetention ?? builtIn.ArchiveRetention,
            MaxBytes = set.MaxBytes ?? builtIn.MaxBytes,
        };
    }

    public static bool IsNamespace(string? ns) => ns is not null && NamespacePattern().IsMatch(ns);

    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (Root is { Length: > 0 } root && !Path.IsPathFullyQualified(root))
            problems.Add($"{SectionName}:Root '{root}' is not an absolute path.");
        if (MaxBytes <= 0)
            problems.Add($"{SectionName}:MaxBytes {MaxBytes} is not above 0.");
        if (SweepInterval < TimeSpan.FromMinutes(1))
            problems.Add($"{SectionName}:SweepInterval {SweepInterval} is under a minute.");
        foreach (var (ns, set) in Namespaces)
        {
            var prefix = $"{SectionName}:Namespaces:{ns}";
            if (!IsNamespace(ns))
                problems.Add($"{prefix}: a namespace is lower-case letters, digits and '-', starting with a letter or digit (at most 63).");
            if (set.Ttl is { } ttl && ttl <= TimeSpan.Zero)
                problems.Add($"{prefix}:Ttl {ttl} is not above 0.");
            if (set.UnreadDeleteAfter is { } unread && unread <= TimeSpan.Zero)
                problems.Add($"{prefix}:UnreadDeleteAfter {unread} is not above 0.");
            if (set.ArchiveRetention is { } retention && retention < TimeSpan.Zero)
                problems.Add($"{prefix}:ArchiveRetention {retention} is below 0.");
            if (set.MaxBytes is { } max && max <= 0)
                problems.Add($"{prefix}:MaxBytes {max} is not above 0.");
        }

        return problems;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex NamespacePattern();
}

/// <summary>One namespace's settings; null takes the default.</summary>
public sealed class StoreNamespaceSettings
{
    /// <summary>An entry's time to live when the writer gives none. Null: no expiry (the unread rule and the caps still apply).</summary>
    public TimeSpan? Ttl { get; set; }

    /// <summary>An entry nobody read for this long is deleted outright. Default 7 days.</summary>
    public TimeSpan? UnreadDeleteAfter { get; set; }

    /// <summary>How long an expired entry is kept in the archive. Default 30 days; 0 deletes it at once.</summary>
    public TimeSpan? ArchiveRetention { get; set; }

    /// <summary>The namespace's byte cap; past it the least recently read entries are evicted. Null: only the store's cap.</summary>
    public long? MaxBytes { get; set; }

    public TimeSpan UnreadDeleteAfterOrDefault => UnreadDeleteAfter ?? TimeSpan.FromDays(7);

    public TimeSpan ArchiveRetentionOrDefault => ArchiveRetention ?? TimeSpan.FromDays(30);
}
