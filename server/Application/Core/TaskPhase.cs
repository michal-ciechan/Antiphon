using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

#if RUNNER_TIMING
namespace Antiphon.SessionRunner.Timing;
#elif CHECKPOINT_TOOL
namespace Antiphon.Checkpoints;
#else
namespace Antiphon.Server.Application.Core;
#endif

// The checkpoint journal and the authenticated POST carry the same bytes. No ambient data,
// free-form diagnostics, command text, machine names or filesystem paths are part of the protocol.
internal sealed record TaskPhase(
    Guid TaskId, Guid? AttemptId, int? Attempt, string Producer, string? RunId,
    int Sequence, Guid EventId, string Phase, DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt, double? DurationSeconds, string Outcome,
    string? RowId = null, string? BuildId = null, Guid? LeaseId = null, string? SourceSha = null,
    string? ProjectKey = null, string? Cache = null, Guid? OperationId = null,
    string? Os = null, int? Runtime = null, double? AdmissionOnlySeconds = null,
    string Schema = TaskPhase.Version)
{
    internal const string Version = "antiphon-timing-phase-v1";
    internal const int MaxBytes = 65536;
    internal const int MaxRecords = 128;
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 8,
    };

    internal static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static bool Row(string? value) => value is { Length: <= 32 } && Regex.IsMatch(value, @"\ACP-[0-9]+(?:[a-z]|-[0-9]+)?\z");
    internal static bool Run(string? value) => value is { Length: <= 64 }
        && Regex.IsMatch(value, @"\A(?:CP-[0-9]+(?:[a-z]|-[0-9]+)?-)?[0-9]{8}-[0-9]{6}-[0-9a-f]{4}\z");
    internal static bool Hash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    // All readers use the same typed record, sequence, identity and terminal rules.
    // Only explicit staged recovery admits a prefix without its final marker.
    internal static TaskPhase[] ReadJournal(ReadOnlySpan<byte> bytes, bool staged, CancellationToken ct, Action<int>? recordRead = null)
    {
        if (bytes.Length is 0 or > MaxBytes) throw new InvalidDataException();
        var records = new List<TaskPhase>();
        var ids = new HashSet<Guid>();
        while (!bytes.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            int line = bytes.IndexOf((byte)'\n');
            if (line <= 0 || records.Count >= MaxRecords) throw new InvalidDataException();
            var item = JsonSerializer.Deserialize<TaskPhase>(bytes[..line], Json);
            bytes = bytes[(line + 1)..];
            if (item == null || !item.ValidCheckpoint() || item.Sequence != records.Count + 1
                || !ids.Add(item.EventId) || (item.Phase == "terminal" && !bytes.IsEmpty))
                throw new InvalidDataException();
            if (records.Count != 0)
            {
                var first = records[0];
                if ((first.TaskId, first.AttemptId, first.Attempt, first.Producer, first.RunId) !=
                    (item.TaskId, item.AttemptId, item.Attempt, item.Producer, item.RunId)) throw new InvalidDataException();
            }
            records.Add(item);
            recordRead?.Invoke(records.Count);
        }
        if (!staged && records[^1].Phase != "terminal") throw new InvalidDataException();
        return records.ToArray();
    }

    internal bool ValidCheckpoint() =>
        Schema == Version && Producer is "grouped" or "standalone" && Run(RunId)
        && EventId != Guid.Empty && TaskId != Guid.Empty && AttemptId is Guid id && id != Guid.Empty
        && Attempt is null or > 0 && OperationId is null
        && (RowId == null || Row(RowId)) && (BuildId == null || Hash(BuildId))
        && (SourceSha == null || SourceSha.Length is 40 or 64 && SourceSha.All(Uri.IsHexDigit))
        && (ProjectKey == null || Hash(ProjectKey)) && Os is "linux" or "windows" or "macos" or "unknown"
        && Runtime is > 0 and < 100
        && Phase is "scan" or "slot-wait" or "hold" or "preflight" or "build" or "verification"
            or "producer" or "test-host" or "startup" or "cases" or "teardown" or "cleanup" or "report"
            or "evidence" or "terminal" or "command"
        && Outcome is "ok" or "failed" or "refused" or "timeout" or "canceled" or "truncated" or "partial"
        && Cache is null or "cold" or "verified-warm" or "row-reuse" or "cold-fallback" or "unknown"
        && StartedAt != default && EndedAt != null && DurationSeconds is >= 0 and <= 604800
        && (AdmissionOnlySeconds == null || Phase == "terminal" && AdmissionOnlySeconds is >= 0 and <= 604800);
}
