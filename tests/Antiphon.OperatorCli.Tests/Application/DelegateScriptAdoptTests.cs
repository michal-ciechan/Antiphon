using System.Text.Json;
using Antiphon.Tests.Scripts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class DelegateScriptAdoptTests
{
    [Test]
    public void C603_RecoverReviewedSourcePostsOwnerIdentityToV2()
    {
        var owner = Guid.NewGuid();
        var review = Guid.NewGuid();
        var sha = new string('a', 40);
        // Keep owner identity independent of loopback scheduling. The compatibility
        // tests exercise the real version-probe deadline, including reviewed recovery.
        var http = new RecordingOperatorHttp(call => call.Method == "GET"
            ? new(200, LandApiStub.CompatibleVersion(new string('b', 40), ["land-v2"], null))
            : new(202, LandApiStub.DefaultQueuedBody()));
        var result = DelegateCommandRun.Run(http.Transport, ["land", owner.ToString("D"),
            "--expected-source-sha", sha, "--review-evidence-id", review.ToString("D"), "--recover-reviewed-source"]);
        result.Exit.ShouldBe(0, result.All);
        http.Calls.Count.ShouldBe(2);
        http.Calls[0].Method.ShouldBe("GET");
        http.Calls[0].Path.ShouldBe("/api/version");
        http.Calls[1].Method.ShouldBe("POST");
        http.Calls[1].Path.ShouldBe($"/api/agent-tasks/{owner:D}/land/v2");
        using var body = JsonDocument.Parse(http.Calls[1].Body.ShouldNotBeNull());
        body.RootElement.TryGetProperty("recoverReviewedSource", out var recoveryFlag).ShouldBeTrue();
        recoveryFlag.GetBoolean().ShouldBeTrue();
        body.RootElement.GetProperty("expectedSourceSha").GetString().ShouldBe(sha);
        body.RootElement.GetProperty("reviewEvidenceId").GetGuid().ShouldBe(review);
        body.RootElement.TryGetProperty("adoptFromTaskId", out _).ShouldBeFalse();
        http.Calls.ShouldNotContain(call => call.Method == "POST" && call.Path.EndsWith("/land", StringComparison.Ordinal));
    }

    [Test]
    public async Task C675_StatusPrintsReviewEvidenceOfAReviewTask()
    {
        var review = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var evidence = Guid.NewGuid();
        var sha = new string('d', 40);
        await using var server = LandApiStub.Compatible(new string('a', 40),
            taskStatusBody: JsonSerializer.Serialize(new
            {
                summary = new { id = review, status = "Succeeded", title = "review", kind = "Worker",
                    role = "Review", modelLevel = "High" },
                reviewEvidence = new { id = evidence, subjectTaskId = subject, reviewedSourceSha = sha,
                    reviewedSourceClean = true, reviewedSourceRef = "refs/heads/repair", outcome = "Clean" },
            }));
        var result = await DelegateScriptRunner.RunAsync(server.Url, "status", review.ToString());
        result.ExitCode.ShouldBe(0, result.Output);
        result.Output.ShouldContain($"Review evidence: {evidence}; subject {subject}; reviewed {sha}; clean True; ref refs/heads/repair; outcome Clean");
    }

    [Test]
    public async Task C675_StatusPrintsUncontainedOwnerPatches()
    {
        var owner = Guid.NewGuid();
        var one = new string('1', 40);
        var two = new string('2', 40);
        await using var server = LandApiStub.Compatible(new string('a', 40),
            taskStatusBody: JsonSerializer.Serialize(new
            {
                summary = new { id = owner, status = "Failed", title = "owner", kind = "Worker",
                    role = "Code", modelLevel = "High" },
                landRequest = new { id = Guid.NewGuid(), state = "Completed", requestedAt = DateTime.UtcNow,
                    attempt = 1, noProgressSeconds = 0, recoveryMode = "AdoptReviewedSource",
                    recoveryUncontainedPatches = $"{one},{two}", recoveryPatchesContained = false,
                    notifications = Array.Empty<object>() },
                landing = new { publication = "Landed", operationId = Guid.NewGuid(), cleanup = "Complete",
                    recoveryMode = "AdoptReviewedSource", recoveryUncontainedPatches = $"{one},{two}",
                    recoveryPatchesContained = false },
            }));
        var result = await DelegateScriptRunner.RunAsync(server.Url, "status", owner.ToString());
        result.ExitCode.ShouldBe(0, result.Output);
        result.Output.ShouldContain($"Uncontained owner patches: {one},{two}");
        result.Output.Split("Uncontained owner patches:").Length.ShouldBe(3);
    }
    [Test]
    public async Task C753_FromTaskResolvesSourceAndPostsReviewedRecoveryToV2()
    {
        var owner = Guid.NewGuid();
        var source = Guid.NewGuid();
        var review = Guid.NewGuid();
        var sha = new string('b', 40);
        await using var server = LandApiStub.Compatible(new string('a', 40),
            taskStatusBody: JsonSerializer.Serialize(new { summary = new { id = source } }));

        var result = await DelegateScriptRunner.RunAsync(server.Url, "land", owner.ToString(),
            "--from-task", source.ToString()[..8], "--expected-source-sha", sha,
            "--review-evidence-id", review.ToString());

        result.ExitCode.ShouldBe(0, result.Output);
        server.Requests.Count.ShouldBe(3);
        server.Requests[0].Path.ShouldStartWith("/api/agent-tasks/");
        server.Requests[1].Path.ShouldBe("/api/version");
        server.Requests[2].Path.ShouldEndWith("/land/v2");
        using var json = JsonDocument.Parse(server.Requests[2].Body);
        json.RootElement.GetProperty("adoptFromTaskId").GetGuid().ShouldBe(source);
        json.RootElement.GetProperty("expectedSourceSha").GetString().ShouldBe(sha);
        json.RootElement.GetProperty("reviewEvidenceId").GetGuid().ShouldBe(review);
        server.LegacyLandPosts.ShouldBe(0);
    }

    [Test]
    public async Task C753_InvalidRecoveryArgsSendNoPost()
    {
        await using var server = LandApiStub.Compatible(new string('a', 40));
        var result = await DelegateScriptRunner.RunAsync(server.Url, "land", Guid.NewGuid().ToString(),
            "--recover-reviewed-source", "--expected-source-sha", "abcd", "--review-evidence-id", Guid.NewGuid().ToString());
        result.ExitCode.ShouldBe(1);
        server.Requests.ShouldNotContain(r => r.Method == "POST");
    }

    [Test]
    public async Task C753_StatusPrintsAdoptedSourceAndReviewedSha()
    {
        var owner = Guid.NewGuid();
        var source = Guid.NewGuid();
        var sha = new string('c', 40);
        await using var server = LandApiStub.Compatible(new string('a', 40),
            taskStatusBody: JsonSerializer.Serialize(new
            {
                summary = new { id = owner, status = "Failed", title = "owner", kind = "Worker", role = "Code", modelLevel = "High" },
                landRequest = new { id = Guid.NewGuid(), state = "Completed", requestedAt = DateTime.UtcNow,
                    attempt = 1, noProgressSeconds = 0, expectedSourceSha = sha,
                    recoveryMode = "AdoptReviewedSource", recoveryOwnerStatus = "Failed",
                    recoverySourceTaskId = source, recoverySourceFullRef = "refs/heads/repair",
                    recoveryOwnerRemoteAfterSha = sha, notifications = Array.Empty<object>() },
                landing = new { publication = "Landed", operationId = Guid.NewGuid(), reviewedSha = sha,
                    verifiedSha = sha, remoteSha = sha, cleanup = "Complete", recoveryMode = "AdoptReviewedSource",
                    recoverySourceTaskId = source, recoverySourceFullRef = "refs/heads/repair",
                    recoveryOwnerRemoteBeforeSha = new string('b', 40), recoveryOwnerRemoteAfterSha = sha },
            }));

        var result = await DelegateScriptRunner.RunAsync(server.Url, "status", owner.ToString());

        result.ExitCode.ShouldBe(0, result.Output);
        result.Output.ShouldContain($"Recovery: AdoptReviewedSource; source task {source}");
        result.Output.ShouldContain($"reviewed {sha}");
        result.Output.ShouldContain("Recovery receipt: AdoptReviewedSource");
    }
}
