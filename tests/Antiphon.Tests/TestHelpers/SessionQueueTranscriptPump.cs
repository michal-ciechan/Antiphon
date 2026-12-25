using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Tests.TestHelpers;

internal static class SessionQueueTranscriptPump
{
    public static async Task RunAsync(string path, Guid sessionId, CancellationToken ct,
        Func<Task>? beforeRead = null, Func<Task>? beforeSave = null,
        Task? hold = null, string? connectionString = null)
    {
        var consumed = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                string[] lines;
                try
                {
                    if (beforeRead is not null) await beforeRead();
                    if (hold is not null) await hold;
                    lines = await LiveFixtureText.ReadCompleteLinesWithRetryAsync(path, Timeout.InfiniteTimeSpan, ct);
                }
                catch (IOException error) when (error is FileNotFoundException || LiveFixtureText.IsTransientReadError(error))
                {
                    lines = [];
                }

                for (var i = consumed; i < lines.Length; i++)
                {
                    var parts = Antiphon.SessionRunner.TranscriptNormalizer.Normalize(lines[i]);
                    await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connectionString));
                    var sequence = await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId)
                        .Select(t => (long?)t.Sequence).MaxAsync(CancellationToken.None) ?? 0;
                    // A normalizer line can contain several parts sharing a UUID.
                    // Commit them together and consult durable UUIDs on every restart.
                    var uuids = parts.Select(p => p.Uuid).Where(u => !string.IsNullOrEmpty(u)).ToArray();
                    var persisted = await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId
                            && uuids.Contains(t.Uuid)).Select(t => t.Uuid).ToListAsync(CancellationToken.None);
                    foreach (var part in parts)
                    {
                        if (part.Uuid is { Length: > 0 } && persisted.Contains(part.Uuid))
                            continue;
                        db.TranscriptEntries.Add(new TranscriptEntry
                        {
                            Id = Guid.NewGuid(),
                            AgentSessionId = sessionId,
                            Sequence = ++sequence,
                            Kind = part.Kind,
                            Uuid = part.Uuid,
                            Role = part.Role,
                            Text = part.Text,
                            StopReason = part.StopReason,
                            Timestamp = part.Timestamp?.UtcDateTime,
                            CreatedAt = DateTime.UtcNow,
                        });
                    }

                    try
                    {
                        if (beforeSave is not null) await beforeSave();
                        await db.SaveChangesAsync(CancellationToken.None);
                    }
                    catch (Exception error) when (error is IOException or DbUpdateException)
                    {
                        break; // Retry this line with a fresh context on the next pass.
                    }
                    consumed = i + 1;
                }

                await Task.Delay(100, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public static async Task<List<string>> DestinationUserPromptsAsync(Guid sessionId, long afterSequence)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        return await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId
                && t.Sequence > afterSequence
                && t.Kind == Antiphon.SessionRunner.Contracts.TranscriptKinds.UserPrompt)
            .OrderBy(t => t.Sequence)
            .Select(t => t.Text ?? "")
            .ToListAsync();
    }

    public static async Task<long> MaxSequenceAsync(Guid sessionId)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        return await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId)
            .Select(t => (long?)t.Sequence).MaxAsync() ?? 0;
    }

    public static async Task<List<string>> FileUserPromptsAsync(string transcriptPath, CancellationToken ct = default)
    {
        string[] lines;
        try
        {
            lines = await LiveFixtureText.ReadCompleteLinesWithRetryAsync(transcriptPath, cancellationToken: ct);
        }
        catch (FileNotFoundException)
        {
            return [];
        }

        var prompts = new List<string>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            foreach (var part in Antiphon.SessionRunner.TranscriptNormalizer.Normalize(line))
                if (part.Kind == Antiphon.SessionRunner.Contracts.TranscriptKinds.UserPrompt)
                    prompts.Add(part.Text ?? "");
        }
        return prompts;
    }
}
