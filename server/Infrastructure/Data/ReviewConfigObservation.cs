namespace Antiphon.Server.Infrastructure.Data;

internal sealed class ReviewConfigObservation
{
    public string PartitionKey { get; set; } = "";
    public string Type { get; set; } = "";
    public string Fingerprint { get; set; } = "";
}
