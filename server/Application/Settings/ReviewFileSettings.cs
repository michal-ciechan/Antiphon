namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #138: how the review engine classifies a changed file (section <c>Review:Files</c>): production, test, config,
/// docs, snapshot or fixture, or generated. The decision diff window ranks and summarises by class; the size exclusions
/// of GitHub #137 are meant to read the same classes. Each entry of <see cref="Classes"/> is keyed by a class name
/// (<c>Production</c>, <c>Test</c>, <c>Config</c>, <c>Docs</c>, <c>Snapshot</c> or <c>Generated</c>, case-insensitive).
/// An unknown class name or a bad glob stops startup naming its key (<c>ReviewFileSettingsValidator</c>).
/// </summary>
public sealed class ReviewFileSettings
{
    public const string SectionName = "Review:Files";

    /// <summary>Per class: its globs and whether the diff window summarises it. A class left out keeps its defaults.</summary>
    public Dictionary<string, ReviewFileClassSettings> Classes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ReviewFileClassSettings
{
    /// <summary>
    /// Replaces the class's default globs when set. Null keeps the defaults; configuration binds an empty list as null, so
    /// a class cannot be emptied this way; to take files out of a class, list them under <c>Production</c>, whose globs
    /// (none by default) win over every other class.
    /// Globs match the repo-relative path with <c>/</c> separators, case-sensitively, and support <c>*</c> and <c>**</c>.
    /// </summary>
    public string[]? Globs { get; set; }

    /// <summary>Globs added to the class's globs (the defaults, or <see cref="Globs"/> when set).</summary>
    public string[]? ExtraGlobs { get; set; }

    /// <summary>
    /// Whether a diff window that does not fit its budget shows this class's files as a count only. Null keeps the
    /// default: snapshot and generated files are summarised, every other class is shown. Production cannot be summarised.
    /// </summary>
    public bool? Summarise { get; set; }

    /// <summary>
    /// GitHub #331: how a summarised class goes into the reviewer packs. <c>summary</c> (the default): one count line, whether or not the
    /// whole diff fits the pack budget, so raising <c>PackDiffTokenBudget</c> gives production, test and config files more room and not the
    /// snapshots. <c>whole</c>: its files go whole into the shared prefix when the whole diff fits, and are counted when it does not (as
    /// before #331). Only for a summarised class; the decision window and the deck are not affected.
    /// </summary>
    public string? InPack { get; set; }
}
