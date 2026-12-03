using System.Threading;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Transport payloads for the current chain call. Headers are excluded.</summary>
public sealed class ReviewModelCallCapture
{
    public static AsyncLocal<ReviewModelCallCapture?> Slot { get; } = new();
    public static ReviewModelCallCapture? Current => Slot.Value;

    public ReviewArtifactLocation? ArtifactLocation { get; init; }
    public Func<Task<int?>>? ArtifactAttemptAsync { get; init; }
    public string? Input { get; set; }
    public string? HttpBody { get; set; }
    public int? HttpStatus { get; set; }
    public ClaudeCliRawOutput? CliOutput { get; set; }
    public Func<string, Task>? CaptureCliEventLineAsync { get; init; }
    public Func<Guid, string, Task>? CaptureNativeCliEventLineAsync { get; init; }
    public string? CliVersion { get; set; }
    public string? Credential { get; set; }
}
