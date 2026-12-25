using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #159: the stored LLM credential tables and the run's <c>StartedBy</c> column exist after the migration, an envelope-encrypted
/// record and its audit events round-trip through the store, the value is never stored in the clear, a run's use is audited once
/// without saving the caller's other changes, and the usage under a credential is its node executions'. Fake values only.
/// </summary>
[Category("Integration")]
public sealed class ReviewStoredCredentialSchemaTests
{
    private const string FakeValue = "fake-stored-llm-key-for-schema-0159";

    [Test]
    public async Task Migrated_stored_credential_tables_round_trip_an_encrypted_record_its_audit_and_usage()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261206210000_AddReviewStoredCredentials");

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema()
              AND (table_name IN ('ReviewStoredCredentials', 'ReviewStoredCredentialEvents') OR (table_name = 'ReviewRuns' AND column_name = 'StartedBy'))
            """).ToListAsync();
        columns.ShouldContain("ReviewStoredCredentials:Ciphertext:bytea:NO");
        columns.ShouldContain("ReviewStoredCredentials:WrappedDataKey:character varying:NO");
        columns.ShouldContain("ReviewStoredCredentials:AllowedRepos:ARRAY:NO");
        columns.ShouldContain("ReviewStoredCredentials:ExpiresAt:timestamp with time zone:YES");
        columns.ShouldContain("ReviewStoredCredentials:SpendCapUsd:numeric:YES");
        columns.ShouldContain("ReviewStoredCredentialEvents:RunId:uuid:YES");
        columns.ShouldContain("ReviewRuns:StartedBy:character varying:YES");
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename LIKE 'ReviewStoredCredential%'
            """).ToListAsync();
        indexes.ShouldContain("IX_ReviewStoredCredentials_OwnerKind_Owner");
        indexes.ShouldContain("IX_ReviewStoredCredentialEvents_CredentialId_RunId_Action");

        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var dataKey = ReviewCredentialEnvelope.NewDataKey();
        var credential = new ReviewStoredCredential
        {
            Id = Guid.NewGuid(), Name = "alice-anthropic", OwnerKind = ReviewStoredCredential.UserOwner, Owner = "alice", Provider = "anthropic",
            AllowedRepos = ["acme/*"], AllowedProviders = ["litellm-chat"], AllowedBaseUrls = ["https://llm.example"], ExpiresAt = now.AddDays(30),
            SpendCapUsd = 12.5m, SpendCapDays = 7, OwnerRunsOnly = true, WrappedDataKey = "test-wrapped", KeyWrapper = "file",
            Last4 = FakeValue[^4..], Sha256Prefix = "abcd1234", CreatedBy = "alice", CreatedAt = now, UpdatedAt = now,
        };
        credential.Ciphertext = ReviewCredentialEnvelope.Seal(dataKey, credential.Id, credential.OwnerKind, credential.Owner, FakeValue);
        var store = new ReviewStoredCredentialStore(db);
        store.Add(credential);
        store.AddEvent(new ReviewStoredCredentialEvent
        {
            Id = Guid.NewGuid(), CredentialId = credential.Id, Action = ReviewStoredCredentialActions.Created, Actor = "alice", Detail = "fingerprint", CreatedAt = now,
        });
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), CreatedAt = now }, StartedAt = now, UpdatedAt = now,
            CredentialProfile = credential.ProfileName, StartedBy = "alice",
        };
        db.ReviewRuns.Add(run);
        db.Set<ReviewNodeExecution>().AddRange(
            Execution(run.Id, credential.ProfileName, 0.25m, now),
            Execution(run.Id, credential.ProfileName, 0.50m, now.AddDays(-10)),
            Execution(run.Id, null, 9m, now));
        await store.SaveAsync(CancellationToken.None);
        db.ChangeTracker.Clear();

        var stored = (await store.FindAsync(credential.Id, tracked: false, CancellationToken.None)).ShouldNotBeNull();
        stored.AllowedRepos.ShouldBe(["acme/*"]);
        stored.SpendCapUsd.ShouldBe(12.5m);
        stored.OwnerRunsOnly.ShouldBeTrue();
        Encoding.UTF8.GetString(stored.Ciphertext).ShouldNotContain(FakeValue);
        ReviewCredentialEnvelope.Open(dataKey, stored.Id, stored.OwnerKind, stored.Owner, stored.Ciphertext).ShouldBe(FakeValue);
        (await db.ReviewRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id)).StartedBy.ShouldBe("alice");

        // A run's use is audited once, and the caller's other tracked changes are not saved by it.
        var pending = new ReviewStoredCredentialEvent { Id = Guid.NewGuid(), CredentialId = credential.Id, Action = "pending", Actor = "x", CreatedAt = now };
        db.ReviewStoredCredentialEvents.Add(pending);
        await store.RecordUseAsync(credential.Id, run.Id, "alice", now.AddMinutes(1), CancellationToken.None);
        await store.RecordUseAsync(credential.Id, run.Id, "alice", now.AddMinutes(2), CancellationToken.None);
        db.Entry(pending).State.ShouldBe(EntityState.Added, "the step's unit of work is left alone");
        db.ChangeTracker.Clear();
        var events = await store.EventsAsync(credential.Id, 10, CancellationToken.None);
        events.Select(e => e.Action).ShouldBe([ReviewStoredCredentialActions.Used, ReviewStoredCredentialActions.Created], ignoreOrder: true);
        events.Single(e => e.Action == ReviewStoredCredentialActions.Used).RunId.ShouldBe(run.Id);
        (await store.FindAsync(credential.Id, tracked: false, CancellationToken.None))!.LastUsedAt.ShouldBe(now.AddMinutes(2));

        var usage = await store.UsageAsync([credential.ProfileName], CancellationToken.None);
        usage[credential.ProfileName].ShouldBe(new ReviewStoredCredentialUsage(0.75m, 2, 20, 10));
        (await store.SpentAsync(credential.ProfileName, 7, now, CancellationToken.None)).ShouldBe(0.25m);
    }

    private static ReviewNodeExecution Execution(Guid runId, string? profile, decimal cost, DateTime at) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, NodeId = "reviewer", Iteration = 1, Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Succeeded,
        CostBasis = "actual", CostUsd = cost, InputTokens = 10, OutputTokens = 5, StartedAt = at, CompletedAt = at, CredentialProfile = profile,
    };
}
