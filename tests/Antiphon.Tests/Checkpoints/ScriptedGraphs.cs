using Antiphon.Checkpoints;

namespace Antiphon.Tests.Checkpoints;

// Moved out of CheckpointScriptedBuildFidelityTests.cs (group-110 round 16): the logic classes use it in
// Antiphon.Tests.Checkpoints and the fidelity contract checks it against msbuild in the contracts suite.
// The graph answers converted tests declare, shared with the fidelity contract that checks them against msbuild.
internal static class ScriptedGraphs
{
    // App/App.csproj imports App/References.props, which references ../Lib/Lib.csproj.
    public static ScriptedGraphEvaluator ImportedPropsReference(string root) =>
        new ScriptedGraphEvaluator().References(Path.Combine(root, "App", "App.csproj"), Path.Combine(root, "Lib", "Lib.csproj"));

    // CheckpointWarmBuildTests' seal fixture: App/Graph.props references App/Absent.csproj while the toggle file exists.
    public static ScriptedGraphEvaluator SealToggle(string root, string toggle) =>
        new ScriptedGraphEvaluator().Answer(Path.Combine(root, "App", "App.csproj"), _ =>
            new ProjectGraphEvaluation(File.Exists(toggle) ? [Path.Combine(root, "App", "Absent.csproj")] : [], null));
}
