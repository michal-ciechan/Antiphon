using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.ApiKeys;

/// <summary>CARD-0398/CARD-2125 authorization and credential custody through the real HTTP routes.</summary>
[NotInParallel]
[ClassDataSource<CapabilityApiWebAppFactory>(Shared = SharedType.PerClass)]
[Category("Integration")]
public sealed class DelegationCapabilityApiTests(CapabilityApiWebAppFactory factory)
{
    private const string Collection = "/api/delegation-capabilities";
    private const string TaskHeader = "X-Antiphon-Task-Token";

    [Before(Test)]
    public Task ResetAsync() => factory.ResetAsync();

    [Test]
    public async Task get_list_and_detail_keep_canary_and_hash_out_of_the_json()
    {
        using var client = factory.CreateClient();
        using var root = new TempDir();
        var issued = await IssueAsync(client, root.Path);
        await AssertMetadataReadsAsync(client, issued);
    }

    [Test]
    public async Task issue_and_rotate_http_include_token_revoke_and_gets_do_not()
    {
        using var client = factory.CreateClient();
        using var root = new TempDir();
        var issued = await IssueAsync(client, root.Path);
        AssertBearerShape(issued.Token);
        var caller = await AuthenticateAsync(issued.Token);
        caller.CapabilityId.ShouldBe(issued.Id);
        Path.GetFullPath(caller.WorkingDirectory).ShouldBe(Path.GetFullPath(root.Path));
        caller.MayDelegate.ShouldBeTrue();

        using var rotate = await OperatorPostAsync(client, $"{Collection}/{issued.Id:D}/rotate", taskToken: issued.Token);
        rotate.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await rotate.Content.ReadAsStringAsync());
        var rotated = ReadIssued(json.RootElement);
        rotated.Id.ShouldBe(issued.Id);
        AssertBearerShape(rotated.Token);
        (rotated.Token != issued.Token).ShouldBeTrue("rotation must replace the bearer");
        (await AuthenticateAsync(rotated.Token)).CapabilityId.ShouldBe(issued.Id);
        await Should.ThrowAsync<ForbiddenException>(() => AuthenticateAsync(issued.Token));

        using var revoke = await OperatorPostAsync(client, $"{Collection}/{issued.Id:D}/revoke");
        revoke.StatusCode.ShouldBe(HttpStatusCode.OK);
        await AssertMetadataAsync(revoke, issued, rotated.Token);
        await Should.ThrowAsync<ForbiddenException>(() => AuthenticateAsync(rotated.Token));
        using var repeat = await OperatorPostAsync(client, $"{Collection}/{issued.Id:D}/revoke");
        repeat.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.DelegationCapabilityEvents.CountAsync(e =>
            e.CapabilityId == issued.Id && e.Type == DelegationCapabilityEventType.Revoked)).ShouldBe(1);

        await AssertMetadataReadsAsync(client, issued, await OperatorTokenAsync(), OperatorTokenFile.Header, rotated.Token);
    }

    [Test]
    public async Task server_issue_does_not_write_LocalAppData()
    {
        using var client = factory.CreateClient();
        using var root = new TempDir();
        var name = NewName();
        var defaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Antiphon", "capabilities", name + ".dpapi");
        File.Exists(defaultPath).ShouldBeFalse();
        using var response = await OperatorPostAsync(client, Collection, IssueBody(name, root.Path));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        File.Exists(defaultPath).ShouldBeFalse("the server must never write the CLI store");
    }

    [Test]
    public async Task attention_issue_info_revoke_warning_without_secret()
    {
        using var client = factory.CreateClient();
        using var root = new TempDir();
        var firstLog = factory.Logs.Entries.Count;
        var issued = await IssueAsync(client, root.Path);
        var sensitive = new[] { issued.Token, AgentTaskService.HashToken(issued.Token), await OperatorTokenAsync() };

        using var afterIssue = await client.GetAsync("/api/attention");
        afterIssue.StatusCode.ShouldBe(HttpStatusCode.OK);
        var issueBody = await afterIssue.Content.ReadAsStringAsync();
        AssertNoValues(issueBody, sensitive);
        issueBody.ShouldContain(issued.Name);
        issueBody.ShouldContain("Info");

        using var revoke = await OperatorPostAsync(client, $"{Collection}/{issued.Id:D}/revoke");
        revoke.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var afterRevoke = await client.GetAsync("/api/attention");
        afterRevoke.StatusCode.ShouldBe(HttpStatusCode.OK);
        var revokeBody = await afterRevoke.Content.ReadAsStringAsync();
        AssertNoValues(revokeBody, sensitive);
        revokeBody.ShouldContain(issued.Name);
        revokeBody.ShouldContain("Warning");
        AssertLogsOmit(firstLog, "DelegationCapabilityService", sensitive);
    }

    [Test]
    public async Task Capability_holder_cannot_rotate_itself_or_administer_grants()
    {
        using var client = factory.CreateClient();
        using var root = new TempDir();
        var issued = await IssueAsync(client, root.Path);
        (await AuthenticateAsync(issued.Token)).CapabilityId.ShouldBe(issued.Id);
        await AssertDeniedMatrixAsync(client, root.Path, issued, issued.Token, "capability holder");
    }

    [Test]
    public async Task Anonymous_cannot_administer_grants()
    {
        using var client = factory.CreateClient();
        using var root = new TempDir();
        var issued = await IssueAsync(client, root.Path);
        await AssertDeniedMatrixAsync(client, root.Path, issued, null, "anonymous caller");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Task_token_cannot_administer_grants(bool otherBoard)
    {
        using var client = factory.CreateClient();
        using var root = new TempDir();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var project = new Project { Id = Guid.NewGuid(), Name = NewName(), CreatedAt = now, UpdatedAt = now };
        db.Projects.Add(project);
        await db.SaveChangesAsync();

        var boards = scope.ServiceProvider.GetRequiredService<BoardService>();
        var grantBoard = await boards.CreateAsync(new(project.Id, NewName()), default);
        var callerBoard = otherBoard ? await boards.CreateAsync(new(project.Id, NewName()), default) : grantBoard;
        using var cardResponse = await client.PostAsJsonAsync($"/api/boards/{callerBoard.Id:D}/cards", new { title = "Fixture" });
        cardResponse.StatusCode.ShouldBe(HttpStatusCode.Created);
        var card = await cardResponse.Content.ReadFromJsonAsync<JsonElement>();

        var token = NewCanary();
        var taskId = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = taskId, RootTaskId = taskId, CardId = card.GetProperty("id").GetGuid(),
            Title = "Fixture delegate", Goal = "Exercise capability administration authorization.",
            WorkingDirectory = root.Path, Status = AgentTaskStatus.Dispatched, CreatedAt = now,
            TokenHash = AgentTaskService.HashToken(token),
        });
        await db.SaveChangesAsync();
        ((await AuthenticateAsync(token)).Task?.Id).ShouldBe(taskId);
        var issued = await IssueAsync(client, root.Path, grantBoard.Id);
        await AssertDeniedMatrixAsync(client, root.Path, issued, token,
            otherBoard ? "other-board task token" : "same-board task token");
    }

    [Test]
    public async Task Refusals_omit_bearer_material_and_do_not_bind_issue_body()
    {
        using var client = factory.CreateClient();
        using var root = new TempDir();
        var issued = await IssueAsync(client, root.Path);
        var wrongHeader = NewCanary();
        var bodyCanary = NewCanary();
        var operatorToken = await OperatorTokenAsync();
        var before = await SnapshotAsync();
        var firstLog = factory.Logs.Entries.Count;
        var sensitive = new[] { wrongHeader, issued.Token, AgentTaskService.HashToken(issued.Token), bodyCanary, operatorToken };

        using var malformed = await SendAsync(client, HttpMethod.Post, Collection,
            new StringContent("{\"name\":\"" + bodyCanary + "\"", Encoding.UTF8, "application/json"),
            wrongHeader, OperatorTokenFile.Header);
        await AssertRefusalAsync(malformed, "malformed issue with a wrong operator credential", sensitive);
        using var rebound = await SendAsync(client, HttpMethod.Post, Collection, IssueBody(NewName(), root.Path),
            issued.Token, OperatorTokenFile.Header);
        await AssertRefusalAsync(rebound, "capability bearer presented as the operator credential", sensitive);
        using var authorizedMalformed = await OperatorPostAsync(client, Collection,
            new StringContent("{", Encoding.UTF8, "application/json"));
        authorizedMalformed.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        AssertLogsOmit(firstLog, "ExceptionMiddleware", sensitive, expectedStatus: 403);
        await AssertUnchangedAsync(before);
    }

    [Test]
    public async Task Missing_operator_file_fails_closed_without_creating_a_credential()
    {
        using var client = factory.CreateClient();
        using var root = new TempDir();
        var before = await SnapshotAsync();
        var path = factory.OperatorTokenPath;
        var saved = path + ".saved-by-test";
        var formerToken = await OperatorTokenAsync();
        File.Move(path, saved);
        try
        {
            using var response = await SendAsync(client, HttpMethod.Post, Collection, IssueBody(NewName(), root.Path),
                formerToken, OperatorTokenFile.Header);
            // Assert the file first to distinguish lazy re-provisioning from the 403.
            File.Exists(path).ShouldBeFalse("authorization must never provision the missing operator file");
            await AssertRefusalAsync(response, "operator file absent after startup", formerToken, path);
            await AssertUnchangedAsync(before);
        }
        finally
        {
            File.Move(saved, path, overwrite: true);
        }
    }

    [Test]
    [Arguments("padded")]
    [Arguments("permissions")]
    [Arguments("symlink")]
    [Arguments("hardlink")]
    public async Task Unsafe_operator_file_does_not_authorize_capability_administration(string variant)
    {
        using var client = factory.CreateClient();
        var path = factory.OperatorTokenPath;
        var saved = path + ".saved-by-test";
        var token = await OperatorTokenAsync();
        var before = await SnapshotAsync();
        File.Move(path, saved);
        try
        {
            if (variant == "symlink")
            {
                try { File.CreateSymbolicLink(path, saved); }
                catch (Exception ex) when (OperatingSystem.IsWindows()
                    && (ex is UnauthorizedAccessException || (ex is IOException && (ex.HResult & 0xffff) == 1314)))
                {
                    Skip.Test("Native Windows credential symlink creation requires symlink permission.");
                }
            }
            else if (variant == "hardlink")
            {
                var linked = OperatingSystem.IsWindows() ? CreateHardLink(path, saved, IntPtr.Zero) : Link(saved, path) == 0;
                linked.ShouldBeTrue("the isolated credential fixture must have a second hard link");
            }
            else
            {
                using (var file = Antiphon.SessionRunner.Contracts.OwnerPrivateCredentialFile.Create(path))
                    file.Write(Encoding.ASCII.GetBytes(variant == "padded" ? token + new string(' ', 4096) : token));
                if (variant == "permissions")
                {
                    if (OperatingSystem.IsWindows())
                    {
                        var file = new FileInfo(path);
                        var security = file.GetAccessControl();
                        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                            FileSystemRights.ReadData, AccessControlType.Allow));
                        file.SetAccessControl(security);
                    }
                    else
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
                }
            }

            // A malformed issue body ensures a still-authorized baseline cannot create or log a bearer.
            using var response = await SendAsync(client, HttpMethod.Post, Collection,
                new StringContent("{", Encoding.UTF8, "application/json"), token, OperatorTokenFile.Header);
            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden, "an unsafe file must be rejected before binding the request body");
            await AssertRefusalAsync(response, "unsafe operator file after startup", token, path);
            await AssertUnchangedAsync(before);
        }
        finally
        {
            File.Delete(path);
            File.Move(saved, path);
        }
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string existing, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string path, string existing, IntPtr reserved);

    private async Task AssertDeniedMatrixAsync(HttpClient client, string root, Issued issued, string? token, string caller)
    {
        var revoked = await IssueAsync(client, root);
        using var seed = await OperatorPostAsync(client, $"{Collection}/{revoked.Id:D}/revoke");
        seed.StatusCode.ShouldBe(HttpStatusCode.OK);
        var missing = Guid.NewGuid();
        var freshName = NewName();
        var sensitive = new[]
        {
            issued.Id.ToString("D"), issued.Name, issued.Token, AgentTaskService.HashToken(issued.Token),
            revoked.Id.ToString("D"), revoked.Name, revoked.Token, AgentTaskService.HashToken(revoked.Token),
            missing.ToString("D"), freshName, root, token ?? "", await OperatorTokenAsync(),
        };
        var before = await SnapshotAsync();

        using var rotate = await SendAsync(client, HttpMethod.Post, $"{Collection}/{issued.Id:D}/rotate", token: token);
        await AssertRefusalAsync(rotate, caller + " attempting to rotate the active grant", sensitive);
        foreach (var (verb, id) in new[]
        {
            ("rotate", revoked.Id), ("rotate", missing),
            ("revoke", issued.Id), ("revoke", revoked.Id), ("revoke", missing),
        })
        {
            using var response = await SendAsync(client, HttpMethod.Post, $"{Collection}/{id:D}/{verb}", token: token);
            await AssertRefusalAsync(response, caller + " attempting " + verb, sensitive);
        }
        foreach (var name in new[] { issued.Name, freshName })
        {
            using var response = await SendAsync(client, HttpMethod.Post, Collection, IssueBody(name, root), token);
            await AssertRefusalAsync(response, caller + " attempting issue", sensitive);
        }
        await AssertMetadataReadsAsync(client, issued, token);
        await AssertUnchangedAsync(before);
    }

    private static async Task AssertRefusalAsync(HttpResponseMessage response, string scenario, params string[] sensitive)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden, scenario);
        (response.Content.Headers.ContentType?.MediaType).ShouldBe("application/problem+json");
        var body = await response.Content.ReadAsStringAsync();
        AssertNoValues(body, sensitive);
        using var json = JsonDocument.Parse(body);
        var problem = json.RootElement;
        problem.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["type", "title", "status", "detail", "traceId", "code"], ignoreOrder: true);
        (problem.GetProperty("type").GetString() == "https://tools.ietf.org/html/rfc9110#section-15.5.4"
            && problem.GetProperty("title").GetString() == "Forbidden"
            && problem.GetProperty("status").GetInt32() == 403
            && problem.GetProperty("detail").GetString() == "An operator token is required."
            && problem.GetProperty("code").GetString() == "operator_token_required"
            && !string.IsNullOrWhiteSpace(problem.GetProperty("traceId").GetString()))
            .ShouldBeTrue("every denied request must return the fixed operator refusal");
    }

    private static async Task AssertMetadataReadsAsync(
        HttpClient client, Issued issued, string? token = null, string header = TaskHeader, params string[] otherBearers)
    {
        var secrets = otherBearers.Concat(token is null ? [] : new[] { token }).ToArray();
        using var list = await SendAsync(client, HttpMethod.Get, Collection, token: token, header: header);
        list.StatusCode.ShouldBe(HttpStatusCode.OK);
        await AssertMetadataAsync(list, issued, secrets);
        using var detail = await SendAsync(client, HttpMethod.Get, $"{Collection}/{issued.Id:D}", token: token, header: header);
        detail.StatusCode.ShouldBe(HttpStatusCode.OK);
        await AssertMetadataAsync(detail, issued, secrets);
        using var missing = await SendAsync(client, HttpMethod.Get, $"{Collection}/{Guid.NewGuid():D}", token: token, header: header);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private static async Task AssertMetadataAsync(HttpResponseMessage response, Issued issued, params string[] otherBearers)
    {
        var body = await response.Content.ReadAsStringAsync();
        foreach (var bearer in otherBearers.Prepend(issued.Token))
            AssertNoValues(body, bearer, AgentTaskService.HashToken(bearer));
        using var json = JsonDocument.Parse(body);
        HasTokenProperty(json.RootElement).ShouldBeFalse();
        var row = json.RootElement.ValueKind == JsonValueKind.Array
            ? json.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == issued.Id)
            : json.RootElement;
        row.GetProperty("id").GetGuid().ShouldBe(issued.Id);
        row.GetProperty("name").GetString().ShouldBe(issued.Name);
    }

    private async Task<Issued> IssueAsync(HttpClient client, string root, Guid? boardId = null)
    {
        using var response = await OperatorPostAsync(client, Collection, IssueBody(NewName(), root, boardId));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var issued = ReadIssued(json.RootElement);
        (response.Headers.Location?.OriginalString).ShouldBe($"{Collection}/{issued.Id:D}");
        (json.RootElement.GetProperty("storePath").GetString() ?? "")
            .EndsWith(issued.Name + ".dpapi", StringComparison.Ordinal).ShouldBeTrue();
        return issued;
    }

    private async Task<AgentTaskService.Caller> AuthenticateAsync(string token)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AgentTaskService>().AuthenticateAsync(token, default);
    }

    private async Task<HttpResponseMessage> OperatorPostAsync(
        HttpClient client, string path, HttpContent? content = null, string? taskToken = null) =>
        await SendAsync(client, HttpMethod.Post, path, content, await OperatorTokenAsync(), OperatorTokenFile.Header, taskToken);

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string path, HttpContent? content = null, string? token = null,
        string header = TaskHeader, string? taskToken = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (token is not null)
            request.Headers.Add(header, token);
        if (taskToken is not null)
            request.Headers.Add(TaskHeader, taskToken);
        return await client.SendAsync(request);
    }

    private void AssertLogsOmit(int firstLog, string source, string[] sensitive, int? expectedStatus = null)
    {
        var logs = factory.Logs.Entries.Skip(firstLog).ToArray();
        logs.Any(entry => entry.Properties.TryGetValue("SourceContext", out var context)
            && context is ScalarValue { Value: string name }
            && name.EndsWith(source, StringComparison.Ordinal)
            && (expectedStatus is null || (entry.Level == LogEventLevel.Warning
                && entry.Properties.TryGetValue("StatusCode", out var status)
                && status is ScalarValue { Value: int code } && code == expectedStatus)))
            .ShouldBeTrue("the fixture captured the capability diagnostic");
        foreach (var entry in logs)
        {
            AssertNoValues(entry.RenderMessage(), sensitive);
            AssertNoValues(entry.Exception?.ToString() ?? "", sensitive);
            foreach (var value in entry.Properties.Values)
                AssertNoValues(value.ToString(), sensitive);
        }
    }

    private async Task<(string Credentials, string Audit)> SnapshotAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var credentials = await db.DelegationCapabilities.AsNoTracking().OrderBy(row => row.Id).Select(row => new
        {
            row.Id, row.Name, row.TokenHash, row.RootsJson, row.BoardId, row.ProjectId,
            row.CreatedAt, row.LastUsedAt, row.RotatedAt, row.RevokedAt,
        }).ToArrayAsync();
        var audit = await db.DelegationCapabilityEvents.AsNoTracking().OrderBy(row => row.Id).Select(row => new
        {
            row.Id, row.CapabilityId, row.Type, row.Detail, row.At,
        }).ToArrayAsync();
        return (JsonSerializer.Serialize(credentials), JsonSerializer.Serialize(audit));
    }

    private async Task AssertUnchangedAsync((string Credentials, string Audit) before)
    {
        var after = await SnapshotAsync();
        (after.Credentials == before.Credentials).ShouldBeTrue("denials leave every capability row and hash unchanged");
        (after.Audit == before.Audit).ShouldBeTrue("denials leave the capability audit unchanged");
    }

    private async Task<string> OperatorTokenAsync() => (await File.ReadAllTextAsync(factory.OperatorTokenPath)).Trim();

    private static JsonContent IssueBody(string name, string root, Guid? boardId = null) =>
        JsonContent.Create(new { name, roots = new[] { root }, boardId });

    private static Issued ReadIssued(JsonElement json) => new(
        json.GetProperty("id").GetGuid(), json.GetProperty("name").GetString()!, json.GetProperty("token").GetString()!);

    private static string NewName() => $"http-{Guid.NewGuid():N}";
    private static string NewCanary() => Guid.NewGuid().ToString("N");

    private static void AssertBearerShape(string value) =>
        (value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            .ShouldBeTrue("issue and rotate return a one-time bearer");

    private static void AssertNoValues(string text, params string[] values) =>
        values.Any(value => value.Length > 0 && text.Contains(value, StringComparison.OrdinalIgnoreCase))
            .ShouldBeFalse("credential or fixture canary leaked");

    private static bool HasTokenProperty(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(property =>
            property.Name.Equals("token", StringComparison.OrdinalIgnoreCase)
            || property.Name.Equals("tokenHash", StringComparison.OrdinalIgnoreCase)
            || HasTokenProperty(property.Value)),
        JsonValueKind.Array => element.EnumerateArray().Any(HasTokenProperty),
        _ => false,
    };

    private sealed record Issued(Guid Id, string Name, string Token);

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("cap-api").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, true); } catch (IOException) { }
        }
    }
}

public sealed class CapabilityApiWebAppFactory : AntiphonWebAppFactory
{
    internal CapabilityLogSink Logs { get; } = new();

    protected override void ApplyTestOverrides(IServiceCollection services) => services.AddSingleton<ILogEventSink>(Logs);
}

internal sealed class CapabilityLogSink : ILogEventSink
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<LogEvent> _entries = new();
    public IReadOnlyList<LogEvent> Entries => _entries.ToArray();
    public void Emit(LogEvent logEvent) => _entries.Enqueue(logEvent);
}
