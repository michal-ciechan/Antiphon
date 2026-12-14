namespace Antiphon.Checkpoints;

// Answers one project's direct ProjectReference items for the confined build's graph walk
// (BuildConfinement.Prepare). The walk calls it once per project, possibly from several threads at once,
// and must see the same answers as `dotnet msbuild <project> -getItem:ProjectReference` under the build's
// rewritten output properties. The tool's real implementation is BuildConfinement.MsBuildGraphEvaluator.
public interface IProjectGraphEvaluator
{
    ProjectGraphEvaluation Evaluate(ProjectGraphEvaluationRequest request, CancellationToken cancellationToken);
}

// OwnedOutput and ArtifactsPath are the build's rewritten absolute output folders; ForwardedProperties are the
// row's own `--property:` tokens, minus the isolation keys the confinement owns.
public sealed record ProjectGraphEvaluationRequest(
    string Project,
    string OwnedOutput,
    string ArtifactsPath,
    IReadOnlyList<string> ForwardedProperties,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string>? Environment);

// References are full project paths. A non-null Error refuses the build as graph-unevaluated with that detail.
public sealed record ProjectGraphEvaluation(IReadOnlyList<string> References, string? Error);
