namespace Antiphon.Server.Application.Settings;

/// <summary>Settings for project-list projections that otherwise inspect the local filesystem.</summary>
public sealed class ProjectsSettings
{
    public const string SectionName = "Projects";

    public int ReadinessCacheSeconds { get; set; } = 60;

    /// <summary>CARD-2928: the project list serves a project's card-file warnings as they are while younger than this.</summary>
    public int CardFileWarningFreshSeconds { get; set; } = 30;

    /// <summary>
    /// CARD-2928: the oldest card-file warnings the project list serves while one background check replaces them. Older, or never
    /// worked out, the list works them out while it waits. A project write drops the project's warnings at once.
    /// </summary>
    public int CardFileWarningMaxAgeSeconds { get; set; } = 600;
}
