namespace Antiphon.Server.Domain.Entities;

public sealed class ReviewArtifactBlob
{
    public Guid RunId { get; set; }
    public Guid ExecutionId { get; set; }
    public int Iteration { get; set; }
    public int Attempt { get; set; }
    public string Part { get; set; } = "";
    public byte[] Body { get; set; } = [];
    public DateTime CreatedAt { get; set; }
    public DateTime LastWrittenAt { get; set; }
}
