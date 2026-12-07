using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #172: the files a reviewer opened or searched, read from its retained transcript.</summary>
[Category("Unit")]
public class ReviewTranscriptReadsTests
{
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "src/Billing/Tax.cs", "src/Billing/Model.cs", "src/Cache/Hydrator.cs", "tests/Billing.Tests/TaxTests.cs",
    };

    [Test]
    public void Claude_reads_and_greps_are_made_repo_relative_and_unknown_paths_are_dropped()
    {
        var transcript = string.Join('\n',
            "{\"type\":\"antiphon_transcript_snapshot\",\"status\":\"final\"}",
            "{\"type\":\"system\",\"subtype\":\"init\",\"cwd\":\"C:\\\\tmp\\\\antiphon-review-cli\\\\r-1\"}",
            "{\"type\":\"assistant\",\"message\":{\"content\":["
            + "{\"type\":\"text\",\"text\":\"Looking.\"},"
            + "{\"type\":\"tool_use\",\"name\":\"Read\",\"input\":{\"file_path\":\"C:\\\\tmp\\\\antiphon-review-cli\\\\r-1\\\\src\\\\Billing\\\\Tax.cs\",\"offset\":130,\"limit\":200}},"
            + "{\"type\":\"tool_use\",\"name\":\"Grep\",\"input\":{\"pattern\":\"JsonSerializerOptions\",\"path\":\"src/Cache/Hydrator.cs\"}},"
            + "{\"type\":\"tool_use\",\"name\":\"Grep\",\"input\":{\"pattern\":\"RoundTax\"}},"
            + "{\"type\":\"tool_use\",\"name\":\"Read\",\"input\":{\"file_path\":\"/etc/passwd\"}}]}}",
            "not json");

        ReviewTranscriptReads.Parse(transcript, Known).ShouldBe(
        [
            new ReviewTranscriptRead(ReviewTranscriptRead.Read, "src/Billing/Tax.cs"),
            new ReviewTranscriptRead(ReviewTranscriptRead.Grep, "src/Cache/Hydrator.cs"),
        ]);
    }

    [Test]
    public void Codex_shell_reads_and_searches_name_their_files()
    {
        var transcript = string.Join('\n',
            "{\"type\":\"item.started\",\"item\":{\"type\":\"command_execution\",\"command\":\"bash -lc \\\"sed -n '1,80p' src/Billing/Model.cs\\\"\"}}",
            "{\"type\":\"item.completed\",\"item\":{\"type\":\"command_execution\",\"command\":\"cat src/Billing/Model.cs\"}}",
            "{\"type\":\"response_item\",\"payload\":{\"type\":\"function_call\",\"name\":\"shell\",\"arguments\":\"{\\\"command\\\":[\\\"rg\\\",\\\"-n\\\",\\\"RoundTax\\\",\\\"tests/Billing.Tests/TaxTests.cs\\\"]}\"}}");

        ReviewTranscriptReads.Parse(transcript, Known).ShouldBe(
        [
            new ReviewTranscriptRead(ReviewTranscriptRead.Read, "src/Billing/Model.cs"),
            new ReviewTranscriptRead(ReviewTranscriptRead.Grep, "tests/Billing.Tests/TaxTests.cs"),
        ], "a completed item repeats its started command, so only started items count");
    }

    [Test]
    public void The_stream_transcript_is_preferred_to_the_native_file_of_the_same_attempt()
    {
        ReviewArtifactPart[] parts =
        [
            new(1, ReviewArtifactParts.NativeTranscript), new(1, ReviewArtifactParts.Transcript), new(1, ReviewArtifactParts.Pack),
            new(2, ReviewArtifactParts.NativeTranscript), new(1, ReviewArtifactParts.TranscriptRange(Guid.Empty)),
        ];

        ReviewContextReadRecorder.Choose(parts).Select(p => (p.Attempt, p.Part)).Order().ShouldBe(
        [
            (1, ReviewArtifactParts.Transcript), (1, ReviewArtifactParts.TranscriptRange(Guid.Empty)), (2, ReviewArtifactParts.NativeTranscript),
        ]);
    }
}
