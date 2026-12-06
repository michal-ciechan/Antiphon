using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.HostLoad;

public sealed record HostLoadIngestBatch(string RunnerId, string? After, HostLoadHistoryPage Page);
public sealed record HostLoadIngestReceipt(int Inserted, int Duplicates, string? CommittedCursor);

/// <summary>One bounded transaction commits K, loss ranges and the cursor. Derived progress is separate.</summary>
public sealed class HostLoadIngestService(IHostLoadIngestStore store, IUnitOfWork unitOfWork, IAdvisoryLocks locks, IOptions<HostLoadHistorySettings> options,
    HostLoadCounterCache counters, TimeProvider time, HostLoadRunnerKeys? keys = null, HostIoWaitAttentionState? ioWaitAttention = null)
{
    private readonly HostLoadRunnerKeys _keys = keys ?? new HostLoadRunnerKeys(
        options, Options.Create(new PhoneHomeRunnerSettings { Enabled = false }));

    public async Task<HostLoadIngestReceipt> IngestAsync(HostLoadIngestBatch batch, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        Validate(batch, _keys);
        var runnerId = _keys.Canonical(batch.RunnerId);
        var unique = new Dictionary<(Guid Store, Guid Boot, long Seq), (HostLoadSample Sample, string Payload, string Hash)>();
        foreach (var sample in batch.Page.Samples)
        {
            var payload = CanonicalPayload(sample); var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
            var key = (sample.Source.RunnerStoreId, sample.Source.BootId, sample.Source.Sequence);
            if (unique.TryGetValue(key, out var seen) && seen.Hash != hash) throw Conflict();
            unique[key] = (sample, payload, hash);
        }
        await using var transaction = await unitOfWork.BeginAsync(token, joinExisting: false);
        await locks.AcquireAsync("host-load:" + runnerId, token);
        var cursor = await store.FindCursorAsync(runnerId, token);
        if (cursor is not null && cursor.RunnerStoreId != batch.Page.Source.RunnerStoreId) throw Conflict();
        var existing = await store.FindIdentitiesAsync(unique.Keys, token);
        var byKey = existing.ToDictionary(i => (i.RunnerStoreId, i.BootId, i.Sequence));
        var inserted = 0; var duplicates = 0;
        List<(HostLoadBinding Binding, HostLoadSample Sample)>? ioWaitCandidates = null;
        foreach (var (key, value) in unique)
        {
            if (byKey.TryGetValue(key, out var previous))
            { if (previous.PayloadHash != value.Hash) throw Conflict(); duplicates++; continue; }
            // A stale optimistic page cannot advance a recipient that has committed another frontier.
            if (cursor?.Cursor != batch.After) throw new ConflictException("History page is no longer at the committed frontier.", "host_load_frontier_changed");
            var binding = Binding(runnerId, value.Sample);
            var isPrimary = binding is { Primary: true } && IsSolePrimary(binding, value.Sample.SampledAt);
            store.AddIdentity(new() { RunnerStoreId = key.Store, BootId = key.Boot, Sequence = key.Seq,
                PayloadHash = value.Hash, IngestedAt = time.GetUtcNow() });
            store.AddSample(new() { RunnerStoreId = key.Store, BootId = key.Boot, Sequence = key.Seq,
                RunnerId = runnerId, SampledAt = value.Sample.SampledAt, IngestedAt = time.GetUtcNow(),
                PhysicalHostKey = binding?.PhysicalHostKey, SourceEpoch = binding?.SourceEpoch,
                IsPrimary = isPrimary,
                PayloadJson = value.Payload, CountersJson = JsonSerializer.Serialize(counters.Nearest(runnerId, value.Sample.SampledAt), PhoneHomeFraming.Json) });
            // An overlap at sample time cannot be resolved retroactively by a delayed commit.
            if (isPrimary && ioWaitAttention?.TracksHost(binding!.PhysicalHostKey) == true
                && IsSoleIoWaitPrimary(binding!, value.Sample.SampledAt) && value.Sample.MetricScope == "host")
                (ioWaitCandidates ??= []).Add((binding!, value.Sample));
            inserted++;
        }
        if (cursor is null)
        {
            cursor = new() { RunnerId = runnerId, RunnerStoreId = batch.Page.Source.RunnerStoreId };
            store.AddCursor(cursor);
        }
        if (cursor.Cursor == batch.After)
        {
            cursor.Cursor = batch.Page.NextCursor ?? cursor.Cursor;
            cursor.GapsJson = JsonSerializer.Serialize(batch.Page.Gaps, PhoneHomeFraming.Json);
            cursor.Complete = batch.Page.Complete; cursor.CommittedAt = time.GetUtcNow();
        }
        await unitOfWork.SaveAsync(token);
        await transaction.CommitAsync(token);
        if (ioWaitCandidates is not null)
            PublishIoWait(runnerId, ioWaitCandidates);
        return new(inserted, duplicates, cursor.Cursor);
    }

    private void PublishIoWait(string runnerId, List<(HostLoadBinding Binding, HostLoadSample Sample)> candidates)
    {
        var now = time.GetUtcNow();
        foreach (var (binding, sample) in candidates.OrderBy(candidate => candidate.Sample.SampledAt)
            .ThenBy(candidate => candidate.Sample.Source.RunnerStoreId)
            .ThenBy(candidate => candidate.Sample.Source.BootId)
            .ThenBy(candidate => candidate.Sample.Source.Sequence))
        {
            if (IsSoleIoWaitPrimary(binding, now))
                ioWaitAttention!.ObserveCommitted(binding.PhysicalHostKey, runnerId, sample, now);
        }
    }

    private bool IsSoleIoWaitPrimary(HostLoadBinding binding, DateTimeOffset at) =>
        IsEffective(binding, at)
        && options.Value.Bindings.Count(b => b.Primary && b.PhysicalHostKey == binding.PhysicalHostKey && IsEffective(b, at)) == 1;

    private HostLoadBinding? Binding(string runnerId, HostLoadSample sample)
    {
        var matches = options.Value.Bindings.Where(b => _keys.Canonical(b.RunnerId) == runnerId
            && IsEffective(b, sample.SampledAt)
            && b.PhysicalHostKey == sample.PhysicalHostKey && b.Revision == sample.BindingRevision
            && b.SourceEpoch == sample.SourceEpoch).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
    private bool IsSolePrimary(HostLoadBinding binding, DateTimeOffset at) => options.Value.Bindings.Count(b => b.Primary
        && b.PhysicalHostKey == binding.PhysicalHostKey && b.SourceEpoch == binding.SourceEpoch && IsEffective(b, at)) == 1;

    private static bool IsEffective(HostLoadBinding binding, DateTimeOffset at) =>
        at >= binding.From && (binding.To is null || at < binding.To);

    public static void Validate(HostLoadIngestBatch batch, HostLoadRunnerKeys? keys = null)
    {
        var fold = keys ?? HostLoadRunnerKeys.Default;
        var page = batch.Page;
        if (page.SchemaVersion != 1 || page.Source.RunnerStoreId == Guid.Empty || page.Samples.Count > 120
            || JsonSerializer.SerializeToUtf8Bytes(page, PhoneHomeFraming.Json).Length > 1048576)
            throw new ValidationException("history", "Invalid history schema or batch bounds.");
        foreach (var sample in page.Samples)
        {
            if (sample.SchemaVersion != 1 || sample.Source.RunnerStoreId != page.Source.RunnerStoreId || sample.Source.BootId == Guid.Empty
                || sample.Source.Sequence <= 0 || sample.IntervalSeconds != 5 || sample.SampledAt.Offset != TimeSpan.Zero
                || fold.Canonical(sample.Source.RunnerId) != fold.Canonical(batch.RunnerId)
                || sample.CpuPercent is < 0 or > 100 || sample.Processes.Any(p => p.Name is not ("runner" or "session" or "pty-host"))
                || sample.TopConsumers.Count > HostConsumerRules.MaxCount
                || sample.TopConsumers.Any(row => !HostConsumerRules.IsPublishable(row)))
                throw new ValidationException("history", "Invalid host sample.");
        }
        if (page.Gaps.Any(g => g.RunnerStoreId != page.Source.RunnerStoreId || g.FromSequence <= 0 || g.ToSequence < g.FromSequence))
            throw new ValidationException("history", "Invalid loss range.");
    }
    private static ConflictException Conflict() => new("Host load identity has conflicting content.", "host_load_identity_conflict");
    private static string CanonicalPayload(HostLoadSample sample)
    {
        var element = JsonSerializer.SerializeToElement(sample, PhoneHomeFraming.Json);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteCanonical(writer, element, omitEmptyTopConsumers: true);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// CARD-1884. An absent or empty root <c>topConsumers</c> is left out of the hash so a sample stored
    /// before the field existed replays as the same identity. Nested objects keep every field. A non-empty list stays.
    /// </summary>
    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element, bool omitEmptyTopConsumers)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (omitEmptyTopConsumers && property.NameEquals("topConsumers"u8) && IsEmptyTopConsumers(property.Value))
                    continue;
                writer.WritePropertyName(property.Name);
                WriteCanonical(writer, property.Value, omitEmptyTopConsumers: false);
            }

            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in element.EnumerateArray())
                WriteCanonical(writer, item, omitEmptyTopConsumers: false);
            writer.WriteEndArray();
        }
        else
        {
            element.WriteTo(writer);
        }
    }

    private static bool IsEmptyTopConsumers(JsonElement value) =>
        value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
        || (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0);
}
