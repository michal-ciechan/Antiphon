using Shouldly;
using TUnit.Core;

namespace Antiphon.Agents.Pty.Tests.Invariants;

[Category("Unit")]
[Category("RepositoryInvariant")]
public sealed class ProcessSpawnLimitInvariantTests
{
    [Test]
    public void Process_spawning_classes_carry_the_limiter()
    {
        Type[] types =
        [
            typeof(PtyAgentRunnerTests),
            typeof(PtyKillProcessTreeTests),
            typeof(FakeClaudeContractTests),
            typeof(FakeGrokContractTests),
            typeof(ClaudeSubmitContractTests),
            typeof(PtyInputChunkingTests),
            typeof(PtyLargeWriteTests),
            typeof(PtyBackendContractTests),
            typeof(C1022TypedInputTests),
            typeof(PtyBracketedPasteContractTests),
            typeof(ModernPtyDa1Tests),
            typeof(ClaudeVerifiedDeliveryTests),
            typeof(ClaudeInteractionTests),
            typeof(ClaudeHeadedTests),
            typeof(ClaudeHeadedLongTests),
            typeof(ClaudeDangerousTests),
            typeof(ClaudeComposerRenderCanaryTests),
            typeof(ClaudeComposerCaptureProbeTests),
            typeof(ClaudeCompactionCanaryTests),
            typeof(ClaudeAppendSystemPromptCanaryTests),
            typeof(PtyPasteMarkerExperiments),
            typeof(PtyInputLossExperiments),
            typeof(ClaudeSignalCanaryTests),
            typeof(GrokCanaryTests),
            typeof(GrokNativeSessionCanaryTests),
            typeof(GrokSubmitWhileWorkingCanaryTests),
            typeof(GrokQuestionPopupCanaryTests),
            typeof(ClaudePasteLossCanaryTests),
            typeof(FakeVsRealClipParityTests),
            typeof(ClaudeLocalCommandCanaryTests),
            typeof(ClaudeInterruptCanaryTests),
            typeof(ClaudeTrustPromptCanaryTests),
            typeof(OrchestratorWorkspaceLayoutCanaryTests),
            typeof(ClaudeSubmitConfirmCanaryTests),
            typeof(ClaudeOverlayCanaryTests),
            // Herdr/Codex extraction slice 2: the Codex canaries moved to Antiphon.Agents.Codex.Tests, whose
            // CodexProcessSpawnLimitTests holds them against that assembly's limiter.
            typeof(GrokUsageOverlayCanaryTests),
            typeof(ClaudeTuiModeTests),
            typeof(PtyStressTests),
            typeof(ClaudeDetectorsTests),
        ];

        foreach (var type in types)
        {
            Attribute.GetCustomAttribute(type, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>))
                .ShouldNotBeNull($"{type.Name} must carry [ParallelLimiter<ProcessSpawnLimit>]");
        }
    }
}
