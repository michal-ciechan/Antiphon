using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Gateway;
using Antiphon.Messaging.Slack;
using Antiphon.Messaging.Tests.FakeSlack;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Tests.TestHelpers;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Testcontainers.Redpanda;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ReviewGateAskIdentityDeliveryTests
{
    private const string LiteralAlias = "[literal](https://example.invalid)";
    private const string LiteralAliasDisplay = @"`\u005Bliteral\u005D\u0028https://example.invalid\u0029`";
    private const string OwnerLogin = "[owner](https://owner.example.invalid)";
    private const string OwnerLoginDisplay = @"`\u005Bowner\u005D\u0028https://owner.example.invalid\u0029`";
    private const string OwnerAlias = "<@U0C2187>\nnext`";
    private const string OwnerAliasDisplay = @"<@U0C2187>\u000Anext\u0060";
    private const string LongOwner = "clipped-owner";
    private static readonly string LongAliasSuffix = new('x', 2500);
    private static readonly string LongAlias = "[clip](https://clipped.example.invalid)" + LongAliasSuffix;
    private static readonly string LongAliasDisplay = @"`\u005Bclip\u005D\u0028https://clipped.example.invalid\u0029" + LongAliasSuffix + "`";
    private const string OutsideHost = "c2187-other-host";
    private const string AliasConversation = "D0C2187ALIAS";
    private const string BarrierConversation = "D0C2187BARRIER";
    private const string Heading = "GitHub logins and the identities that map to them (this does not add a recipient):";

    [Test]
    public async Task A_gate_ask_identity_paragraph_reaches_the_existing_recipients_after_recovery(CancellationToken ct)
    {
        await using var broker = new RedpandaBuilder(SharedRedpandaBroker.Image).Build();
        using (TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "start"))
        using (var startup = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            startup.CancelAfter(TimeSpan.FromSeconds(120));
            await broker.StartAsync(startup.Token);
        }

        var topic = "c2187-asks-" + Guid.NewGuid().ToString("N");
        var bootstrap = broker.GetBootstrapAddress();
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build())
            await admin.CreateTopicsAsync([new TopicSpecification
                { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]).WaitAsync(TimeSpan.FromSeconds(30), ct);

        using var producer = new KafkaAntiphonMessagingProducer(Options.Create(new AntiphonMessagingOptions
        {
            BootstrapServers = bootstrap, OutboundTopic = topic,
        }));
        var fault = new EnqueueFault();
        await using var factory = new Factory(producer, fault);
        using var client = factory.CreateClient();
        await using var slack = new FakeSlackServer();
        using (TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "prepare"))
            await slack.StartAsync();
        using var http = new HttpClient();
        await using var adapter = new SlackChannelAdapter(http, new SlackSettings
        {
            ApiBaseUrl = slack.ApiBaseUrl, BotToken = slack.BotToken, AppToken = slack.AppToken, Formatting = "Markdown",
        }, NullLogger<SlackChannelAdapter>.Instance);
        using var gateway = new GatewayOutboundService([adapter], Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap, OutboundTopic = topic, ConsumerGroup = topic, AutoOffsetReset = "Earliest",
        }), NullLogger<GatewayOutboundService>.Instance);

        // The initial broker enqueue happens while the gateway consumer has not been started.
        var busy = await SeedAsync(factory, 21871, "busy", "busy.person", "D0C2187BUSY", [], ct);
        await SweepAsync(factory, ct);
        var delayedAsk = await ReadAskAsync(factory, busy, ct);
        slack.SentMessages.ShouldBeEmpty("the isolated gateway has not consumed the outbound topic");

        await gateway.StartAsync(ct);
        try
        {
            await BarrierAsync("after-busy");
            AssertReceipt(busy, delayedAsk.Id, "busy.person", ownerLine: null);
            await AssertReplayAsync(factory, busy, delayedAsk, ct);

            var ready = await SeedAsync(factory, 21872, "ready", LiteralAlias, "D0C2187READY", [OwnerLogin, LongOwner], ct);
            await LinkAsync(factory, LiteralAlias, AliasConversation, ct);
            await SweepAsync(factory, ct);
            var readyAsk = await ReadAskAsync(factory, ready, ct);
            await BarrierAsync("after-ready");
            AssertReceipt(ready, readyAsk.Id, LiteralAliasDisplay,
                $"{OwnerLoginDisplay}: `&lt;@U0C2187&gt;\\u000Anext\\u0060` (override), {OwnerLoginDisplay} (identity)");
            var readyText = Receipts(readyAsk.Id).ShouldHaveSingleItem().Text!;
            readyText.ShouldNotContain("<https://example.invalid|literal>");
            readyText.ShouldNotContain("<https://owner.example.invalid|owner>");
            readyText.ShouldNotContain("<@U0C2187>");
            readyText.ShouldNotContain(LongOwner, Case.Sensitive, "the chat cap drops an incomplete identity line");
            slack.SentMessages.ShouldNotContain(m => m.Channel == AliasConversation);

            var recovery = await SeedAsync(factory, 21873, "recovery", "retry.person", "D0C2187RETRY", [], ct);
            fault.Conversation = recovery.Conversation;
            await SweepAsync(factory, ct);
            var original = await ReadAskAsync(factory, recovery, ct);
            fault.RefusedAsk.ShouldBe(original.Id.ToString("D"), "the initial routed ask hit the one-shot enqueue refusal");
            await BarrierAsync("after-refusal");
            Receipts(original.Id).ShouldBeEmpty("no outbound copy was accepted before recovery");

            // Recreate the scoped router and store with the same durable ask and topic.
            using (TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "queue"))
            {
                await using var restarted = factory.Services.CreateAsyncScope();
                await restarted.ServiceProvider.GetRequiredService<AskChatService>().RouteAsync(ct);
            }
            await BarrierAsync("after-retry");
            AssertReceipt(recovery, original.Id, "retry.person", ownerLine: null);
            var recovered = await ReadAskAsync(factory, recovery, ct);
            (recovered.Id, recovered.Body).ShouldBe((original.Id, original.Body));
        }
        finally
        {
            using var teardown = TestTiming.BeginPhase(TestPhaseKind.HostShutdown, "stop");
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await gateway.StopAsync(stop.Token);
        }

        async Task BarrierAsync(string marker)
        {
            // The topic has one partition and all sends above are acknowledged. Seeing this later HTTP
            // post proves the gateway finished each earlier post, including any unwanted alias copy.
            using (TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "queue"))
                await producer.SendAsync(new ChannelReply { Channel = "slack", ConversationId = BarrierConversation, Text = marker }, ct);
            using (TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "wait"))
                await UnifiedOutboundTransport.WaitForAsync(() =>
                    slack.SentMessages.Any(m => m.Channel == BarrierConversation && m.Text == marker));
        }

        SlackSentMessage[] Receipts(Guid askId) =>
            slack.SentMessages.Where(m => m.RawBody?["blocks"]?.AsArray().Any(block =>
                (string?)block?["type"] == "actions"
                && block!["elements"]!.AsArray().Any(button =>
                    ((string?)button?["value"])?.StartsWith(askId.ToString("D") + "|", StringComparison.Ordinal) == true)) == true).ToArray();

        void AssertReceipt(GateCase gate, Guid askId, string alias, string? ownerLine)
        {
            var receipts = Receipts(askId);
            receipts.Length.ShouldBe(1, "the original ask ID reached exactly one recipient after the acknowledged barrier");
            var receipt = receipts[0];
            receipt.Channel.ShouldBe(gate.Conversation);
            receipt.Ts.ShouldNotBeNullOrWhiteSpace();
            var blocks = receipt.RawBody!["blocks"]!.AsArray();
            var section = blocks.Single(b => (string?)b?["type"] == "section")!["text"]!;
            ((string?)section["type"]).ShouldBe("mrkdwn");
            var text = ((string?)section["text"]).ShouldNotBeNull();
            var lines = text.Split('\n');
            var headingIndex = Array.IndexOf(lines, Heading);
            headingIndex.ShouldBeGreaterThanOrEqualTo(0, "the persisted enrichment reached Slack");
            var expected = new List<string> { $"{gate.Login}: {alias} (user), {gate.Login} (identity)" };
            if (ownerLine is not null)
                expected.Add(ownerLine);
            lines.Skip(headingIndex + 1).TakeWhile(line => line.Length != 0).ShouldBe(expected);
            text.ShouldNotContain(OutsideHost);
            var buttons = blocks.Single(b => (string?)b?["type"] == "actions")!["elements"]!.AsArray();
            buttons.Select(b => (string?)b?["action_id"]).ShouldBe(["ask:accept", "ask:explain"]);
        }
    }

    private static async Task<GateCase> SeedAsync(Factory factory, int prNumber, string marker, string alias,
        string conversation, IReadOnlyList<string> owners, CancellationToken ct)
    {
        var login = "gate-" + marker;
        await LinkAsync(factory, login, conversation, ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        SaveIdentity(services, alias, "github", login);
        SaveIdentity(services, OutsideHost, "gitlab", login);
        var now = DateTime.UtcNow;
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "fixture/widgets", PrNumber = prNumber,
            Title = "Gate identity " + marker, AuthorLogin = "author-gh", OwnerUsers = owners.ToList(), CreatedAt = now,
        };
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = subject, SubjectId = subject.Id, Status = ReviewRunStatus.AtGate,
            Stage = ReviewStage.HumanGate, StartedAt = now, UpdatedAt = now,
        };
        var gate = new ReviewGate
        {
            Id = Guid.NewGuid(), RunId = run.Id, Kind = ReviewGateKind.ApprovalGate, Iteration = 1,
            NodeId = "human-approve", AssigneeLogin = login, Status = ReviewQueueItemStatus.Assigned, OpenedAt = now,
        };
        run.Gates.Add(gate);
        var db = services.GetRequiredService<AppDbContext>();
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync(ct);

        var candidate = new AskGateCandidate(gate.Id, run.Id, gate.Kind, gate.NodeId, gate.Reasons, login, null, now,
            null, subject.Repo, prNumber, subject.Title, subject.AuthorLogin, null, owners, []);
        return new(candidate, login, alias, conversation);
    }

    private static void SaveIdentity(IServiceProvider services, string identity, string host, string login)
    {
        services.GetRequiredService<IReviewViewerIdentityStore>().Upsert(identity, host, login, DateTimeOffset.UtcNow);
        services.GetRequiredService<IReviewViewerIdentityCatalog>().Set(identity, host, login);
    }

    private static async Task LinkAsync(Factory factory, string login, string conversation, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAskChatStore>().AddLinkAsync(new ChatIdentityLink
        {
            Id = Guid.NewGuid(), Provider = "slack", Workspace = "T0C2187", ProviderUserId = conversation,
            Login = login, ConversationId = conversation, ReplyHandle = conversation, Enabled = true, CreatedAt = DateTime.UtcNow,
        }, login, ct);
    }

    private static async Task SweepAsync(Factory factory, CancellationToken ct)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "run");
        await using var scope = ReviewSystemViewer.CreateScope(
            factory.Services.GetRequiredService<IServiceScopeFactory>(), AskService.System);
        await scope.ServiceProvider.GetRequiredService<AskService>().SweepAsync(ct);
    }

    private static async Task<AskDto> ReadAskAsync(Factory factory, GateCase gate, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var asks = services.GetRequiredService<AskService>();
        var gateId = gate.Candidate.GateId;
        var inbox = await asks.ListAsync(gate.Login, null, null, ct);
        var entry = inbox.Where(a => a.Subject.Kind == AskSubjectKinds.ReviewGate && a.Subject.Id == gateId.ToString("D"))
            .ShouldHaveSingleItem();
        var ask = await asks.GetAsync(entry.Id, gate.Login, ct);
        ask.Subject.Id.ShouldBe(gateId.ToString("D"));
        ask.CanAct.ShouldBeTrue();
        ask.Recipients.ShouldBe([new AskRecipientDto(gate.Login, "assigned to the gate")]);
        var aliasDisplay = gate.Alias == LiteralAlias ? LiteralAliasDisplay : gate.Alias;
        var body = $"\n\n{Heading}\n{gate.Login}: {aliasDisplay} (user), {gate.Login} (identity)";
        var data = $"{gate.Login}={gate.Alias}:user,{gate.Login}:identity";
        if (gate.Candidate.OwnerUsers.Count > 0)
        {
            body += $"\n{OwnerLoginDisplay}: `{OwnerAliasDisplay}` (override), {OwnerLoginDisplay} (identity)";
            body += $"\n{LongOwner}: {LongAliasDisplay} (override), {LongOwner} (identity)";
            data += $";{OwnerLogin}={OwnerAlias}:override,{OwnerLogin}:identity;{LongOwner}={LongAlias}:override,{LongOwner}:identity";
        }
        ask.Body.ShouldEndWith(body);
        ask.Body.ShouldNotContain(OutsideHost);
        var saved = (await services.GetRequiredService<IAskStore>().FindAsync(entry.Id, tracked: false, ct)).ShouldNotBeNull();
        AskService.Data(saved)["loginIdentities"].ShouldBe(data);

        foreach (var viewer in new[] { "unrelated-viewer", gate.Alias })
        {
            await Should.ThrowAsync<NotFoundException>(() => asks.GetAsync(ask.Id, viewer, ct));
            var refusal = await Should.ThrowAsync<ForbiddenException>(() =>
                asks.ActAsync(ask.Id, viewer, new AskActRequest(ActionId: "accept"), null, ct));
            refusal.Code.ShouldBe("ask_not_recipient");
        }
        var persistedGate = await services.GetRequiredService<AppDbContext>().ReviewGates.AsNoTracking()
            .SingleAsync(g => g.Id == gateId, ct);
        persistedGate.Status.ShouldBe(ReviewQueueItemStatus.Assigned);
        persistedGate.Decision.ShouldBeNull();
        return ask;
    }

    private static async Task AssertReplayAsync(Factory factory, GateCase gate, AskDto original, CancellationToken ct)
    {
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            SaveIdentity(services, gate.Alias, "github", "replacement-login");
            var asks = services.GetRequiredService<AskService>();
            var retry = asks.GateAsk(gate.Candidate);
            retry.Body.ShouldNotBe(original.Body, "the intervening mapping replacement changed the candidate");
            await asks.OpenAsync(retry, ct);
        }

        await using var fresh = factory.Services.CreateAsyncScope();
        var inbox = await fresh.ServiceProvider.GetRequiredService<AskService>().ListAsync(gate.Login, null, null, ct);
        var ask = inbox.Where(a => a.Subject.Kind == AskSubjectKinds.ReviewGate && a.Subject.Id == original.Subject.Id)
            .ShouldHaveSingleItem();
        (ask.Id, ask.Body).ShouldBe((original.Id, original.Body));
    }

    private sealed record GateCase(AskGateCandidate Candidate, string Login, string Alias, string Conversation);

    private sealed class EnqueueFault
    {
        public string? Conversation { get; set; }
        public string? RefusedAsk { get; private set; }

        public bool ShouldRefuse(ChannelReply reply)
        {
            if (Conversation is null || reply.Ask is null || reply.ConversationId != Conversation)
                return false;
            Conversation = null;
            RefusedAsk = reply.Ask.Id;
            return true;
        }
    }

    private sealed class OneShotProducer(IAntiphonMessagingProducer producer, EnqueueFault fault) : IAntiphonMessagingProducer
    {
        public Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
        {
            if (fault.ShouldRefuse(reply))
                throw new InvalidOperationException("Test refusal before enqueue");
            return producer.SendAsync(reply, cancellationToken);
        }
    }

    private sealed class Factory(IAntiphonMessagingProducer producer, EnqueueFault fault) : AntiphonWebAppFactory
    {
        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<IAntiphonMessagingProducer>();
            services.AddSingleton<IAntiphonMessagingProducer>(new OneShotProducer(producer, fault));
            services.PostConfigure<AntiphonMessagingOptions>(settings => settings.Enabled = false);
            services.PostConfigure<ChannelBridgeSettings>(settings => settings.Enabled = false);
            services.PostConfigure<ReviewKafkaEventSettings>(settings => settings.Enabled = false);
            services.PostConfigure<ReviewTriggerSettings>(settings => settings.Kafka.Enabled = false);
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(new ScriptedCodeHost());
            foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService) &&
                         (d.ImplementationType == typeof(AskSweepHostedService)
                          || d.ImplementationType == typeof(ReviewWorkflowExecutor))).ToArray())
                services.Remove(hosted);
            services.PostConfigure<AskSettings>(settings =>
            {
                settings.Enabled = true;
                settings.Chat.Enabled = true;
            });
            services.PostConfigure<ReviewSettings>(settings =>
            {
                settings.PublicBaseUrl = "https://antiphon.example.invalid";
                settings.Identity.Overrides[OwnerAlias] = new() { ["github"] = OwnerLogin };
                settings.Identity.Overrides[LongAlias] = new() { ["github"] = LongOwner };
            });
        }
    }
}
