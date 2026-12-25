using System.Diagnostics;
using System.IO.Abstractions;
using System.Security.AccessControl;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Antiphon.Tests.Application;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-0398 S2. The capability command (Antiphon.Nightly.CapabilityCli, which replaced scripts/capability.ps1 in unit 24 of
/// the 2026-11-22 plan). Most cases use a recording transport. CARD-2125 exercises the staged
/// capability entry point against an owned loopback origin to verify environment and HTTP handler wiring.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[SupportedOSPlatform("windows")]
public sealed class CapabilityScriptTests
{
    private const string Id = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string OtherId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string ThirdId = "cccccccc-cccc-cccc-cccc-cccccccccccc";
    private const string Collection = "/api/delegation-capabilities";
    private const string StoreLockFile = ".capability-script-cap.dpapi.lock";

    [Test]
    [Arguments("oversized")]
    [Arguments("padded")]
    [Arguments("permissions")]
    [Arguments("relative")]
    [Arguments("unc")]
    public async Task Unsafe_operator_file_refuses_before_any_request(string variant)
    {
        using var fixture = new AdminCliFixture();
        var path = fixture.OperatorPath;
        switch (variant)
        {
            case "oversized": File.WriteAllText(path, new string('a', 4097)); break;
            case "padded": File.WriteAllText(path, fixture.OperatorToken + new string(' ', 4096)); break;
            case "permissions":
                if (OperatingSystem.IsWindows())
                {
                    var file = new FileInfo(path);
                    var security = file.GetAccessControl();
                    security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                        FileSystemRights.ReadData, AccessControlType.Allow));
                    file.SetAccessControl(security);
                }
                else
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
                break;
            case "relative": path = Path.GetFileName(path); break;
            case "unc": path = @"\\localhost\antiphon-fixture-missing\operator-token"; break;
        }

        using var origin = LoopbackHttpStub.Start(("/revoke", "{}"));
        var result = await fixture.RunAsync(origin, ["revoke", "--id", Id], fixture.Store, path);
        origin.RequestHeaders.Count.ShouldBe(0, "an unsafe operator path or file must stop before HTTP");
        result.Exit.ShouldBe(1);
        result.Error.Contains("ANTIPHON_OPERATOR_TOKEN_FILE", StringComparison.Ordinal).ShouldBeTrue();
        fixture.AssertSafeOutput(result);
    }

    [Test]
    [Arguments("wrong-name")]
    [Arguments("wrong-name-case")]
    [Arguments("wrong-id")]
    [Arguments("case-collision")]
    [Arguments("roots-object-element")]
    [Arguments("roots-not-array")]
    public void Untrusted_mutation_response_preserves_the_existing_blob(string variant)
    {
        using var fixture = new AdminCliFixture();
        const string name = "script-cap";
        var canary = NewCanary();
        var root = fixture.Root;
        var existing = variant switch { "wrong-name" => "other-cap", "case-collision" => "Script-Cap", _ => name };
        var blob = Path.Combine(fixture.Store, existing + ".dpapi");
        byte[] previous = [1, 2, 3];
        File.WriteAllBytes(blob, previous);
        var answerName = variant switch { "wrong-name" => existing, "wrong-name-case" => "Script-Cap", _ => name };
        var response = JsonNode.Parse(Issued(canary, answerName, root))!.AsObject();
        switch (variant)
        {
            case "wrong-id": response["id"] = Guid.NewGuid().ToString("D"); break;
            case "roots-object-element": response["roots"] = new JsonArray(new JsonObject { ["credential"] = canary }); break;
            case "roots-not-array": response["roots"] = new JsonObject { ["credential"] = canary }; break;
        }
        var http = new RecordingOperatorHttp(call => call.Method == "GET" ? new(200, ActiveGrant(name, root)) : new(200, response.ToJsonString()));
        var writes = 0;
        var result = Run(http, fixture.Store, fixture.OperatorPath, _ => { writes++; return [9]; }, "rotate", "--name", name);

        fixture.AssertSafeOutput(result, canary);
        result.Exit.ShouldBe(1, "an untrusted mutation response or case-colliding destination must be refused");
        result.Output.ShouldBeEmpty();
        writes.ShouldBe(0, "validate before calling DPAPI");
        http.Calls.Count(call => call.Method == "POST").ShouldBe(variant == "case-collision" ? 0 : 1);
        File.ReadAllBytes(blob).ShouldBe(previous);
        var expectedFiles = new[] { "unused-fixture.dpapi", existing + ".dpapi", StoreLockFile };
        Directory.EnumerateFiles(fixture.Store).Select(Path.GetFileName).Order().ShouldBe(expectedFiles.Order(),
            "only the existing blobs and the credential-free store lock may remain");
    }

    [Test]
    [Arguments("location")]
    [Arguments("roots")]
    [Arguments("unicode")]
    public void Issue_refuses_a_mismatched_location_or_malformed_roots(string variant)
    {
        using var fixture = new AdminCliFixture();
        const string name = "script-cap";
        var canary = NewCanary();
        var response = JsonNode.Parse(Issued(canary, name, fixture.Root))!.AsObject();
        if (variant == "roots")
            response["roots"] = new JsonArray(new JsonObject { ["credential"] = canary });
        var body = response.ToJsonString();
        if (variant == "unicode")
        {
            var encodedRoot = JsonSerializer.Serialize(fixture.Root);
            body.Contains(encodedRoot, StringComparison.Ordinal).ShouldBeTrue("the fixture must replace a root string");
            body = body.Replace(encodedRoot, "\"/\\uD800\"", StringComparison.Ordinal);
        }
        var http = new RecordingOperatorHttp(_ => new(201, body)
        {
            Location = Collection + "/" + (variant == "location" ? OtherId : Id),
        });
        var result = Run(http, fixture.Store, fixture.OperatorPath, _ => throw new InvalidOperationException("invalid data reached DPAPI"),
            "issue", "--name", name, "--roots", fixture.Root);
        fixture.AssertSafeOutput(result, canary);
        result.Exit.ShouldBe(1);
        result.Output.ShouldBeEmpty();
        Directory.EnumerateFileSystemEntries(fixture.Store).Select(Path.GetFileName).Order()
            .ShouldBe(new[] { StoreLockFile, "unused-fixture.dpapi" }.Order(),
                "invalid responses must not publish a bearer or leave temporary files");
    }

    [Test]
    public async Task issue_does_not_print_the_token_and_dpapi_round_trips()
    {
        if (!OperatingSystem.IsWindows())
            Skip.Test("CARD-1811: Windows DPAPI (ProtectedData CurrentUser) round trip; required on Windows, excluded from the Linux rc profile.");
        using var fixture = new AdminCliFixture();
        var issued = NewCanary();
        var rotated = NewCanary();
        const string name = "script-cap";
        using var issueOrigin = LoopbackHttpStub.Start((Collection, new LoopbackHttpStub.Response(201,
            Issued(issued, name, fixture.Root), Collection + "/" + Id)));
        var issue = await fixture.RunAsync(issueOrigin, "issue", "--name", name, "--roots", fixture.Root);
        issue.Exit.ShouldBe(0, "the staged Windows CLI must issue and persist a DPAPI blob");
        fixture.AssertSafeOutput(issue, issued);
        var blob = Path.Combine(fixture.Store, name + ".dpapi");
        issue.Output.ShouldContain("Issued capability 'script-cap' stored at " + blob);
        issue.Output.ShouldContain("Roots: " + fixture.Root);
        AssertNativeBlob(blob, issued);

        using var rotateOrigin = LoopbackHttpStub.Start(
            (Collection, ActiveGrant(name, fixture.Root)),
            ("/rotate", new LoopbackHttpStub.Response(200, Issued(rotated, name, fixture.Root))));
        var rotate = await fixture.RunAsync(rotateOrigin, "rotate", "--name", "SCRIPT-CAP");
        rotate.Exit.ShouldBe(0, "the staged Windows CLI must replace the DPAPI blob");
        fixture.AssertSafeOutput(rotate, issued, rotated);
        rotate.Output.ShouldContain("Rotated capability 'script-cap' stored at " + blob);
        AssertNativeBlob(blob, rotated);
        Directory.EnumerateFiles(fixture.Store, "*.lock").Select(Path.GetFileName).ToArray().ShouldBe(new[] { StoreLockFile });

        var requests = rotateOrigin.RequestHeaders;
        requests.Count.ShouldBe(2);
        AssertRequest(requests[0], "GET " + Collection, null);
        AssertRequest(requests[1], $"POST {Collection}/{Id}/rotate", fixture.OperatorToken);
        AssertRequest(issueOrigin.RequestHeaders.Single(), "POST " + Collection, fixture.OperatorToken);

        using var writeFailure = LoopbackHttpStub.Start((Collection, new LoopbackHttpStub.Response(201,
            Issued(issued, name, fixture.Root), Collection + "/" + Id)));
        var failureStore = Directory.CreateDirectory(Path.Combine(fixture.Root, "failed-store")).FullName;
        var occupied = Directory.CreateDirectory(Path.Combine(failureStore, name + ".dpapi")).FullName;
        var marker = Path.Combine(occupied, "fixture-marker");
        File.WriteAllText(marker, "fixture");
        var storeFailure = await fixture.RunAsync(writeFailure, ["issue", "--name", name, "--roots", fixture.Root], failureStore);
        storeFailure.Exit.ShouldBe(1, "a local DPAPI store failure must be a safe refusal");
        fixture.AssertSafeOutput(storeFailure, issued, rotated, occupied);
        storeFailure.Error.Contains("rotate", StringComparison.OrdinalIgnoreCase).ShouldBeTrue("offer explicit recovery after a successful POST");
        writeFailure.RequestHeaders.Count.ShouldBe(1, "a failed local store write must never replay issuance");
        File.ReadAllText(marker).ShouldBe("fixture");
    }

    [Test]
    public async Task Mutations_send_only_the_operator_file_credential()
    {
        using var fixture = new AdminCliFixture();
        var grant = Metadata("script-cap", fixture.Root);
        var revoked = Metadata("script-cap", fixture.Root, revokedAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        using var revoke = LoopbackHttpStub.Start(($"/{Id}", revoked), ($"/{Id}/revoke", revoked));
        var run = await fixture.RunAsync(revoke, "revoke", "--id", Id);
        run.Exit.ShouldBe(0, "portable revoke must reach its configured origin");
        revoke.RequestHeaders.Count.ShouldBe(3);
        AssertRequest(revoke.RequestHeaders[0], $"GET {Collection}/{Id}", null);
        AssertRequest(revoke.RequestHeaders[1], $"POST {Collection}/{Id}/revoke", fixture.OperatorToken);
        AssertRequest(revoke.RequestHeaders[2], $"GET {Collection}/{Id}", null);
        fixture.AssertSafeOutput(run);

        using var lookup = LoopbackHttpStub.Start((Collection, "[" + grant + "]"),
            ($"/{Id}/revoke", revoked), ($"/{Id}", revoked));
        var byName = await fixture.RunAsync(lookup, "revoke", "--name", "script-cap");
        byName.Exit.ShouldBe(0);
        var requests = lookup.RequestHeaders;
        requests.Count.ShouldBe(3);
        AssertRequest(requests[0], "GET " + Collection, null);
        AssertRequest(requests[1], $"POST {Collection}/{Id}/revoke", fixture.OperatorToken);
        AssertRequest(requests[2], $"GET {Collection}/{Id}", null);

        File.Delete(fixture.OperatorPath);
        using var listOrigin = LoopbackHttpStub.Start((Collection, ActiveGrant("script-cap", fixture.Root)));
        var list = await fixture.RunAsync(listOrigin, "list");
        list.Exit.ShouldBe(0, "portable list must work with no operator file");
        AssertRequest(listOrigin.RequestHeaders.Single(), "GET " + Collection, null);
        fixture.AssertSafeOutput(byName);
        fixture.AssertSafeOutput(list);
    }

    [Test]
    public async Task Missing_operator_file_refuses_before_lookup_or_mutation()
    {
        using var fixture = new AdminCliFixture();
        File.Delete(fixture.OperatorPath);
        using var origin = LoopbackHttpStub.Start(
            (Collection, ActiveGrant("script-cap", fixture.Root)), ($"/{Id}/revoke", Metadata("script-cap", fixture.Root)));
        await AssertNoNetworkAsync(["revoke", "--name", "script-cap"]);
        fixture.WriteOperatorFile("  \n");
        await AssertNoNetworkAsync(["revoke", "--id", Id]);
        File.WriteAllText(fixture.OperatorPath, fixture.OperatorToken);
        using (File.Open(fixture.OperatorPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await AssertNoNetworkAsync(["revoke", "--name", "script-cap"]);

        if (OperatingSystem.IsWindows())
        {
            File.Delete(fixture.OperatorPath);
            await AssertNoNetworkAsync(["issue", "--name", "script-cap", "--roots", fixture.Root]);
            await AssertNoNetworkAsync(["rotate", "--name", "script-cap"]);
        }

        async Task AssertNoNetworkAsync(string[] args)
        {
            var result = await fixture.RunAsync(origin, args);
            origin.RequestHeaders.Count.ShouldBe(0, "an unavailable operator file must stop before any HTTP request");
            result.Exit.ShouldBe(1);
            fixture.AssertSafeOutput(result);
            result.Error.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(1);
            result.Error.Contains("ANTIPHON_OPERATOR_TOKEN_FILE", StringComparison.Ordinal).ShouldBeTrue("operator file recovery hint");
        }
    }

    [Test]
    public async Task Credential_bearing_failures_omit_bearers()
    {
        using var fixture = new AdminCliFixture();
        var echoed = NewCanary();
        using var target = LoopbackHttpStub.Start(("*", """{"name":"script-cap"}"""));
        var refusal = $$"""{"code":"operator_token_required","detail":"{{echoed}} {{fixture.OperatorToken}}"}""";
        var detail = ($"/{Id}", Metadata("script-cap", fixture.Root));
        using var redirect = LoopbackHttpStub.Start(detail, ("/revoke", new LoopbackHttpStub.Response(307, refusal, target.BaseUrl + "/target")));
        var redirected = await fixture.RunAsync(redirect, "revoke", "--id", Id);
        target.RequestHeaders.Count.ShouldBe(0, "the HTTP transport must never follow a credential-bearing redirect");
        redirected.Exit.ShouldBe(1);
        fixture.AssertSafeOutput(redirected, echoed);
        redirect.RequestHeaders.Count.ShouldBe(2);
        AssertRequest(redirect.RequestHeaders[0], $"GET {Collection}/{Id}", null);

        foreach (var (status, body) in new[] { (403, refusal), (200, refusal + echoed) })
        {
            using var origin = LoopbackHttpStub.Start(detail, ("/revoke", new LoopbackHttpStub.Response(status, body)));
            var rejected = await fixture.RunAsync(origin, "revoke", "--id", Id);
            fixture.AssertSafeOutput(rejected, echoed);
            rejected.Exit.ShouldBe(1);
            origin.RequestHeaders.Count.ShouldBe(2, "the lookup and just one mutation must reach the origin");
            if (status == 403)
            {
                (rejected.Error.Contains("ANTIPHON_API", StringComparison.Ordinal)
                    && rejected.Error.Contains("credential", StringComparison.OrdinalIgnoreCase))
                    .ShouldBeTrue("give fixed operator-credential recovery guidance");
            }
        }

        using var lookup = LoopbackHttpStub.Start(("*", new LoopbackHttpStub.Response(503, refusal)));
        var refusedLookup = await fixture.RunAsync(lookup, "revoke", "--name", "script-cap");
        fixture.AssertSafeOutput(refusedLookup, echoed);
        refusedLookup.Exit.ShouldBe(1);
        AssertRequest(lookup.RequestHeaders.Single(), "GET /api/delegation-capabilities", null);
        Directory.EnumerateFileSystemEntries(fixture.Store).Count().ShouldBe(1, "only the fixture blob may remain");
    }

    [Test]
    public void error_paths_never_contain_the_token()
    {
        const string lockFile = ".capability-err-cap.dpapi.lock";
        var canary = NewCanary();
        using var fixture = new AdminCliFixture();
        using var store = new CapabilityTempDir("cap-store");
        using var root = new CapabilityTempDir("cap-root");
        string[] args = ["issue", "--name", "err-cap", "--roots", root.Path];
        var http = new RecordingOperatorHttp(_ => new(422, $$"""{"detail":"{{canary}} AllowedRoots"}"""));
        var run = Run(http, store.Path, fixture.OperatorPath, _ => throw new InvalidOperationException("nothing is sealed on a refusal"), args);

        run.Exit.ShouldBe(1);
        fixture.AssertSafeOutput(run, canary);
        run.All.ShouldNotContain("AllowedRoots");
        run.Error.Trim().ShouldBe("Capability issue failed (HTTP 422).");
        Directory.EnumerateFileSystemEntries(store.Path).Select(Path.GetFileName).ShouldBe(new[] { lockFile });

        var tokenless = new RecordingOperatorHttp(_ => new(201, Issued("", "err-cap", root.Path)) { Location = Collection + "/" + Id });
        var missing = Run(tokenless, store.Path, fixture.OperatorPath, _ => throw new InvalidOperationException("nothing to seal"), args);
        missing.Exit.ShouldBe(1);
        fixture.AssertSafeOutput(missing, canary);
        missing.Error.Trim().ShouldBe("Capability response did not include a bearer. Check the grant with capability list, then rotate or revoke it to recover.");

        var transportFailure = new RecordingOperatorHttp(_ => throw new HttpRequestException($"{canary} {fixture.OperatorToken} {fixture.OperatorPath}"));
        var disconnected = Run(transportFailure, store.Path, fixture.OperatorPath, _ => throw new InvalidOperationException("nothing to seal"), args);
        disconnected.Exit.ShouldBe(1);
        fixture.AssertSafeOutput(disconnected, canary);
        disconnected.Error.Trim().ShouldBe("Capability issue request failed. Check the grant with capability list before retrying.");
        var attempt = transportFailure.Calls.Single();
        (attempt.Method == "POST" && attempt.Headers.Count == 1
            && attempt.Headers.TryGetValue(OperatorApi.OperatorTokenHeader, out var value) && value == fixture.OperatorToken)
            .ShouldBeTrue("the failing transport must receive the operator credential once");
        Directory.EnumerateFileSystemEntries(store.Path).Select(Path.GetFileName).ShouldBe(new[] { lockFile });
    }

    /// <summary>
    /// CARD-1811: ProtectedData is Windows-only, so the DPAPI case skips off Windows before it runs the capability command and
    /// the Linux rc profile excludes exactly that method. The error-path sibling stays required on every platform.
    /// </summary>
    [Test]
    public async Task C1811_Dpapi_case_is_windows_required_and_linux_excluded()
    {
        var policyPath = Path.Combine(DelegateScriptRunner.RepoRoot, "tests", "test-execution-policy.json");
        using var policy = JsonDocument.Parse(await File.ReadAllTextAsync(policyPath));
        var rows = policy.RootElement.GetProperty("profiles").GetProperty("rc").GetProperty("exclusions")
            .EnumerateArray()
            .Where(row => row.GetProperty("class").GetString() == nameof(CapabilityScriptTests))
            .ToArray();
        rows.Length.ShouldBe(1, "one rc exclusion row for CapabilityScriptTests");
        var row = rows[0];
        row.GetProperty("suite").GetString().ShouldBe("operator-cli");
        row.GetProperty("platform").GetString().ShouldBe("linux");
        row.GetProperty("methods").EnumerateArray().Select(method => method.GetString()).ToArray()
            .ShouldBe([nameof(issue_does_not_print_the_token_and_dpapi_round_trips)]);
        row.GetProperty("reason").GetString().ShouldNotStartWith("Linux-only by construction:");
        row.GetProperty("owner").GetString().ShouldBe("CARD-1811");

        if (OperatingSystem.IsWindows())
            return; // The DPAPI case itself is the Windows witness.

        var skip = await Should.ThrowAsync<SkipTestException>(issue_does_not_print_the_token_and_dpapi_round_trips());
        skip.Message.ShouldContain("DPAPI");
    }

    [Test]
    public void Without_a_protector_issue_and_rotate_refuse_before_any_request()
    {
        File.ReadAllBytes(Path.Combine(DelegateScriptRunner.RepoRoot, "scripts", "lib", "Antiphon.Nightly", "CapabilityCli.cs")).ShouldAllBe(b => b < 128);
        using var store = new CapabilityTempDir("cap-store");
        var http = new RecordingOperatorHttp(_ => throw new InvalidOperationException("no request is sent"));
        foreach (var args in new[] { new[] { "issue", "--name", "n", "--roots", "C:/r" }, new[] { "rotate", "--name", "n" } })
        {
            var run = Run(http, store.Path, null, args);
            run.Exit.ShouldBe(1);
            run.Error.Trim().ShouldBe("capability " + args[0] + " writes a DPAPI-protected token and runs on Windows only.");
        }
        http.Calls.ShouldBeEmpty();
        Directory.EnumerateFileSystemEntries(store.Path).ShouldBeEmpty();
    }

    [Test]
    public void List_prints_each_capability_with_its_state_and_roots()
    {
        var http = new RecordingOperatorHttp(_ => new(200, $$"""
            [{"id":"{{Id}}","name":"alpha","roots":["C:\\a","C:\\b"],"revokedAt":null,"rotatedAt":null},
             {"id":"{{OtherId}}","name":"beta","roots":["C:\\c"],"revokedAt":null,"rotatedAt":"2026-09-05T00:00:00Z"},
             {"id":"{{ThirdId}}","name":"gamma","roots":["/d"],"revokedAt":"2026-09-06T00:00:00Z","rotatedAt":"2026-09-05T00:00:00Z"}]
            """));
        var run = Run(http, "unused", null, "list");
        run.Exit.ShouldBe(0, run.Error);
        run.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).ShouldBe(
        [
            $@"alpha  {Id}  active  roots: C:\a, C:\b",
            $@"beta  {OtherId}  rotated  roots: C:\c",
            $"gamma  {ThirdId}  revoked  roots: /d",
        ]);
        (http.Calls.Single().Method, http.Calls.Single().Path).ShouldBe(("GET", "/api/delegation-capabilities"));

        var empty = Run(new RecordingOperatorHttp(_ => new(200, "[]")), "unused", null, "list");
        empty.Output.Trim().ShouldBe("No delegation capabilities.");

        var canary = NewCanary();
        var malformed = JsonNode.Parse(Metadata("alpha", "/a"))!.AsObject();
        malformed["roots"] = new JsonArray(new JsonObject { ["credential"] = canary });
        var unreliablyTyped = "[" + Metadata("beta", "/b", OtherId) + "," + malformed.ToJsonString() + "]";
        var refused = Run(new RecordingOperatorHttp(_ => new(200, unreliablyTyped)), "unused", null, "list");
        refused.Exit.ShouldBe(1);
        refused.Output.ShouldBeEmpty("validate every row before printing any metadata");
        refused.All.Contains(canary, StringComparison.Ordinal).ShouldBeFalse("refusal must never echo the malformed metadata");
    }

    [Test]
    public void Rotate_by_name_resolves_the_unrevoked_one_and_rewrites_the_blob()
    {
        using var store = new CapabilityTempDir("cap-store");
        var token = NewCanary();
        var sealedExpected = false;
        var blob = Path.Combine(store.Path, "script-cap.dpapi");
        File.WriteAllBytes(blob, [1, 2, 3]);
        var http = new RecordingOperatorHttp(call => call.Method == "GET"
            ? new(200, "[" + Metadata("Script-Cap", store.Path, OtherId, revokedAt: DateTimeOffset.UtcNow.AddDays(-1))
                + "," + Metadata("script-cap", store.Path) + "]")
            : new(200, Issued(token, "script-cap", store.Path)));
        var run = Run(http, store.Path, bytes =>
        {
            sealedExpected = Encoding.UTF8.GetString(bytes) == token;
            return [9, 8, 7];
        }, "rotate", "--name", "SCRIPT-CAP");

        run.Exit.ShouldBe(0, run.Error);
        http.Calls.Select(c => c.Method + " " + c.Path).ShouldBe(["GET /api/delegation-capabilities", "POST /api/delegation-capabilities/" + Id + "/rotate"]);
        http.Calls[1].Body.ShouldBeNull();
        sealedExpected.ShouldBeTrue("the addressed grant's bearer must reach the protector");
        File.ReadAllBytes(blob).ShouldBe(new byte[] { 9, 8, 7 });
        run.Output.Trim().ShouldBe("Rotated capability 'script-cap' stored at " + blob);
        run.All.Contains(token, StringComparison.Ordinal).ShouldBeFalse("the rotated bearer must remain private");
    }

    [Test]
    [Arguments("active")]
    [Arguments("future")]
    [Arguments("future-without-date")]
    [Arguments("future-post-with-get-date")]
    [Arguments("future-get-with-post-date")]
    [Arguments("past")]
    [Arguments("before-creation")]
    [Arguments("previously-revoked-now-active")]
    public async Task Revoke_requires_a_plausible_revocation_timestamp(string state)
    {
        using var fixture = new AdminCliFixture();
        var serverNow = new DateTimeOffset(2026, 9, 3, 0, 0, 0, TimeSpan.Zero);
        var grant = JsonNode.Parse(Metadata("script-cap", fixture.Root))!.AsObject();
        grant["createdAt"] = serverNow.AddDays(-1);
        var active = grant.ToJsonString();
        var revoked = Receipt(serverNow);
        var future = Receipt(new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero));
        var beyondTolerance = Receipt(serverNow.AddMinutes(5).AddSeconds(1));
        var (post, persisted, postDate, getDate) = state switch
        {
            "active" => (active, revoked, (DateTimeOffset?)serverNow, (DateTimeOffset?)serverNow),
            "future" => (future, future, serverNow, serverNow),
            "future-without-date" => (future, future, null, null),
            "future-post-with-get-date" => (beyondTolerance, revoked, null, serverNow),
            "future-get-with-post-date" => (revoked, beyondTolerance, serverNow, null),
            "past" => (Receipt(DateTimeOffset.MinValue), revoked, serverNow, serverNow),
            "before-creation" => (Receipt(serverNow.AddDays(-2)), revoked, serverNow, serverNow),
            "previously-revoked-now-active" => (revoked, active, serverNow, serverNow),
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };
        var initial = state == "previously-revoked-now-active" ? revoked : active;
        using var origin = LoopbackHttpStub.Start((Collection, "[" + initial + "]"),
            ($"/{Id}/revoke", new LoopbackHttpStub.Response(200, post) { Date = postDate }),
            ($"/{Id}", new LoopbackHttpStub.Response(200, persisted) { Date = getDate }));
        var run = await fixture.RunAsync(origin, "revoke", "--name", "script-cap");

        fixture.AssertSafeOutput(run);
        AssertRevokeUnconfirmed(run);
        AssertRevokeRequests(origin, fixture);

        string Receipt(DateTimeOffset revokedAt)
        {
            var response = grant.DeepClone().AsObject();
            response["revokedAt"] = revokedAt;
            return response.ToJsonString();
        }
    }

    [Test]
    public void Revoke_refuses_a_revocation_time_before_the_active_lookup()
    {
        using var fixture = new AdminCliFixture();
        var now = DateTimeOffset.UtcNow;
        var grant = JsonNode.Parse(Metadata("script-cap", fixture.Root))!.AsObject();
        grant["createdAt"] = now.AddDays(-2);
        var active = grant.ToJsonString();
        grant["revokedAt"] = now.AddDays(-1);
        var historicalRevocation = grant.ToJsonString();
        var http = new RecordingOperatorHttp(call => new(200, call.Method == "GET" ? active : historicalRevocation));
        var result = Run(http, fixture.Store, fixture.OperatorPath, null, "revoke", "--id", Id);

        fixture.AssertSafeOutput(result);
        AssertRevokeUnconfirmed(result);
        http.Calls.Select(call => call.Method).ShouldBe(["GET", "POST", "GET"]);
    }

    [Test]
    [Arguments("unreadable")]
    [Arguments("wrong-id")]
    [Arguments("wrong-name")]
    public void Revoke_refuses_an_unreadable_or_mismatched_confirmation(string variant)
    {
        using var fixture = new AdminCliFixture();
        const string name = "script-cap";
        var canary = NewCanary();
        var revokedAt = DateTimeOffset.UtcNow;
        var active = Metadata(name, fixture.Root);
        var receipt = Metadata(name, fixture.Root, revokedAt: revokedAt);
        var confirmation = variant switch
        {
            "unreadable" => new NightlyReportHttpResponse(503, JsonSerializer.Serialize(new { detail = canary })),
            "wrong-id" => new NightlyReportHttpResponse(200, Metadata(name, fixture.Root, OtherId, revokedAt)),
            _ => new NightlyReportHttpResponse(200, Metadata("other-cap", fixture.Root, revokedAt: revokedAt)),
        };
        var posted = false;
        var http = new RecordingOperatorHttp(call =>
        {
            if (call.Method == "POST")
            {
                posted = true;
                return new(200, receipt);
            }
            return posted ? confirmation : new(200, active);
        });

        var result = Run(http, fixture.Store, fixture.OperatorPath, null, "revoke", "--id", Id);

        fixture.AssertSafeOutput(result, canary);
        AssertRevokeUnconfirmed(result);
        http.Calls.Select(call => (call.Method, call.Path)).ShouldBe([
            ("GET", Collection + "/" + Id), ("POST", Collection + "/" + Id + "/revoke"), ("GET", Collection + "/" + Id),
        ]);
        http.Calls[2].Headers.ShouldBeEmpty();
    }

    [Test]
    [Arguments(-10, false)]
    [Arguments(-10, true)]
    [Arguments(10, true)]
    public async Task Revoke_confirmation_uses_persisted_state_with_clock_skew(int clientMinutesAhead, bool persistedRevocation)
    {
        using var fixture = new AdminCliFixture();
        const string name = "script-cap";
        var clientNow = DateTimeOffset.UtcNow;
        var serverNow = clientNow.AddMinutes(-clientMinutesAhead);
        var active = JsonNode.Parse(Metadata(name, fixture.Root))!.AsObject();
        active["createdAt"] = serverNow.AddDays(-2);
        var receipt = active.DeepClone().AsObject();
        receipt["revokedAt"] = serverNow;
        using var origin = LoopbackHttpStub.Start((Collection, "[" + active.ToJsonString() + "]"),
            ($"/{Id}/revoke", new LoopbackHttpStub.Response(200, receipt.ToJsonString()) { Date = serverNow }),
            ($"/{Id}", new LoopbackHttpStub.Response(200, (persistedRevocation ? receipt : active).ToJsonString()) { Date = serverNow }));

        var result = await fixture.RunAsync(origin, "revoke", "--name", name);

        fixture.AssertSafeOutput(result);
        result.Exit.ShouldBe(persistedRevocation ? 0 : 1, "the persisted grant state decides confirmation despite clock skew");
        if (persistedRevocation)
        {
            result.Output.Trim().ShouldBe("Revoked capability 'script-cap'");
            result.Error.ShouldBeEmpty();
        }
        else
        {
            AssertRevokeUnconfirmed(result);
        }
        AssertRevokeRequests(origin, fixture);
    }

    [Test]
    public void Issue_refuses_a_returned_root_containing_the_bearer()
    {
        using var fixture = new AdminCliFixture();
        var canary = NewCanary();
        var http = new RecordingOperatorHttp(_ => new(201, Issued(canary, "script-cap", Path.Combine(fixture.Root, canary)))
        {
            Location = Collection + "/" + Id,
        });
        var writes = 0;
        var run = Run(http, fixture.Store, fixture.OperatorPath, _ => { writes++; return [9]; },
            "issue", "--name", "script-cap", "--roots", fixture.Root);

        fixture.AssertSafeOutput(run, canary);
        run.Exit.ShouldBe(1);
        run.Output.ShouldBeEmpty();
        writes.ShouldBe(0, "validate the issued roots before protecting the bearer");
        File.Exists(Path.Combine(fixture.Store, "script-cap.dpapi")).ShouldBeFalse();
    }

    [Test]
    public void Issue_accepts_server_normalized_roots_but_prints_the_submitted_roots()
    {
        using var fixture = new AdminCliFixture();
        const string submitted = "/srv/checkouts/./demo/../project";
        const string normalized = "/srv/checkouts/project";
        var canary = NewCanary();
        var http = new RecordingOperatorHttp(_ => new(201, Issued(canary, "script-cap", normalized))
        {
            Location = Collection + "/" + Id,
        });
        var run = Run(http, fixture.Store, fixture.OperatorPath, _ => [9],
            "issue", "--name", "script-cap", "--roots", submitted + "," + normalized);

        fixture.AssertSafeOutput(run, canary);
        run.Exit.ShouldBe(0);
        run.Output.ShouldContain("Roots: " + submitted + ", " + normalized);
        File.ReadAllBytes(Path.Combine(fixture.Store, "script-cap.dpapi")).ShouldBe(new byte[] { 9 });
    }

    [Test]
    public void Rotate_refuses_a_non_hex_bearer_without_replacing_the_blob()
    {
        using var fixture = new AdminCliFixture();
        var invalid = new string('g', 64);
        var blob = Path.Combine(fixture.Store, "script-cap.dpapi");
        File.WriteAllBytes(blob, [1, 2, 3]);
        var http = new RecordingOperatorHttp(call => call.Method == "GET"
            ? new(200, ActiveGrant("script-cap", fixture.Root)) : new(200, Issued(invalid, "script-cap", fixture.Root)));
        var writes = 0;
        var run = Run(http, fixture.Store, fixture.OperatorPath, _ => { writes++; return [9]; }, "rotate", "--name", "script-cap");

        fixture.AssertSafeOutput(run, invalid);
        run.Exit.ShouldBe(1, "only the issuer's 64 lowercase hex digits may replace the installed bearer");
        writes.ShouldBe(0);
        File.ReadAllBytes(blob).ShouldBe(new byte[] { 1, 2, 3 });
    }

    [Test]
    public async Task Overlapping_rotations_install_the_newer_bearer()
    {
        using var fixture = new AdminCliFixture();
        var older = NewCanary();
        var newer = NewCanary();
        var blob = Path.Combine(fixture.Store, "script-cap.dpapi");
        File.WriteAllBytes(blob, [0]);
        var olderSealing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newerLookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseOlder = new ManualResetEventSlim();
        var firstHttp = new RecordingOperatorHttp(call => call.Method == "GET"
            ? new(200, ActiveGrant("script-cap", fixture.Root)) : new(200, Issued(older, "script-cap", fixture.Root)));
        var secondHttp = new RecordingOperatorHttp(call =>
        {
            if (call.Method != "GET") return new(200, Issued(newer, "script-cap", fixture.Root));
            newerLookup.TrySetResult();
            return new(200, Metadata("script-cap", fixture.Root));
        });
        var first = Task.Run(() => Run(firstHttp, fixture.Store, fixture.OperatorPath, bytes =>
        {
            (Encoding.ASCII.GetString(bytes) == older).ShouldBeTrue("first protector must receive the older bearer");
            olderSealing.TrySetResult();
            releaseOlder.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue("test must release the older publication");
            return [1];
        }, "rotate", "--name", "script-cap"));
        Task<BoardCommandRun.Result>? second = null;
        try
        {
            await olderSealing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = Task.Run(() => Run(secondHttp, Path.Combine(fixture.Store, "."), fixture.OperatorPath, bytes =>
            {
                (Encoding.ASCII.GetString(bytes) == newer).ShouldBeTrue("second protector must receive the newer bearer");
                return [2];
            }, "rotate", "--id", Id));
            await newerLookup.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            releaseOlder.Set();
            await first;
            if (second is not null) await second;
        }

        fixture.AssertSafeOutput(first.Result, older, newer);
        fixture.AssertSafeOutput(second!.Result, older, newer);
        first.Result.Exit.ShouldBe(0);
        second.Result.Exit.ShouldBe(0);
        File.ReadAllBytes(blob).ShouldBe(new byte[] { 2 }, "the newer bearer must remain installed");
    }

    [Test]
    public async Task Pending_issue_does_not_hold_the_lock_for_a_different_destination()
    {
        using var fixture = new AdminCliFixture();
        var firstBearer = NewCanary();
        var secondBearer = NewCanary();
        var firstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondContended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseIssue = new ManualResetEventSlim();
        var firstHttp = new RecordingOperatorHttp(_ =>
        {
            firstRequest.TrySetResult();
            if (!releaseIssue.Wait(TimeSpan.FromSeconds(5)))
                throw new System.TimeoutException("test must release the first issue response");
            return new(201, Issued(firstBearer, "first-cap", fixture.Root)) { Location = Collection + "/" + Id };
        });
        var secondHttp = new RecordingOperatorHttp(_ => new(201, Issued(secondBearer, "second-cap", fixture.Root, OtherId))
            { Location = Collection + "/" + OtherId });
        var first = Task.Run(() => Run(firstHttp, fixture.Store, fixture.OperatorPath, _ => [1],
            "issue", "--name", "first-cap", "--roots", fixture.Root));
        Task<BoardCommandRun.Result>? second = null;
        try
        {
            await firstRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var files = new ContentionObservingFileSystem(() => secondContended.TrySetResult());
            second = Task.Run(() => BoardCommandRun.Run(host => CapabilityCli.Run(
                CapabilityCliOptions.Parse(["issue", "--name", "second-cap", "--roots", fixture.Root], BoardCommandRun.Api, fixture.Store),
                host, files, secondHttp.Transport, fixture.OperatorPath, _ => [2])));
            var finished = await Task.WhenAny(second, secondContended.Task).WaitAsync(TimeSpan.FromSeconds(5));
            finished.ShouldBeSameAs(second, "a pending issue must not hold the destination lock for a different grant");
            second.Result.Exit.ShouldBe(0);
            File.ReadAllBytes(Path.Combine(fixture.Store, "second-cap.dpapi")).ShouldBe(new byte[] { 2 });
            first.IsCompleted.ShouldBeFalse("the second grant must publish while the first response is held");
        }
        finally
        {
            releaseIssue.Set();
            if (second is null) await first;
            else await Task.WhenAll(first, second);
        }

        fixture.AssertSafeOutput(first.Result, firstBearer, secondBearer);
        fixture.AssertSafeOutput(second!.Result, firstBearer, secondBearer);
        first.Result.Exit.ShouldBe(0);
        File.ReadAllBytes(Path.Combine(fixture.Store, "first-cap.dpapi")).ShouldBe(new byte[] { 1 });
        secondHttp.Calls.Single().Method.ShouldBe("POST");
    }

    [Test]
    public Task Rotate_waits_for_issue_to_publish_and_installs_the_newer_bearer() => AssertRotationWaitsForIssueAsync(byName: false);

    [Test]
    public Task Rotate_by_name_waits_for_pending_issue_before_lookup() => AssertRotationWaitsForIssueAsync(byName: true);

    private static async Task AssertRotationWaitsForIssueAsync(bool byName)
    {
        using var fixture = new AdminCliFixture();
        const string name = "script-cap";
        var issued = NewCanary();
        var rotated = NewCanary();
        var blob = Path.Combine(fixture.Store, name + ".dpapi");
        var issuePending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rotateContended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseIssue = new ManualResetEventSlim();
        var issueHttp = new RecordingOperatorHttp(_ =>
        {
            issuePending.TrySetResult();
            if (!releaseIssue.Wait(TimeSpan.FromSeconds(5)))
                throw new System.TimeoutException("test must release the issue response");
            return new(201, Issued(issued, name, fixture.Root)) { Location = Collection + "/" + Id };
        });
        var issuePublishedBeforeRotate = false;
        var rotateHttp = new RecordingOperatorHttp(call =>
        {
            if (call.Method == "GET")
                return new(200, byName ? (File.Exists(blob) ? ActiveGrant(name, fixture.Root) : "[]") : Metadata(name, fixture.Root));
            issuePublishedBeforeRotate = File.Exists(blob) && File.ReadAllBytes(blob).SequenceEqual(new byte[] { 1 });
            return new(200, Issued(rotated, name, fixture.Root));
        });
        var issue = Task.Run(() => Run(issueHttp, fixture.Store, fixture.OperatorPath, bytes =>
        {
            (Encoding.ASCII.GetString(bytes) == issued).ShouldBeTrue("issue must protect the issued bearer");
            return [1];
        }, "issue", "--name", name, "--roots", fixture.Root));
        Task<BoardCommandRun.Result>? rotate = null;
        try
        {
            await issuePending.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var files = new ContentionObservingFileSystem(() => rotateContended.TrySetResult());
            string[] args = byName ? ["rotate", "--name", "SCRIPT-CAP"] : ["rotate", "--id", Id];
            rotate = Task.Run(() => BoardCommandRun.Run(host => CapabilityCli.Run(
                CapabilityCliOptions.Parse(args, BoardCommandRun.Api, Path.Combine(fixture.Store, ".")),
                host, files, rotateHttp.Transport, fixture.OperatorPath, bytes =>
                {
                    (Encoding.ASCII.GetString(bytes) == rotated).ShouldBeTrue("rotate must protect the replacement bearer");
                    return [2];
                })));
            // The fake issue response stays held until rotation encounters the real lock or finishes without it.
            await Task.WhenAny(rotateContended.Task, rotate).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseIssue.Set();
            if (rotate is null) await issue;
            else await Task.WhenAll(issue, rotate);
        }

        fixture.AssertSafeOutput(issue.Result, issued, rotated);
        fixture.AssertSafeOutput(rotate!.Result, issued, rotated);
        issue.Result.Exit.ShouldBe(0);
        rotate.Result.Exit.ShouldBe(0, rotate.Result.Error);
        File.ReadAllBytes(blob).ShouldBe(new byte[] { 2 }, "the replacement bearer must remain installed after issue returns");
        rotateContended.Task.IsCompletedSuccessfully.ShouldBeTrue("rotation must wait while the issue response is held");
        issuePublishedBeforeRotate.ShouldBeTrue("rotation must post only after issuance publishes its bearer");
    }

    [Test]
    public void Revoke_by_id_posts_once_and_an_unknown_or_ambiguous_name_is_refused()
    {
        DateTimeOffset? revokedAt = null;
        var http = new RecordingOperatorHttp(call =>
        {
            if (call.Method == "POST") revokedAt = DateTimeOffset.UtcNow;
            return new(200, Metadata("gone", "/test", revokedAt: revokedAt));
        });
        var revoke = Run(http, "unused", null, "revoke", "--id", Id);
        revoke.Exit.ShouldBe(0, revoke.Error);
        revoke.Output.Trim().ShouldBe("Revoked capability 'gone'");
        http.Calls.Select(call => (call.Method, call.Path)).ShouldBe([
            ("GET", Collection + "/" + Id), ("POST", Collection + "/" + Id + "/revoke"), ("GET", Collection + "/" + Id),
        ]);
        http.Calls[0].Headers.ShouldBeEmpty();
        http.Calls[2].Headers.ShouldBeEmpty();

        var historical = Metadata("gone", "/test", revokedAt: DateTimeOffset.UtcNow.AddDays(-1));
        var repeatHttp = new RecordingOperatorHttp(_ => new(200, historical));
        var repeat = Run(repeatHttp, "unused", null, "revoke", "--id", Id);
        repeat.Exit.ShouldBe(0);
        repeat.Output.Trim().ShouldBe("Revoked capability 'gone'");
        repeatHttp.Calls.Select(call => call.Method).ShouldBe(["GET", "POST", "GET"]);
        repeatHttp.Calls[2].Headers.ShouldBeEmpty();

        var rows = new RecordingOperatorHttp(_ => new(200, "[" + Metadata("twin", "/test") + "," + Metadata("twin", "/test", OtherId) + "]"));
        var ambiguous = Run(rows, "unused", null, "revoke", "--name", "twin");
        ambiguous.Exit.ShouldBe(1);
        ambiguous.Error.Trim().ShouldBe("Capability name 'twin' is ambiguous; pass --id.");
        var unknown = Run(rows, "unused", null, "revoke", "--name", "nobody");
        unknown.Exit.ShouldBe(1);
        unknown.Error.Trim().ShouldBe("No capability named 'nobody'.");
        rows.Calls.ShouldAllBe(c => c.Method == "GET");
    }

    [Test]
    public void A_malformed_command_line_is_a_usage_error()
    {
        Should.Throw<NightlyUsageException>(() => CapabilityCliOptions.Parse([], null, "s")).Message.ShouldContain("issue, rotate, revoke, list");
        Should.Throw<NightlyUsageException>(() => CapabilityCliOptions.Parse(["issue", "--roots", "C:/r"], null, "s")).Message.ShouldBe("issue requires --name");
        Should.Throw<NightlyUsageException>(() => CapabilityCliOptions.Parse(["issue", "--name", "n"], null, "s")).Message.ShouldBe("issue requires --roots");
        Should.Throw<NightlyUsageException>(() => CapabilityCliOptions.Parse(["rotate"], null, "s")).Message.ShouldBe("rotate requires --name or --id");
        Should.Throw<NightlyUsageException>(() => CapabilityCliOptions.Parse(["list", "--name", "n"], null, "s")).Message.ShouldBe("--name does not apply to list");
        Should.Throw<NightlyUsageException>(() => CapabilityCliOptions.Parse(["revoke", "--roots", "x", "--id", Id], null, "s")).Message.ShouldBe("--roots does not apply to revoke");
        var issue = CapabilityCliOptions.Parse(["ISSUE", "--name", "n", "--roots", "C:/a, C:/b", "--board-id", "b"], "http://api.example/", "store");
        (issue.Verb, issue.Api, issue.Store, issue.BoardId).ShouldBe(("issue", "http://api.example", "store", "b"));
        issue.Roots.ShouldBe(["C:/a", "C:/b"]);
    }

    private static void AssertNativeBlob(string blob, string expected)
    {
        var bytes = File.ReadAllBytes(blob);
        (!Encoding.UTF8.GetString(bytes).Contains(expected, StringComparison.Ordinal))
            .ShouldBeTrue("a DPAPI file must not contain the plaintext bearer");
        var windowsReader = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
        (Encoding.UTF8.GetString(windowsReader) == expected).ShouldBeTrue("Windows CurrentUser must recover the issued bearer");
        (Encoding.UTF8.GetString(CapabilityCli.UnprotectCurrentUser(bytes)) == expected)
            .ShouldBeTrue("the existing delegate command's DPAPI reader must recover the issued bearer");
    }

    private static void AssertRequest(string[] request, string requestLine, string? operatorToken)
    {
        request[0].StartsWith(requestLine + " HTTP/", StringComparison.Ordinal).ShouldBeTrue("wrong method or route");
        request.Skip(1).Any(line => line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            .ShouldBeFalse("capability administration must not send a second credential");
        var antiphonHeaders = request.Skip(1).Where(line => line.StartsWith("X-Antiphon-", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (operatorToken is null)
        {
            antiphonHeaders.Length.ShouldBe(0, "metadata requests must be credential-free");
            return;
        }
        (antiphonHeaders.Length == 1 && antiphonHeaders[0].StartsWith(OperatorApi.OperatorTokenHeader + ":", StringComparison.OrdinalIgnoreCase)
            && antiphonHeaders[0][(antiphonHeaders[0].IndexOf(':') + 1)..].Trim() == operatorToken)
            .ShouldBeTrue("POST must send only the credential read from the operator file");
    }

    private static void AssertRevokeUnconfirmed(BoardCommandRun.Result result)
    {
        result.Exit.ShouldBe(1, "the CLI must refuse to confirm an unproven revocation");
        result.Output.ShouldBeEmpty();
        result.Error.Trim().ShouldBe("Could not confirm the revoke. The grant may be active or revoked. Check the grant with capability list before retrying.");
    }

    private static void AssertRevokeRequests(LoopbackHttpStub origin, AdminCliFixture fixture)
    {
        var requests = origin.RequestHeaders;
        requests.Count.ShouldBe(3);
        AssertRequest(requests[0], "GET " + Collection, null);
        AssertRequest(requests[1], $"POST {Collection}/{Id}/revoke", fixture.OperatorToken);
        AssertRequest(requests[2], $"GET {Collection}/{Id}", null);
    }

    private static string ActiveGrant(string name, string root) => "[" + Metadata(name, root) + "]";
    private static string Metadata(string name, string root, string id = Id, DateTimeOffset? revokedAt = null) =>
        JsonSerializer.Serialize(new { id, name, roots = new[] { root }, revokedAt });
    private static string NewCanary() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    private sealed class ContentionObservingFileSystem(Action contended) : FileSystem
    {
        public override IFile File => new ContentionObservingFile(this, contended);

        private sealed class ContentionObservingFile(IFileSystem files, Action contended) : FileWrapper(files)
        {
            public override FileSystemStream Open(string path, FileMode mode, FileAccess access, FileShare share)
            {
                try
                {
                    return base.Open(path, mode, access, share);
                }
                catch (IOException) when (mode == FileMode.OpenOrCreate && share == FileShare.None)
                {
                    contended();
                    throw;
                }
            }
        }
    }

    private sealed class AdminCliFixture : IDisposable
    {
        private readonly CapabilityTempDir _workspace = new("cap-cli");
        private readonly string _taskToken = NewCanary();
        private readonly string _fakeCapabilityValue = NewCanary();
        public string Root => _workspace.Path;
        public string Store { get; }
        private string FallbackBlob => Path.Combine(Store, "unused-fixture.dpapi");
        public string OperatorPath { get; }
        public string OperatorToken { get; } = NewCanary();

        public AdminCliFixture()
        {
            Store = Directory.CreateDirectory(Path.Combine(Root, "store")).FullName;
            OperatorPath = Path.Combine(Root, "operator-file-" + Guid.NewGuid().ToString("N"));
            WriteOperatorFile("  " + OperatorToken + Environment.NewLine);
            File.WriteAllText(FallbackBlob, _fakeCapabilityValue);
        }

        public void WriteOperatorFile(string text)
        {
            using var file = OwnerPrivateCredentialFile.Create(OperatorPath);
            file.Write(Encoding.UTF8.GetBytes(text));
        }

        public Task<BoardCommandRun.Result> RunAsync(LoopbackHttpStub origin, params string[] args) =>
            RunAsync(origin, args, Store);

        public async Task<BoardCommandRun.Result> RunAsync(LoopbackHttpStub origin, string[] args, string store, string? operatorPath = null)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Root,
            };
            start.ArgumentList.Add(TestHelperOutput.PathOf("Antiphon.Scripts"));
            start.ArgumentList.Add("capability");
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            start.Environment.Remove("ANTIPHON_CLI_CHECK");
            start.Environment["ANTIPHON_API"] = origin.BaseUrl;
            start.Environment["NO_PROXY"] = "127.0.0.1";
            start.Environment["ANTIPHON_OPERATOR_TOKEN_FILE"] = operatorPath ?? OperatorPath;
            start.Environment["ANTIPHON_TASK_TOKEN"] = _taskToken;
            start.Environment["ANTIPHON_CAPABILITY_STORE"] = store;
            start.Environment["ANTIPHON_CAPABILITY"] = "unused-fixture";
            using var process = Process.Start(start)!;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(deadline.Token);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            return new BoardCommandRun.Result(process.ExitCode, await output, await error);
        }

        public void AssertSafeOutput(BoardCommandRun.Result result, params string[] extra)
        {
            (extra.Concat([OperatorToken, OperatorPath, FallbackBlob, _taskToken, _fakeCapabilityValue])
                .Any(value => result.All.Contains(value, StringComparison.OrdinalIgnoreCase)))
                .ShouldBeFalse("CLI output must omit credential values and the operator file path");
        }

        public void Dispose() => _workspace.Dispose();
    }

    private static BoardCommandRun.Result Run(RecordingOperatorHttp http, string store, Func<byte[], byte[]>? protect, params string[] args)
    {
        if (args[0] == "list" || (protect is null && args[0] is ("issue" or "rotate")))
            return Run(http, store, "", protect, args);
        using var fixture = new AdminCliFixture();
        return Run(http, store, fixture.OperatorPath, protect, args);
    }

    private static BoardCommandRun.Result Run(RecordingOperatorHttp http, string store, string operatorPath, Func<byte[], byte[]>? protect, params string[] args) =>
        BoardCommandRun.Run(host => CapabilityCli.Run(CapabilityCliOptions.Parse(args, BoardCommandRun.Api, store), host,
            new System.IO.Abstractions.FileSystem(), http.Transport, operatorPath, protect));

    private static string Issued(string token, string name, string root, string id = Id) => $$"""
        {"id":"{{id}}","name":"{{name}}",
         "roots":["{{root.Replace("\\", "\\\\")}}"],"boardId":null,"projectId":null,
         "token":"{{token}}","storePath":"C:\\\\hint\\\\{{name}}.dpapi",
         "createdAt":"2026-09-05T00:00:00Z","lastUsedAt":null,"rotatedAt":null,"revokedAt":null}
        """;

    private sealed class CapabilityTempDir : IDisposable
    {
        public CapabilityTempDir(string prefix) => Path = Directory.CreateTempSubdirectory(prefix).FullName;
        public string Path { get; }
        public void Dispose()
        {
            try { Directory.Delete(Path, true); } catch (IOException) { }
        }
    }
}
