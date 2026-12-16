using System.Reflection;

namespace Antiphon.Server.Application.Review.Cache;

/// <summary>
/// GitHub #294 follow-up: the build of the review engine (this assembly: the request builders, pack layout, prompt templates and
/// answer mapping) a run was made by, stamped on each run (<c>ReviewRun.EngineVersion</c>). It is the first 12 hex digits of the
/// assembly's module version id, which a deterministic build derives from its content, so it changes when the engine's code or
/// embedded templates change and not on a commit elsewhere (the project leaves the source revision out of its informational
/// version for that reason). An eval start's cache preview counts the steps of an earlier run made by another build as misses:
/// an engine upgrade changes the reviewer keys without the start changing anything.
/// </summary>
public static class ReviewEngineVersion
{
    public static string Current { get; } = Of(typeof(ReviewEngineVersion).Assembly);

    public static string Of(Assembly assembly) => assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];
}
