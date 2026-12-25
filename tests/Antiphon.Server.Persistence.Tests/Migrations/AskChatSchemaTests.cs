using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #183 phase 2: after AddAskChat the chat tables exist with their columns and indexes, and AskChatStore round-trips through
/// AppDbContext: a link code is claimed once (and not after expiry); a re-link of the same provider account revokes the old link
/// (one active link per account); links are listed, toggled and revoked by their own login only; a delivery is found by its posted
/// message and moves forward only; an inbound receipt de-duplicates by provider message id; and the router's query finds an open
/// ask of a chat kind with a linked recipient, and an ask whose delivery shows an older version.
/// </summary>
[Category("Integration")]
public sealed class AskChatSchemaTests
{
    [Test]
    public async Task Migrated_chat_tables_round_trip_links_codes_deliveries_and_receipts()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261208132722_AddAskChat");

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || '.' || column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name IN ('ChatIdentityLinks', 'ChatLinkCodes', 'AskDeliveries', 'AskInboundReceipts')
            """).ToListAsync();
        columns.ShouldContain("ChatIdentityLinks.ProviderUserId:character varying:NO");
        columns.ShouldContain("ChatIdentityLinks.Enabled:boolean:NO");
        columns.ShouldContain("ChatIdentityLinks.RevokedAt:timestamp with time zone:YES");
        columns.ShouldContain("ChatLinkCodes.CodeHash:character varying:NO");
        columns.ShouldContain("ChatLinkCodes.UsedAt:timestamp with time zone:YES");
        columns.ShouldContain("AskDeliveries.SentVersion:integer:NO");
        columns.ShouldContain("AskDeliveries.ChannelMessageId:character varying:YES");
        columns.ShouldContain("AskInboundReceipts.ProviderMessageId:character varying:NO");
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema()
              AND tablename IN ('ChatIdentityLinks', 'ChatLinkCodes', 'AskDeliveries', 'AskInboundReceipts')
            """).ToListAsync();
        foreach (var index in new[]
                 {
                     "IX_ChatIdentityLinks_Provider_Workspace_ProviderUserId", "IX_ChatIdentityLinks_Login", "IX_ChatLinkCodes_CodeHash",
                     "IX_AskDeliveries_AskId_Provider_ConversationId", "IX_AskDeliveries_Provider_ConversationId_ChannelMessageId",
                     "IX_AskInboundReceipts_Provider_ConversationId_ProviderMessageId",
                 })
            indexes.ShouldContain(index);

        var store = new AskChatStore(db);
        var now = new DateTime(2026, 12, 8, 13, 0, 0, DateTimeKind.Utc);

        // A code is claimed once, and not after it expires.
        var code = new ChatLinkCode { Id = Guid.NewGuid(), CodeHash = new string('a', 64), Login = "lee", CreatedAt = now, ExpiresAt = now.AddMinutes(10) };
        await store.AddCodeAsync(code, default);
        (await store.ClaimCodeAsync(code.CodeHash, now.AddMinutes(11), default)).ShouldBeNull("expired");
        (await store.ClaimCodeAsync(code.CodeHash, now.AddMinutes(1), default)).ShouldNotBeNull().Login.ShouldBe("lee");
        (await store.ClaimCodeAsync(code.CodeHash, now.AddMinutes(2), default)).ShouldBeNull("single use");

        // Links: a re-link of the same account revokes the first; listed, toggled and revoked only by their own login.
        ChatIdentityLink Link(string login) => new()
        {
            Id = Guid.NewGuid(), Provider = "slack", Workspace = "T1", ProviderUserId = "U1", Login = login, ConversationId = "D1", CreatedAt = now,
        };
        var first = Link("lee");
        await store.AddLinkAsync(first, "lee", default);
        var second = Link("kim");
        await store.AddLinkAsync(second, "kim", default);
        (await store.FindActiveLinkAsync("slack", "T1", "U1", default)).ShouldNotBeNull().Id.ShouldBe(second.Id);
        (await store.ListLinksAsync("LEE", includeRevoked: true, default)).ShouldHaveSingleItem().RevokedBy.ShouldBe("kim");
        (await store.ListLinksAsync("lee", includeRevoked: false, default)).ShouldBeEmpty();
        (await store.UpdateLinkAsync(second.Id, "lee", enabled: false, revoke: false, now, default)).ShouldBeFalse("not lee's link");
        (await store.UpdateLinkAsync(second.Id, "kim", enabled: false, revoke: false, now, default)).ShouldBeTrue();
        (await store.ListActiveLinksAsync(["Kim"], default)).ShouldHaveSingleItem().Enabled.ShouldBeFalse();

        // An open review-gate ask with kim as recipient: the router finds it once kim's link is enabled.
        var ask = new Ask
        {
            Id = Guid.NewGuid(), Version = 3, Kind = "review-gate", SubjectKind = "review-gate", SubjectId = Guid.NewGuid().ToString("D"),
            Title = "gate", Body = "", DedupeKey = $"chat-schema:{Guid.NewGuid():D}", CreatedAt = now, UpdatedAt = now, State = AskState.Open,
            Recipients = [new AskRecipient { Id = Guid.NewGuid(), Login = "kim", Reason = "assigned", AddedAt = now }],
        };
        (await new AskStore(db).TryAddAsync(ask, default)).ShouldBeTrue();
        (await store.ListAsksToRouteAsync(["review-gate"], 500, default)).ShouldNotContain(ask.Id, "kim turned delivery off");
        (await store.UpdateLinkAsync(second.Id, "kim", enabled: true, revoke: false, now, default)).ShouldBeTrue();
        (await store.ListAsksToRouteAsync(["review-gate"], 500, default)).ShouldContain(ask.Id);
        (await store.ListAsksToRouteAsync(["agent-question"], 500, default)).ShouldNotContain(ask.Id, "not a chat kind here");

        // A delivery: found by its posted message once known, and it only moves forward.
        var delivery = new AskDelivery
        {
            Id = Guid.NewGuid(), AskId = ask.Id, LinkId = second.Id, Login = "kim", Provider = "slack", ConversationId = "D1", SentVersion = 1,
            SentSeq = 1, SentHash = "h1", CreatedAt = now, UpdatedAt = now,
        };
        await store.AddDeliveryAsync(delivery, default);
        (await store.FindLatestOpenDeliveryAsync("slack", "D1", default)).ShouldNotBeNull().Id.ShouldBe(delivery.Id);
        (await store.FindDeliveryByMessageAsync("slack", "D1", "1700.1", default)).ShouldBeNull();
        await store.UpdateDeliveryAsync(delivery.Id, 0, 0, null, "1700.1", now, default);
        (await store.FindDeliveryByMessageAsync("slack", "D1", "1700.1", default)).ShouldNotBeNull().SentVersion.ShouldBe(1);
        await store.UpdateDeliveryAsync(delivery.Id, 3, 4, "h3", null, now, default);
        await store.UpdateDeliveryAsync(delivery.Id, 2, 2, null, null, now, default);
        var moved = (await store.FindDeliveryAsync(ask.Id, "slack", "D1", default)).ShouldNotBeNull();
        (moved.SentVersion, moved.SentSeq, moved.SentHash, moved.ChannelMessageId).ShouldBe((3, 4, "h3", "1700.1"));

        // The ask moves on: the stale delivery puts it back on the router's list even when nobody is linked.
        await store.UpdateLinkAsync(second.Id, "kim", enabled: null, revoke: true, now, default);
        (await store.ListAsksToRouteAsync(["review-gate"], 500, default)).ShouldNotContain(ask.Id);
        await db.Set<Ask>().Where(a => a.Id == ask.Id).ExecuteUpdateAsync(set => set.SetProperty(a => a.Version, 4));
        (await store.ListAsksToRouteAsync([], 500, default)).ShouldContain(ask.Id);

        // Receipts de-duplicate by provider message id within a conversation.
        AskInboundReceipt Receipt(string conversation) => new()
        {
            Id = Guid.NewGuid(), Provider = "slack", ConversationId = conversation, ProviderMessageId = "action:1700.1:1700.2", Outcome = "action",
            ReceivedAt = now, AskId = ask.Id,
        };
        (await store.TryAddReceiptAsync(Receipt("D1"), default)).ShouldBeTrue();
        (await store.TryAddReceiptAsync(Receipt("D1"), default)).ShouldBeFalse("the same provider message");
        (await store.TryAddReceiptAsync(Receipt("D2"), default)).ShouldBeTrue("another conversation");
    }
}
