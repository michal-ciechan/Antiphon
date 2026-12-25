using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

public sealed class RunnerContractMapper
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public RunnerLaunchRequest ToLaunchRequest(Guid sessionId, AgentLaunchSpec spec) =>
        new(
            sessionId,
            spec.Exe,
            spec.Args,
            spec.Env,
            spec.Cwd,
            spec.Cols,
            spec.Rows,
            spec.MemoryLimitMb,
            TranscriptEnabled: SessionRunnerHttpClient.TranscriptEnabledFor(spec.Kind),
            TranscriptFormat: SessionRunnerHttpClient.TranscriptFormatFor(spec.Kind),
            Backend: SessionRunnerHttpClient.BackendWire(spec.Backend),
            Herdr: spec.Herdr,
            GrokRulesPayload: spec.GrokRulesPayload,
            CommandLineBudgetChars: spec.CommandLineBudgetChars,
            VerificationBinding: spec.VerificationBinding,
            AcceptedStartedAt: spec.AcceptedStartedAt,
            RequiredPlatform: spec.RequiredPlatform,
            TaskLaunch: spec.TaskLaunch);

    public SessionRunnerSessionDto Map(RunnerSessionDto dto) =>
        new(
            dto.SessionId,
            dto.Pid,
            dto.StartedAt,
            dto.Status,
            dto.ExitCode,
            MapExitReason(dto.ExitReason),
            dto.LastSequence,
            dto.HostPid,
            dto.Adopted,
            dto.AgentStatus,
            dto.AgentStatusSinceUtc,
            dto.TranscriptBound,
            dto.TranscriptBindHow,
            dto.TranscriptUnboundReason,
            dto.Backend,
            dto.Pending,
            dto.HerdrVerifiedAtUtc,
            dto.HerdrOrigin,
            dto.GrokRulesReceipt,
            dto.AcceptedStartedAt,
            dto.LabelObservation is { Version: 1, Intent.Version: 1 } observation ? observation : null,
            dto.VerificationBinding, dto.ExitSignal, dto.ExitStopIntent, dto.TaskConversations,
            dto.PermissionBypassLaunch);

    public SessionRunnerTranscriptDto MapTranscript(RunnerTranscriptDto transcript) =>
        new(transcript.SessionId, transcript.Entries.Select(MapTranscript).ToList(), transcript.LastSequence,
            transcript.TerminalComplete, transcript.AcceptedStartedAt,
            transcript.Readiness is { } readiness
                ? new SessionRunnerTranscriptReadiness(readiness.Status, readiness.BindingId,
                    readiness.ParsedThrough, readiness.ObservedLength, readiness.Reason) : null,
            CodexTokenCountAt: MapCodexTokenCount(transcript.CodexTokenCountAt));

    /// <summary>
    /// Codex <c>token_count</c> time as a UTC PostgreSQL timestamp. Null stays null:
    /// a runner that omits the field is reporting an unknown heartbeat, not a cleared one.
    /// </summary>
    public static DateTime? MapCodexTokenCount(DateTimeOffset? at) =>
        at is { } value ? SessionGeneration.Normalize(value.UtcDateTime) : null;

    public static SessionRunnerTranscriptEvent MapTranscript(RunnerTranscriptEvent e) =>
        new(
            e.SessionId, e.Sequence, e.Kind, e.Uuid, e.ParentUuid, e.Timestamp, e.Role, e.Text,
            e.ToolName, e.ToolInput, e.ToolUseId, e.ToolIsError, e.StopReason, e.ApiCallId,
            e.InputTokens, e.OutputTokens, e.CacheReadTokens, e.CacheCreationTokens,
            e.IsApiError, e.ApiErrorClass, e.ApiErrorStatus, e.Model, e.ModelCalls,
            e.ApiErrorTimeZoneId);

    public static AgentExitReason MapExitReason(string reason) =>
        Enum.TryParse<AgentExitReason>(reason, ignoreCase: true, out var parsed)
            ? parsed
            : AgentExitReason.Unknown;

    public static SessionRunnerEvent? ParseEvent(string eventName, string json)
    {
        if (eventName == SessionRunnerEventNames.SessionOutput)
        {
            var output = JsonSerializer.Deserialize<RunnerOutputEvent>(json, Json);
            return output is null
                ? null
                : new SessionRunnerEvent(
                    eventName, output.SessionId,
                    Output: new SessionRunnerOutputEvent(output.SessionId, output.Sequence, output.Text));
        }

        if (eventName == SessionRunnerEventNames.SessionExited)
        {
            var exited = JsonSerializer.Deserialize<RunnerSessionExitedEvent>(json, Json);
            return exited is null
                ? null
                : new SessionRunnerEvent(
                    eventName, exited.SessionId,
                    Exited: new SessionRunnerExitedEvent(
                        exited.SessionId, exited.ExitCode, MapExitReason(exited.ExitReason),
                        exited.LastSequence, exited.AcceptedStartedAt, exited.ExitSignal, exited.ExitStopIntent));
        }

        if (eventName == SessionRunnerEventNames.SessionAdopted)
        {
            var adopted = JsonSerializer.Deserialize<RunnerSessionAdoptedEvent>(json, Json);
            return adopted is null
                ? null
                : new SessionRunnerEvent(
                    eventName, adopted.SessionId,
                    Adopted: new SessionRunnerAdoptedEvent(
                        adopted.SessionId, adopted.Pid, adopted.LastSequence, adopted.AcceptedStartedAt));
        }

        if (eventName == SessionRunnerEventNames.SessionStarted)
        {
            var started = JsonSerializer.Deserialize<RunnerSessionStartedEvent>(json, Json);
            return started is null ? null : new SessionRunnerEvent(eventName, started.SessionId);
        }

        if (eventName == SessionRunnerEventNames.SessionTranscript)
        {
            var entry = JsonSerializer.Deserialize<RunnerTranscriptEvent>(json, Json);
            return entry is null
                ? null
                : new SessionRunnerEvent(eventName, entry.SessionId, Transcript: MapTranscript(entry));
        }

        if (eventName == SessionRunnerEventNames.SessionTranscriptFault)
        {
            var fault = JsonSerializer.Deserialize<RunnerTranscriptFaultEvent>(json, Json);
            return fault is null
                ? null
                : new SessionRunnerEvent(
                    eventName, fault.SessionId,
                    TranscriptFault: new SessionRunnerTranscriptFaultEvent(
                        fault.SessionId, fault.Kind, fault.Detail, fault.CandidatePath,
                        fault.UnboundSeconds, fault.Repeat));
        }

        if (eventName == SessionRunnerEventNames.SessionTranscriptBound)
        {
            var bound = JsonSerializer.Deserialize<RunnerTranscriptBoundEvent>(json, Json);
            return bound is null
                ? null
                : new SessionRunnerEvent(
                    eventName, bound.SessionId,
                    TranscriptBound: new SessionRunnerTranscriptBoundEvent(
                        bound.SessionId, bound.TranscriptPath, bound.How));
        }

        return null;
    }
}
