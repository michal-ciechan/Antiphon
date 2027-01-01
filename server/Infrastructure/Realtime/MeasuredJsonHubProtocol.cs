using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using Antiphon.Observability;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Realtime;

/// <summary>Measure outbound JSON invocation frames once, at serialization, before SignalR fan-out.</summary>
internal sealed class MeasuredJsonHubProtocol(IOptions<JsonHubProtocolOptions> options, IMeterFactory meters) : IHubProtocol
{
    private readonly JsonHubProtocol _json = new(options);
    private readonly Counter<long> _messages = meters.Create(OperationCosts.MeterName).CreateCounter<long>("antiphon.signalr.messages");
    private readonly Counter<long> _bytes = meters.Create(OperationCosts.MeterName).CreateCounter<long>("antiphon.signalr.bytes");

    public string Name => _json.Name;
    public int Version => _json.Version;
    public TransferFormat TransferFormat => _json.TransferFormat;
    public bool IsVersionSupported(int version) => _json.IsVersionSupported(version);

    public bool TryParseMessage(ref ReadOnlySequence<byte> input, IInvocationBinder binder,
        [NotNullWhen(true)] out HubMessage? message) => _json.TryParseMessage(ref input, binder, out message);

    public ReadOnlyMemory<byte> GetMessageBytes(HubMessage message)
    {
        var bytes = _json.GetMessageBytes(message);
        if (message is InvocationMessage call) Record(call.Target, bytes.Length);
        return bytes;
    }

    public void WriteMessage(HubMessage message, IBufferWriter<byte> output)
    {
        if (message is not InvocationMessage call)
        {
            _json.WriteMessage(message, output);
            return;
        }
        var writer = new CountingWriter(output);
        _json.WriteMessage(message, writer);
        Record(call.Target, writer.Bytes);
    }

    private void Record(string target, int length)
    {
        var name = target switch
        {
            "AgentActivityUpdate" or "AgentChanged" or "AgentPinnedInstructionsChanged" or "AgentPromptReceived"
                or "AgentQueueChanged" or "AgentTaskChanged" or "AgentTextDelta" or "AgentToolCall" or "AgentToolResult"
                or "AlertRaised" or "AuditEvent" or "BoardChanged" or "CardChanged" or "CascadeCompleted" or "CascadeTriggered"
                or "ChannelChanged" or "ChannelDelegated" or "ChannelMentionIgnored" or "ChannelMessage"
                or "DispatchConcurrencyChanged" or "ExternalChangeDetected" or "GateActioned" or "GateApproved"
                or "GateReady" or "GateRejected" or "HostStatsUpdated" or "OrchestratorTick" or "PullRequestBuildStatus"
                or "PullRequestFeedback" or "ReviewRunChanged" or "ReviewThreadChanged" or "RunAttemptChanged"
                or "RunAttemptStalled" or "RunnerDefaultsChanged" or "ScheduleChanged" or "SessionAdopted" or "SessionExited"
                or "SessionFinished" or "SessionQueueChanged" or "SessionQueueExpiry" or "SessionResumed" or "SessionStarted"
                or "SessionTranscript" or "StageCompleted" or "StageStarted" or "UserCommentAdded" or "UserPromptSent"
                or "WatchdogAutoResponded" or "WorkflowCompleted" or "WorkflowReloaded" or "WorkflowStatusChanged" => target,
            _ => "other"
        };
        var tag = new KeyValuePair<string, object?>("event", name);
        _messages.Add(1, tag);
        _bytes.Add(length, tag);
    }

    private sealed class CountingWriter(IBufferWriter<byte> inner) : IBufferWriter<byte>
    {
        public int Bytes { get; private set; }
        public void Advance(int count) { inner.Advance(count); Bytes += count; }
        public Memory<byte> GetMemory(int sizeHint) => inner.GetMemory(sizeHint);
        public Span<byte> GetSpan(int sizeHint) => inner.GetSpan(sizeHint);
    }
}
