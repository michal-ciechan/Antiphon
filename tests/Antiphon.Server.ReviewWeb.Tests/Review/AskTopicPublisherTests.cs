using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Review;
using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #183 phase 4: the <c>antiphon.asks</c> integrator topic, against a fake Kafka producer (no broker). An ask's outbox event, as
/// the real save interceptor captures it, is produced to the asks topic as a CloudEvent keyed <c>ask:&lt;id&gt;</c> carrying the full
/// ask (subject, actions, recipients, state and the whole thread) and the lines the change added, and still to the review topic. With
/// the topic off, or for a review event, nothing goes to the asks topic; the review topic's event-type filter does not hold it back.
/// </summary>
[Category("Unit")]
public sealed class AskTopicPublisherTests
{
    [Test]
    public async Task An_ask_event_reaches_the_asks_topic_with_the_full_ask_and_the_review_topic_keeps_it()
    {
        var (row, askId) = CapturedAskEvent();
        var producer = new CapturingProducer();
        var review = new ReviewKafkaEventSettings { Enabled = true, Topic = "antiphon.review.events" };

        await ReviewKafkaEventPublisher.PublishAsync(producer, review, null, row, CancellationToken.None,
            new AskTopicSettings { Enabled = true, Name = "antiphon.asks" });

        producer.Records.Select(r => r.Topic).ShouldBe(["antiphon.asks", "antiphon.review.events"]);
        var (_, key, headers, value) = producer.Records[0];
        key.ShouldBe($"ask:{askId:D}");
        headers["ce_type"].ShouldBe("ask.opened");
        headers["content-type"].ShouldBe("application/json");
        using var json = JsonDocument.Parse(value);
        var root = json.RootElement;
        (root.GetProperty("source").GetString(), root.GetProperty("dataschema").GetString(), root.GetProperty("subject").GetString())
            .ShouldBe(("/antiphon/asks", "urn:antiphon.asks.v1", $"ask:{askId:D}"));
        var ask = root.GetProperty("data").GetProperty("ask");
        (ask.GetProperty("id").GetString(), ask.GetProperty("kind").GetString(), ask.GetProperty("state").GetString(), ask.GetProperty("version").GetInt32())
            .ShouldBe((askId.ToString("D"), "review-finding", "Open", 1));
        ask.GetProperty("subject").GetProperty("kind").GetString().ShouldBe("review-finding");
        ask.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("command").GetString()).ShouldBe(["/fixed", "/dispute <reason>"]);
        ask.GetProperty("recipients").EnumerateArray().Single().GetProperty("login").GetString().ShouldBe("fiona");
        ask.GetProperty("thread").EnumerateArray().Select(t => t.GetProperty("text").GetString()).ShouldBe(["Opened; asked fiona.", "Earlier line."]);
        ask.TryGetProperty("history", out _).ShouldBeFalse();
        root.GetProperty("data").GetProperty("added").EnumerateArray().Select(t => t.GetProperty("seq").GetInt32()).ShouldBe([1, 2]);
    }

    [Test]
    public async Task Nothing_goes_to_the_asks_topic_when_it_is_off_or_for_a_review_event()
    {
        var (row, _) = CapturedAskEvent();
        var producer = new CapturingProducer();
        var review = new ReviewKafkaEventSettings { Enabled = true, Topic = "antiphon.review.events", EventTypes = ["review.run.created"] };

        await ReviewKafkaEventPublisher.PublishAsync(producer, review, null, row, CancellationToken.None, new AskTopicSettings { Enabled = false });
        producer.Records.ShouldBeEmpty("the review topic's filter holds the ask event back, and the asks topic is off");

        await ReviewKafkaEventPublisher.PublishAsync(producer, review, null, row, CancellationToken.None, new AskTopicSettings { Enabled = true });
        producer.Records.Select(r => r.Topic).ShouldBe(["antiphon.asks"], "the asks topic ignores the review topic's filters");

        var reviewRow = row with { Type = "review.run.created", Data = "{}", PartitionKey = null };
        await ReviewKafkaEventPublisher.PublishAsync(producer, review, null, reviewRow, CancellationToken.None, new AskTopicSettings { Enabled = true });
        producer.Records.Select(r => r.Topic).ShouldBe(["antiphon.asks", "antiphon.review.events"]);
    }

    /// <summary>An opened ask's outbox event as the save interceptor writes it (no database: the change tracker only).</summary>
    private static (ReviewOutboxMessage Row, Guid AskId) CapturedAskEvent()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=unused;Password=unused").Options);
        var now = new DateTime(2026, 12, 8, 15, 0, 0, DateTimeKind.Utc);
        var askId = Guid.NewGuid();
        var ask = new Ask
        {
            Id = askId, Version = 1, Kind = "review-finding", SubjectKind = "review-finding", SubjectId = Guid.NewGuid().ToString("D"),
            SubjectLink = "https://antiphon.test/reviews/r1#F1", Title = "acme/widgets#7 F1 (major): The lock", Body = "Body", State = AskState.Open,
            ActionsJson = """[{"id":"fixed","label":"Fixed","command":"/fixed"},{"id":"dispute","label":"Dispute","command":"/dispute <reason>"}]""",
            DedupeKey = "review-finding:x", CreatedBy = "antiphon", CreatedAt = now, UpdatedAt = now,
            Recipients = [new AskRecipient { Id = Guid.NewGuid(), AskId = askId, Login = "fiona", Reason = "author of the pull request", AddedAt = now }],
            Thread =
            [
                new AskThreadEntry { Id = Guid.NewGuid(), AskId = askId, Seq = 1, At = now, Author = "antiphon", Channel = "antiphon", Kind = "note", Text = "Opened; asked fiona." },
                new AskThreadEntry { Id = Guid.NewGuid(), AskId = askId, Seq = 2, At = now, Author = "antiphon", Channel = "antiphon", Kind = "note", Text = "Earlier line." },
            ],
        };
        db.Add(ask);
        new ReviewOutboxCapture().Capture(db);
        var row = db.ReviewOutboxEvents.Local.Single();
        return (new ReviewOutboxMessage(row.Id, row.RunId, row.Type, row.OccurredAt, row.Data, row.Repo, row.PrNumber, null, row.PartitionKey), askId);
    }

    private sealed class CapturingProducer : IProducer<string, byte[]>
    {
        public List<(string Topic, string Key, Dictionary<string, string> Headers, string Value)> Records { get; } = [];

        public Handle Handle => throw new NotImplementedException();
        public string Name => "capturing";

        public Task<DeliveryResult<string, byte[]>> ProduceAsync(string topic, Message<string, byte[]> message, CancellationToken cancellationToken = default)
        {
            var headers = message.Headers.ToDictionary(h => h.Key, h => Encoding.UTF8.GetString(h.GetValueBytes()));
            Records.Add((topic, message.Key ?? "", headers, Encoding.UTF8.GetString(message.Value)));
            return Task.FromResult(new DeliveryResult<string, byte[]> { Topic = topic, Message = message, Status = PersistenceStatus.Persisted });
        }

        public int AddBrokers(string brokers) => throw new NotImplementedException();
        public void Produce(string topic, Message<string, byte[]> message, Action<DeliveryReport<string, byte[]>>? deliveryHandler = null) => throw new NotImplementedException();
        public void Produce(TopicPartition topicPartition, Message<string, byte[]> message, Action<DeliveryReport<string, byte[]>>? deliveryHandler = null) => throw new NotImplementedException();
        public Task<DeliveryResult<string, byte[]>> ProduceAsync(TopicPartition topicPartition, Message<string, byte[]> message, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public int Poll(TimeSpan timeout) => 0;
        public int Flush(TimeSpan timeout) => 0;
        public void Flush(CancellationToken cancellationToken = default) { }
        public void InitTransactions(TimeSpan timeout) => throw new NotImplementedException();
        public void BeginTransaction() => throw new NotImplementedException();
        public void CommitTransaction(TimeSpan timeout) => throw new NotImplementedException();
        public void CommitTransaction() => throw new NotImplementedException();
        public void AbortTransaction(TimeSpan timeout) => throw new NotImplementedException();
        public void AbortTransaction() => throw new NotImplementedException();
        public void SendOffsetsToTransaction(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout) => throw new NotImplementedException();
        public void SetSaslCredentials(string username, string password) => throw new NotImplementedException();
        public void Dispose() { }
    }
}
