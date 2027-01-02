using TUnit.Core.Interfaces;

namespace Antiphon.Tests.TestHelpers;

// Each evaluation owns its repository, canary and child environment. The real checkout is
// read only and its audit is shared through Lazy<Task<ToolRun>>. Bound the MSBuild children
// separately so other process tests can still run while the evaluators are busy.
internal sealed class LandGraphEvaluationLimit : IParallelLimit
{
    public int Limit => 2;
}
