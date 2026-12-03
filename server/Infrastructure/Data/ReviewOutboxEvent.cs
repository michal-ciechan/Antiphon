namespace Antiphon.Server.Infrastructure.Data;

public sealed class ReviewOutboxEvent
{
    public long Sequence { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RunId { get; set; }
    public string Type { get; set; } = "";
    public DateTime OccurredAt { get; set; }
    public string Data { get; set; } = "{}";
    public DateTime? PublishedAt { get; set; }
}
