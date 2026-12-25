namespace Antiphon.Checkpoints;

// Broker telemetry binds retained transitions to a broker boot and lease.
internal sealed record ProducerLeaseBinding(
    string Authority, string Generation, Guid LeaseId, string TaskId, string RunId, string BuildId, string AttemptId);

internal enum BrokerLeaseRole
{
    Unverified,
    GroupedProducer,
}

internal sealed record ProducerLeaseTransition(ProducerLeaseBinding Binding, string Kind, DateTimeOffset At)
{
    // Set only from authenticated broker grant telemetry. Journals and client labels are correlation data.
    internal BrokerLeaseRole AuthenticatedGrantRole { get; init; }
}

internal sealed record BrokerCoverage(string Status, string? Reason, double? HeldSeconds, ProducerLeaseBinding? Binding = null);
internal sealed record BuildObservationRead(IReadOnlyList<TimingEvent> Events, string? CoverageReason);

internal static class BuildObservationReplay
{
    internal static BrokerCoverage MeasureProducerHold(TimingEvent observation, ProducerLeaseBinding expected,
        IReadOnlyList<ProducerLeaseTransition>? history)
    {
        if (observation.BuildPhase is not { Version: "antiphon-timing-phase-v1", Invocation: "grouped-producer" } phase)
            return new("unknown", "producer-lease-required", null);
        if (IdentityMismatch(observation, phase, expected) is { } field)
            return new("unknown", "identity-mismatch:" + field, null);
        if (history is null)
            return new("unknown", "broker-telemetry-unreachable", null);
        if (!BindingIsWellFormed(expected))
            return new("unknown", "broker-binding-unverified", null);
        var paired = history.Where(item => item.Binding == expected).ToArray();
        if (paired.Length != 2)
            return new("unknown", paired.Length < 2 ? "broker-pair-missing" : "broker-pair-ambiguous", null);
        var grant = Array.Find(paired, item => item.Kind == "grant");
        var release = Array.Find(paired, item => item.Kind == "release");
        if (grant is null || release is null || release.At < grant.At)
            return new("unknown", "broker-pair-unverified", null);
        if (grant.AuthenticatedGrantRole != BrokerLeaseRole.GroupedProducer)
            return new("unknown", "producer-role-unverified", null);
        return new("known", null, (release.At - grant.At).TotalSeconds, expected);
    }

    private static bool BindingIsWellFormed(ProducerLeaseBinding binding) =>
        !string.IsNullOrWhiteSpace(binding.Authority) && !string.IsNullOrWhiteSpace(binding.Generation)
        && binding.LeaseId != Guid.Empty && Guid.TryParse(binding.TaskId, out var task) && task != Guid.Empty
        && Guid.TryParse(binding.AttemptId, out var attempt) && attempt != Guid.Empty
        && !string.IsNullOrWhiteSpace(binding.RunId) && !string.IsNullOrWhiteSpace(binding.BuildId);

    private static string? IdentityMismatch(TimingEvent observation, CheckpointBuildPhase phase, ProducerLeaseBinding binding)
    {
        if (binding.Authority != phase.BrokerAuthority)
            return "authority";
        if (!Guid.TryParse(phase.LeaseId, out var lease) || binding.LeaseId != lease)
            return "lease";
        if (binding.TaskId != phase.TaskId)
            return "task";
        if (binding.AttemptId != phase.AttemptId)
            return "attempt";
        if (binding.RunId != observation.RunId)
            return "run";
        if (binding.BuildId != phase.BuildId)
            return "build";
        return null;
    }

    internal const int TaskShardLimit = 16;
    private const int TaskByteLimit = TaskShardLimit * CheckpointBuildObservation.ByteLimit;
    private const int TaskEntryLimit = TaskShardLimit * (2 * CheckpointBuildObservation.EventLimit + 8);
    internal const string BatchFile = "batch.pending";

    internal static Task<FileStream> LockTaskAsync(string runDirectory, CancellationToken cancellationToken)
    {
        var root = TaskRoot(runDirectory);
        if (!ContainedCleanup.SafeAncestors(runDirectory))
            throw new TimingRootException("linked-observation-root");
        return TimingJournal.LockAsync(Path.Combine(root, ".build-observation.lock"), cancellationToken);
    }

    internal static async Task<BuildObservationRead> ReadAsync(string ownedRunDirectory, CancellationToken cancellationToken,
        TimeProvider? time = null)
    {
        var path = CheckpointBuildObservation.JournalRoot(ownedRunDirectory);
        if (!Directory.Exists(path))
            return new([], "observation-missing");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2), time ?? TimeProvider.System);
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            using var gate = await LockTaskAsync(ownedRunDirectory, budget.Token).ConfigureAwait(false);
            if (!WithinTaskBudget(ownedRunDirectory, 0, 0, budget.Token))
                return new([], "observation-read-bound-exceeded");
            var (read, failure) = await TimingJournal.Open(path, CheckpointBuildObservation.ByteLimit)
                .RecoverAndReadAsync(read: true, budget.Token, (newShards, peakBytes) =>
                    InventoryTask(ownedRunDirectory, 0, 0, budget.Token)?.CanRecover(newShards, peakBytes) == true)
                .ConfigureAwait(false);
            var events = read.Events.Where(item => item.BuildPhase is { Version: "antiphon-timing-phase-v1" }).ToArray();
            var issue = failure ?? read.Warnings.FirstOrDefault(warning => warning.StartsWith("observation-", StringComparison.Ordinal));
            if (issue is not null)
                return new(events, issue);
            if (read.CorruptLines.Count > 0 || read.TornTails > 0)
                return new(events, "observation-integrity");
            var marker = Path.Combine(path, BatchFile);
            if (File.Exists(marker))
                return new(events, "observation-batch-incomplete");
            if (read.Events.Any(item => item.UnavailableReason == "observation-truncated"))
                return new(events, "observation-truncated");
            return new(events, events.Length == 0 ? "observation-missing" : null);
        }
        catch (TimingReadBoundException)
        {
            return new([], "observation-read-bound-exceeded");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new([], "observation-replay-timeout");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimingRootException)
        {
            return new([], "observation-unreachable");
        }
    }

    // The results root owns the task's runs. Count the whole root, including
    // staged bytes and unacknowledged duplicates, under the same cross-process
    // lock used by observers and their replay readers.
    internal static bool WithinTaskBudget(string runDirectory, int additionalShards, int additionalBytes,
        CancellationToken cancellationToken) =>
        InventoryTask(runDirectory, additionalShards, additionalBytes, cancellationToken) is not null;

    private sealed record TaskInventory(int Shards, int RunShards, long Bytes)
    {
        internal bool CanRecover(int newShards, long peakBytes) =>
            Shards - Math.Max(1, RunShards) + Math.Max(1, RunShards + newShards) <= TaskShardLimit
            && Bytes + peakBytes <= TaskByteLimit;
    }

    private static TaskInventory? InventoryTask(string runDirectory, int additionalShards, int additionalBytes,
        CancellationToken cancellationToken)
    {
        runDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDirectory));
        var task = TaskRoot(runDirectory);
        var entries = 0;
        var shards = additionalShards;
        var currentRunShards = 0;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        long bytes = additionalBytes;
        foreach (var run in Directory.EnumerateFileSystemEntries(task))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++entries > TaskEntryLimit)
                return null;
            var runAttributes = File.GetAttributes(run);
            if (!runAttributes.HasFlag(FileAttributes.Directory) || runAttributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            var journal = CheckpointBuildObservation.JournalRoot(run);
            if (!Directory.Exists(journal))
                continue;
            var runShards = 0;
            var paths = new Stack<(string Path, int Depth)>();
            paths.Push((journal, 0));
            while (paths.TryPop(out var directory))
            {
                if (File.GetAttributes(directory.Path).HasFlag(FileAttributes.ReparsePoint))
                    return null;
                foreach (var path in Directory.EnumerateFileSystemEntries(directory.Path))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++entries > TaskEntryLimit)
                        return null;
                    FileAttributes attributes;
                    try { attributes = File.GetAttributes(path); }
                    catch (FileNotFoundException) { continue; }
                    if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        // Replay reports staged entries by name. Do not traverse them or count their targets.
                        if (directory.Depth == 1 && Path.GetFileName(directory.Path) == "spool"
                            && (path.EndsWith(".json", StringComparison.Ordinal) || path.EndsWith(".tmp", StringComparison.Ordinal)))
                            continue;
                        return null;
                    }
                    if (attributes.HasFlag(FileAttributes.Directory))
                    {
                        if (directory.Depth >= 4)
                            return null;
                        paths.Push((path, directory.Depth + 1));
                        continue;
                    }
                    if (Path.GetFileName(path) == "events.jsonl")
                        runShards++;
                    bytes += new FileInfo(path).Length;
                    if (bytes > TaskByteLimit)
                        return null;
                }
            }
            shards += Math.Max(1, runShards);
            if (shards > TaskShardLimit)
                return null;
            if (string.Equals(run, runDirectory, pathComparison))
                currentRunShards = runShards;
        }
        return new(shards, currentRunShards, bytes);
    }

    private static string TaskRoot(string runDirectory) =>
        Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDirectory)))!;

    internal static BuildAvailabilityResult Classify(TimingEvent observation, ObservedBuild producer, BuildAvailabilityRequest request,
        BrokerCoverage broker, BuildCustodyEvidence? custody)
    {
        if (observation.BuildPhase is { Version: "antiphon-timing-phase-v1", Invocation: not "grouped-producer" })
            return new("ineligible", "producer-lease-required");
        if (broker.Status != "known")
            return new("unknown", broker.Reason);
        if (broker.Binding is not { } binding || !BindingIsWellFormed(binding)
            || broker.HeldSeconds is not double held || !double.IsFinite(held) || held < 0
            || observation.BuildPhase is not { Version: "antiphon-timing-phase-v1" } phase
            || IdentityMismatch(observation, phase, binding) is not null
            || producer.TaskId != phase.TaskId || producer.BuildId != phase.BuildId)
            return new("unknown", "broker-binding-unverified");
        return BuildAvailability.Classify(request, producer with { LeaseVerified = true }, custody);
    }
}
