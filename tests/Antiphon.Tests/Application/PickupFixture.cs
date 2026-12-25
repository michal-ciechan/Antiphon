using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Antiphon.Resilience;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.IssueTrackers;
using Antiphon.Server.Infrastructure.WorkflowDefinitions;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

internal sealed class PickupFixture(string connection) : HttpMessageHandler
{
    public const string Enabled = "review_pickup_accept_spend: true";
    public readonly FakeTimeProvider Clock = new(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));
    public readonly OrchestratorSettings Settings = new();
    public readonly ListLogger<ExternalTrackerSyncService> Log = new();
    public readonly ConcurrentQueue<string> Requests = new();
    public readonly ConcurrentQueue<ResilienceBudget> Budgets = new();
    public readonly Dictionary<int, object> Issues = [];
    public readonly Dictionary<int, object[]> Events = [];
    public readonly Dictionary<string, (long Id, string Permission)> Permissions = [];
    public Func<string, CancellationToken, HttpResponseMessage?>? Respond;
    public Func<string, string, HttpResponseMessage>? Post;
    public DateTime Now => Clock.GetUtcNow().UtcDateTime;
    public int Lists => Requests.Count(r => r.Contains("labels=") && r.EndsWith("&page=1"));
    public int Imports => Requests.Count(r => r.EndsWith("issues?state=open&per_page=100"));
    public AppDbContext Db() => new(TestDbFixture.CreateDbContextOptions(connection));

    public Task<BridgeQueueHarness> Start(Action<IServiceCollection>? configure = null,
        Action<DbContextOptionsBuilder>? database = null, DelegationSettings? delegation = null) =>
        BridgeQueueHarness.CreateAsync(new()
        {
            TimeProvider = Clock,
            QueueClockOptIn = QueueTestClock.DriveQueueTimers("Advance delivery verification while observing the committed pickup prompt."),
            ConnectionString = connection, PreserveDatabaseOnDispose = true, Delegation = delegation,
            ConfigureDbContext = database,
            ConfigureServices = services =>
            {
                services.AddSingleton(Options.Create(Settings));
                services.AddSingleton<ILogger<ExternalTrackerSyncService>>(Log);
                services.AddScoped<IIssueTracker>(_ => new GitHubIssuesTracker(new HttpClient(this, false), time: Clock));
                services.AddScoped<IGitHubReviewPickupStore, GitHubReviewPickupStore>();
                configure?.Invoke(services);
            }
        });

    public async Task<Guid> BoardAsync(string repo = "acme/app", string options = Enabled, string? root = null)
    {
        await using var db = Db();
        var id = Guid.NewGuid();
        var board = new Board
        {
            Id = id, Name = $"Review {id}", CreatedAt = Now, UpdatedAt = Now,
            Project = new Project
            {
                Id = Guid.NewGuid(), Name = $"Project {id}", GitRepositoryUrl = $"https://github.com/{repo}.git",
                LocalRepositoryPath = root ?? Path.Combine(Path.GetTempPath(), id.ToString()), CreatedAt = Now, UpdatedAt = Now
            },
            Columns = [new BoardColumn
            {
                Id = Guid.NewGuid(), Name = "Backlog", StateKey = "backlog", CardStatus = CardStatus.Backlog,
                CreatedAt = Now, UpdatedAt = Now
            }]
        };
        db.Add(board);
        await db.SaveChangesAsync();
        await Save(id, options, repo);
        return id;
    }

    public async Task Save(Guid board, string options, string? repo = "acme/app")
    {
        await using var db = Db();
        using var files = new Files();
        var loader = new WorkflowDefinitionLoader(new BoardWorkflowStore(db), files, files,
            new MockEventBus(), new WorkflowDefinitionVersionGate(), Clock);
        var tracker = repo == null ? "" : $"tracker:\n  kind: github\n  repository: {repo}\n  {options.Replace("\n", "\n  ")}\n";
        await loader.UpdateAsync(board, new UpdateBoardWorkflowRequest(
            $"---\nname: Pilot\n{tracker}---\nWork on {{{{ issue.identifier }}}}."), default);
    }

    public async Task<Board> Reload(Guid id)
    {
        await using var db = Db();
        return await db.Boards.Include(b => b.Project).Include(b => b.Columns).SingleAsync(b => b.Id == id);
    }

    public async Task<GitHubReviewPickup[]> Ledger()
    {
        await using var db = Db();
        return await db.GitHubReviewPickups.OrderBy(p => p.IssueNumber).ThenBy(p => p.EventId).ToArrayAsync();
    }

    public async Task Tick(BridgeQueueHarness h, int minutes = 5, CancellationToken ct = default)
    {
        Clock.Advance(TimeSpan.FromMinutes(minutes));
        using var scope = h.Provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<OrchestratorService>().PollTickAsync(ct);
    }

    public static object Issue(int number, string body = "please verify", string state = "open",
        string[]? tags = null, string author = "outsider") => new
    {
        number, title = $"Issue {number}", body, state, user = new { login = author },
        labels = (tags ?? ["status:review"]).Select(name => new { name }),
        html_url = $"https://github.com/acme/app/issues/{number}"
    };

    public object Grant(long id, long actor = 7, int seconds = 1, string action = "labeled",
        string label = "status:review", string? timestamp = null) =>
        new { id, @event = action, created_at = timestamp ?? Now.AddSeconds(seconds).ToString("O"),
            label = new { name = label }, actor = new { id = actor, login = $"user{actor}" } };

    public void Add(int number, params object[] events)
    {
        Issues[number] = Issue(number);
        Events[number] = events.Length == 0 ? [Grant(number)] : events;
    }

    public static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var span = TestTrace.Span("pickup http");
        var path = request.RequestUri!.PathAndQuery;
        Requests.Enqueue($"{request.Method} {path}");
        if (request.Options.TryGetValue(ResilienceRequest.Budget, out var budget))
            Budgets.Enqueue(budget);
        if (request.Method == HttpMethod.Post && Post != null)
        {
            using var json = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            return Post(path, json.RootElement.GetProperty("body").GetString()!);
        }
        return Respond?.Invoke(path, ct) ?? Get(path);
    }

    private HttpResponseMessage Get(string path)
    {
        var segments = path.Split('?')[0].Split('/');
        var page = path.EndsWith("page=2") ? 1 : 0;
        if (segments.Last() == "issues")
            return Json(path.Contains("labels=") ? Issues.Values.Skip(page * 100).Take(100).ToArray() : Array.Empty<object>());
        if (segments.Last() == "events")
            return Json(Events[int.Parse(segments[^2])].Skip(page * 100).Take(100).ToArray());
        if (segments.Last() == "permission")
        {
            var (id, permission) = Permissions.GetValueOrDefault(segments[^2], (7L, "write"));
            return Json(new { user = new { id }, permission });
        }
        if (int.TryParse(segments.Last(), out var number) && Issues.TryGetValue(number, out var issue))
            return Json(issue);
        return new(HttpStatusCode.NotFound);
    }

    private sealed class Files : IWorkflowFileStore, IFileSystemWatcher
    {
        public string? GetWorkflowFilePath(Board board) => null;
        public Task<string?> ReadAsync(Board board, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task WriteAsync(Board board, string content, CancellationToken ct) => Task.CompletedTask;
        public event EventHandler<WorkflowFileChangedEventArgs>? Changed { add { } remove { } }
        public void Watch(Guid boardId, string directoryPath, string fileName) { }
        public void Unwatch(Guid boardId) { }
        public void Dispose() { }
    }
}
