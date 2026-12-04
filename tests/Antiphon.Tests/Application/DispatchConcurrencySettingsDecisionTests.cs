using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class DispatchConcurrencySettingsDecisionTests
{
    [Test]
    public Task Import_preserves_bound_values_once() => Import_preserves_bound_values_onceCase();

    internal static async Task Import_preserves_bound_values_onceCase()
    {
        var shop = new InMemoryDispatchConcurrencyShop();
        var read = await shop.ReadGlobalAsync();
        read.Revision.ShouldBe(1, "bound-seed");
        read.Provenance.ShouldBe("Migration", "bound-seed");
        read.Reason.ShouldBe(DispatchConcurrencySettingsService.MigrationReason, "bound-seed");
        read.UpdatedAt.ShouldBe(DispatchConcurrencyTestHost.SeedInstant.UtcDateTime, "bound-seed");
        read.Seed.Origin.ShouldBe("startupConfiguration", "bound-seed");
        read.Seed.Mode.ShouldBe("LegacyOpen", "bound-seed");
        read.Seed.MaxParallel.ShouldBe(9, "bound-seed");
        read.Seed.MaxQueued.ShouldBeNull("bound-seed");
        Role(read.Seed, "Code").ShouldBe(5, "bound-seed");
        Role(read.Seed, "Review").ShouldBe(4, "bound-seed");
        Role(read.Seed, "Plan").ShouldBe(3, "bound-seed");
        Role(read.Seed, "Custom").ShouldBeNull("bound-seed");
        (await shop.ReadProjectAsync(shop.ProjectP)).Revision.ShouldBe(0, "bound-seed");

        var divergent = new DelegationSettings { MaxOpenTasks = 2 };
        divergent.RolePolicy["Code"].RecommendedInFlight = 1;
        var still = await shop.Service(divergent).GetGlobalAsync(CancellationToken.None);
        still.Seed.MaxParallel.ShouldBe(9, "bound-seed");
        Role(still.Seed, "Code").ShouldBe(5, "bound-seed");

        var wide = new DelegationSettings { MaxOpenTasks = 600 };
        wide.RolePolicy["Code"].RecommendedInFlight = 700;
        var wideShop = new InMemoryDispatchConcurrencyShop(wide);
        var imported = await wideShop.ReadGlobalAsync();
        imported.Seed.MaxParallel.ShouldBe(600, "bound-seed");
        Role(imported.Seed, "Code").ShouldBe(700, "bound-seed");
        await Should.ThrowAsync<ValidationException>(() => wideShop.PutGlobalAsync(1, """{"maxParallel":600}""", "reject parallel"));
        await Should.ThrowAsync<ValidationException>(() => wideShop.PutGlobalAsync(1, """{"roles":{"Code":{"maxParallel":700}}}""", "reject role"));
        var cleared = await wideShop.PutGlobalAsync(1, "{}", "clear preserves the seed");
        cleared.Seed.MaxParallel.ShouldBe(600, "bound-seed");
        Role(cleared.Seed, "Code").ShouldBe(700, "bound-seed");
        cleared.Effective.MaxParallel.ShouldBe(600, "bound-seed");
        cleared.Effective.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(700, "bound-seed");
    }

    [Test]
    public Task Project_override_isolated_and_clear_restores_inheritance() => Project_override_isolated_and_clear_restores_inheritanceCase();

    internal static async Task Project_override_isolated_and_clear_restores_inheritanceCase()
    {
        var shop = new InMemoryDispatchConcurrencyShop();
        await shop.PutGlobalAsync(1, """{"maxParallel":8,"roles":{"Code":{"maxParallel":4}}}""", "global code");
        var project = await shop.PutProjectAsync(
            shop.ProjectP, 0, 2,
            """{"maxQueued":0,"roles":{"Code":{"maxParallel":2,"maxQueued":null}}}""",
            "pause P");
        project.Revision.ShouldBe(1, "clear-keeps-revision");
        project.Effective.MaxQueued.ShouldBe(0, "clear-inherits");
        project.Effective.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(2, "clear-inherits");
        project.Effective.Roles.Single(role => role.Role == "Code").MaxQueued.ShouldBeNull("clear-inherits");

        var other = await shop.ReadProjectAsync(shop.ProjectQ);
        other.Revision.ShouldBe(0, "clear-inherits");
        other.Effective.MaxParallel.ShouldBe(8, "clear-inherits");
        other.Effective.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(4, "clear-inherits");
        (await shop.ReadGlobalAsync()).NullProject.MaxQueued.ShouldBeNull("clear-inherits");

        var cleared = await shop.PutProjectAsync(shop.ProjectP, 1, 2, "{}", "clear P");
        cleared.Revision.ShouldBe(2, "clear-keeps-revision");
        cleared.Overrides.GetRawText().Replace(" ", "").ShouldBe("""{"schemaVersion":1}""", "clear-inherits");

        await shop.PutGlobalAsync(2, """{"maxParallel":8,"roles":{"Code":{"maxParallel":3}}}""", "lower code");
        var inherited = await shop.ReadProjectAsync(shop.ProjectP);
        inherited.Revision.ShouldBe(2, "clear-keeps-revision");
        inherited.Effective.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(3, "clear-inherits");
        inherited.Effective.Roles.Single(role => role.Role == "Code").MaxParallelSource.ShouldBe("global", "clear-inherits");
        inherited.Effective.MaxQueued.ShouldBeNull("clear-inherits");

        var stale = await Should.ThrowAsync<ConflictException>(() =>
            shop.PutProjectAsync(shop.ProjectP, 1, 3, """{"maxQueued":1}""", "stale pre-clear"));
        stale.Code.ShouldBe(DispatchConcurrencySettingsService.CodeRevisionConflict, "clear-keeps-revision");
        (await shop.ReadProjectAsync(shop.ProjectP)).Revision.ShouldBe(2, "clear-keeps-revision");
    }

    [Test]
    public Task Stale_scope_or_global_revision_writes_nothing() => Stale_scope_or_global_revision_writes_nothingCase();

    internal static async Task Stale_scope_or_global_revision_writes_nothingCase()
    {
        var shop = new InMemoryDispatchConcurrencyShop();
        await shop.PutGlobalAsync(1, """{"maxParallel":7}""", "current");
        await AssertUnchanged(shop, () => shop.PutGlobalAsync(1, """{"maxParallel":8}""", "stale global"), 2, 0, "stale-global");

        await shop.PutProjectAsync(shop.ProjectP, 0, 2, """{"maxQueued":2}""", "project");
        await AssertUnchanged(shop, () => shop.PutProjectAsync(shop.ProjectP, 0, 2, """{"maxQueued":3}""", "stale project"), 2, 1, "stale-scope");
        await AssertUnchanged(shop, () => shop.PutProjectAsync(shop.ProjectP, 1, 1, """{"maxQueued":4}""", "stale global pair"), 2, 1, "stale-global");

        await shop.PutProjectAsync(shop.ProjectP, 1, 2, "{}", "clear");
        await AssertUnchanged(shop, () => shop.PutProjectAsync(shop.ProjectP, 1, 2, """{"maxQueued":5}""", "pre-clear token"), 2, 2, "no-aba");
        (await shop.ReadProjectAsync(shop.ProjectP)).Overrides.GetRawText().Replace(" ", "").ShouldBe("""{"schemaVersion":1}""", "no-aba");
    }

    [Test]
    public Task Auto_cannot_replace_or_shadow_human() => Auto_cannot_replace_or_shadow_humanCase();

    internal static async Task Auto_cannot_replace_or_shadow_humanCase()
    {
        var shop = new InMemoryDispatchConcurrencyShop();
        await shop.PutGlobalAsync(1, """{"maxParallel":7}""", "human global", "Human");
        await AssertHuman(shop, () => shop.PutGlobalAsync(2, """{"maxParallel":8}""", "auto replace", "Auto"), "human-scope");
        await AssertHuman(shop, () => shop.PutGlobalAsync(2, "{}", "auto clear", "Auto"), "human-scope");

        await shop.PutProjectAsync(shop.ProjectP, 0, 2, """{"maxQueued":1}""", "human project", "Human");
        await AssertHuman(shop, () => shop.PutProjectAsync(shop.ProjectP, 1, 2, """{"maxQueued":2}""", "auto replace", "Auto"), "human-scope");
        await AssertHuman(shop, () => shop.PutProjectAsync(shop.ProjectP, 1, 2, "{}", "auto clear", "Auto"), "human-scope");

        await AssertHuman(shop, () => shop.PutProjectAsync(shop.ProjectQ, 0, 2, """{"maxQueued":1}""", "shadow", "Auto"), "human-inheritance");
        (await shop.ReadProjectAsync(shop.ProjectQ)).Revision.ShouldBe(0, "human-inheritance");

        var migration = new InMemoryDispatchConcurrencyShop();
        var auto = await migration.PutGlobalAsync(1, """{"maxParallel":8}""", "auto over migration", "Auto");
        auto.Revision.ShouldBe(2);
        auto.Provenance.ShouldBe("Auto");
        var again = await migration.PutGlobalAsync(2, """{"maxParallel":7}""", "auto over auto", "Auto");
        again.Provenance.ShouldBe("Auto");
        again.Effective.MaxParallel.ShouldBe(7);

        var differed = new InMemoryDispatchConcurrencyShop();
        await differed.PutGlobalAsync(1, """{"maxParallel":7}""", "human", "Human");
        var project = await differed.PutProjectAsync(differed.ProjectP, 0, 2, """{"maxParallel":4}""", "human differs", "Human");
        project.Effective.MaxParallel.ShouldBe(4);
        project.Effective.MaxParallelSource.ShouldBe("project");
        (await differed.ReadGlobalAsync()).Effective.MaxParallel.ShouldBe(7);
    }

    [Test]
    public Task Noop_preserves_revision_human_claim_audits() => Noop_preserves_revision_human_claim_auditsCase();

    internal static async Task Noop_preserves_revision_human_claim_auditsCase()
    {
        var shop = new InMemoryDispatchConcurrencyShop();
        var first = await shop.PutGlobalAsync(1, """{"maxQueued":4,"maxParallel":8}""", "set", "Auto");
        var history = shop.HistoryCount;
        var events = shop.Bus.PublishedEvents.Count;
        var repeat = await shop.PutGlobalAsync(first.Revision, """{"maxParallel":8,"maxQueued":4}""", "  set  ", "Auto");
        repeat.Revision.ShouldBe(first.Revision, "human-claim-audits");
        repeat.UpdatedAt.ShouldBe(first.UpdatedAt, "human-claim-audits");
        (shop.HistoryCount).ShouldBe(history, "human-claim-audits");
        shop.Bus.PublishedEvents.Count.ShouldBe(events, "human-claim-audits");

        var claimed = await shop.PutGlobalAsync(first.Revision, """{"maxParallel":8,"maxQueued":4}""", "claim", "Human");
        claimed.Revision.ShouldBe(first.Revision + 1, "human-claim-audits");
        claimed.Provenance.ShouldBe("Human", "human-claim-audits");
        var humanRepeat = await shop.PutGlobalAsync(claimed.Revision, """{"maxQueued":4,"maxParallel":8}""", "again", "Human");
        humanRepeat.Revision.ShouldBe(claimed.Revision, "human-claim-audits");

        var explicitNull = await shop.PutGlobalAsync(
            claimed.Revision, """{"roles":{"Custom":{"maxParallel":null}}}""", "explicit null", "Human");
        explicitNull.Revision.ShouldBe(claimed.Revision + 1, "human-claim-audits");
        explicitNull.Effective.Roles.Single(role => role.Role == "Custom").MaxParallel.ShouldBeNull("human-claim-audits");
        explicitNull.Overrides.GetProperty("roles").GetProperty("Custom").GetProperty("maxParallel").ValueKind
            .ShouldBe(JsonValueKind.Null, "human-claim-audits");
    }

    [Test]
    public Task History_paginates_and_survives_clear() => History_paginates_and_survives_clearCase();

    internal static async Task History_paginates_and_survives_clearCase()
    {
        var shop = new InMemoryDispatchConcurrencyShop();
        var caller = Guid.NewGuid();
        await shop.Service().PutGlobalAsync(
            DispatchConcurrencyTestHost.Put(1, """{"maxParallel":8}""", "two"), caller, CancellationToken.None);

        await shop.PutGlobalAsync(2, """{"maxParallel":8,"maxQueued":3}""", "three");
        await shop.PutGlobalAsync(3, """{"maxParallel":7}""", "four");
        await shop.PutGlobalAsync(4, "{}", "five");

        var service = shop.Service();
        var first = await service.RevisionsAsync(null, null, 2, CancellationToken.None);
        first.Revisions.Select(row => row.Revision).ShouldBe([5L, 4L]);
        first.NextBeforeRevision.ShouldBe(4);
        var second = await service.RevisionsAsync(null, first.NextBeforeRevision, 2, CancellationToken.None);
        second.Revisions.Select(row => row.Revision).ShouldBe([3L, 2L]);
        var third = await service.RevisionsAsync(null, second.NextBeforeRevision, 2, CancellationToken.None);
        third.Revisions.Select(row => row.Revision).ShouldBe([1L]);
        third.NextBeforeRevision.ShouldBeNull();
        var seen = first.Revisions.Concat(second.Revisions).Concat(third.Revisions).Select(row => row.Revision).ToArray();
        seen.ShouldBe([5L, 4L, 3L, 2L, 1L]);
        first.Revisions[0].PreviousRevision.ShouldBe(4);
        third.Revisions[0].PreviousRevision.ShouldBeNull();

        await Should.ThrowAsync<ValidationException>(() => service.RevisionsAsync(null, null, 0, CancellationToken.None));
        await Should.ThrowAsync<ValidationException>(() => service.RevisionsAsync(null, null, 101, CancellationToken.None));
        await Should.ThrowAsync<ValidationException>(() => service.RevisionsAsync(null, -1, 1, CancellationToken.None));

        var early = third.Revisions[0];
        early.Revision.ShouldBe(1);
        var kept = second.Revisions.Single(row => row.Revision == 2);
        kept.CallerTaskId.ShouldBe(caller);
        kept.Reason.ShouldBe("two");
        kept.Snapshot.GetProperty("overrides").GetProperty("maxParallel").GetInt32().ShouldBe(8);

        var history = shop.HistoryCount;
        await service.RevisionsAsync(null, null, 50, CancellationToken.None);
        await service.RevisionsAsync(shop.ProjectP, null, 50, CancellationToken.None);
        (shop.HistoryCount).ShouldBe(history);
    }

    private static async Task AssertUnchanged(
        InMemoryDispatchConcurrencyShop shop, Func<Task> write, long globalRevision, long projectRevision, string message)
    {
        var history = shop.HistoryCount;
        var events = shop.Bus.PublishedEvents.Count;
        var exception = await Should.ThrowAsync<ConflictException>(write);
        exception.Code.ShouldBe(DispatchConcurrencySettingsService.CodeRevisionConflict, message);
        exception.Extensions!["globalRevision"].ShouldBe(globalRevision, message);
        exception.Extensions["projectRevision"].ShouldBe(projectRevision, message);
        (shop.HistoryCount).ShouldBe(history, message);
        shop.Bus.PublishedEvents.Count.ShouldBe(events, message);
        (await shop.ReadGlobalAsync()).Revision.ShouldBe(globalRevision, message);
    }

    private static async Task AssertHuman(InMemoryDispatchConcurrencyShop shop, Func<Task> write, string message)
    {
        var history = shop.HistoryCount;
        var exception = await Should.ThrowAsync<ConflictException>(write);
        exception.Code.ShouldBe(DispatchConcurrencySettingsService.CodeHuman, message);
        (shop.HistoryCount).ShouldBe(history, message);
    }

    private static int? Role(DispatchConcurrencySeedDto seed, string role) =>
        seed.Roles.Single(item => item.Role == role).MaxParallel;
}
