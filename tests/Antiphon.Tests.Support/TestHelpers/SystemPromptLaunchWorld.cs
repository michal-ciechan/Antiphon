using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.Application;

/// <summary>
/// The bridge queue harness with a ClaudeCode definition and adapters that register themselves, so that a launch runs the real
/// chain without a process. The system prompt tests and the standing session tests start from it.
/// </summary>
internal static class SystemPromptLaunchWorld
{
    internal static RegisteringAdapterFactory Factory(BridgeQueueHarness h) =>
        (RegisteringAdapterFactory)h.Provider.GetRequiredService<IAgentProtocolAdapterFactory>();

    internal static async Task<BridgeQueueHarness> CreateHarnessAsync(bool alwaysOn, BridgeQueueHarness.HarnessOptions? options = null)
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync((options ?? new()) with
        {
            AlwaysOn = alwaysOn,
            ConfigureServices = services =>
            {
                options?.ConfigureServices?.Invoke(services);
                // ClaudeCode-kind definition (cmd.exe stays the spawn-check target) so the
                // preamble/notes gate opens; a factory that hands out self-registering fakes so
                // the real launch chain runs end-to-end without processes.
                services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
                    new BridgeQueueHarness.OptionsMonitorStub<AgentRegistrySettings>(new AgentRegistrySettings
                    {
                        DefaultDefinition = "fake",
                        Definitions =
                        {
                            ["fake"] = new AgentDefinition
                            {
                                Kind = "ClaudeCode",
                                Exe = OperatingSystem.IsWindows()
                                    ? Path.Combine(Environment.SystemDirectory, "cmd.exe")
                                    : "/bin/sh",
                            },
                        },
                    }));
                services.AddSingleton<IAgentProtocolAdapterFactory>(sp =>
                    new RegisteringAdapterFactory(sp.GetRequiredService<AgentSessionRuntime>()));
            },
        });
        h.Runner.TranscriptPull = async (id, ct) =>
        {
            await using var db = h.CreateObserverContext();
            var generation = await db.AgentSessions.Where(s => s.Id == id).Select(s => s.StartedAt).SingleAsync(ct);
            return new SessionRunnerTranscriptDto(id, [], 0, AcceptedStartedAt: generation,
                Readiness: new("Ready", "launch-fixture-binding", 0, 0));
        };
        return h;
    }

    internal static async Task SetPreambleAsync(BridgeQueueHarness h, string template)
    {
        await using var db = h.CreateObserverContext();
        await db.Agents.Where(a => a.Id == h.AgentId)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.SystemPromptAppend, template));
    }

    internal static async Task<AgentDetailDto> StartAsync(
        BridgeQueueHarness h, bool fresh, string? prompt = null, bool remoteControl = false)
    {
        // Fresh scope per start: the harness scope's DbContext tracks stale agent state.
        using var scope = h.Provider.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<AgentControlService>();
        await control.StartAsync(
            h.AgentId,
            new StartAgentRequest(RemoteControl: remoteControl, Fresh: fresh, Prompt: prompt),
            CancellationToken.None);
        await h.Provider.GetRequiredService<AgentSessionLaunchQueue>()
            .WaitForIdleAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        // Re-read: the background launch may have updated the session/agent after StartAsync returned.
        var refresh = scope.ServiceProvider.GetRequiredService<AgentService>();
        return await refresh.GetByIdAsync(h.AgentId, CancellationToken.None);
    }

    internal sealed class RegisteringAdapterFactory(AgentSessionRuntime runtime) : IAgentProtocolAdapterFactory
    {
        public List<FakeAgentProtocolAdapter> Created { get; } = [];

        /// <summary>Applied to the next created adapter (one action per adapter, FIFO).</summary>
        public Queue<Action<FakeAgentProtocolAdapter>> ConfigureNext { get; } = new();

        public IAgentProtocolAdapter Create(AgentKind kind)
        {
            var adapter = new FakeAgentProtocolAdapter { RegisterOnStart = runtime }.WithClaudeDialogObservation();
            // Model the whole round trip, as the harness does for its own adapter: a real Claude
            // records the submitted bootstrap in its JSONL (stamped) and the tailer turns it into
            // the UserPrompt row the delivery is confirmed against. Without it the bootstrap's
            // delivery has no record, waits out the confirm deadline, and takes the screen-only
            // fallback — which CARD-0180 S3 records as a DeliveryUnverified incident, failing
            // every "leaves no incident" assertion in this suite (CARD-0201).
            adapter.OnSubmitted = async submitted =>
            {
                if (adapter.StartedSessionId is not Guid sessionId)
                    return;
                await BridgeQueueHarness.InsertEntryAsync(
                    sessionId, TranscriptKinds.UserPrompt, submitted, timestamp: DateTime.UtcNow);
                await BridgeQueueHarness.InsertEntryAsync(sessionId, TranscriptKinds.TurnEnd, stopReason: "end_turn");
            };
            if (ConfigureNext.Count > 0)
                ConfigureNext.Dequeue()(adapter);
            Created.Add(adapter);
            return adapter;
        }
    }
}
