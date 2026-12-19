using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Server.Infrastructure.Store;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2575 (GitHub #323): the default branch's CODEOWNERS copy is revalidated with its persisted ETag once a day, across restarts and the
/// store sweep, and a push to the default branch drops it when it may have changed CODEOWNERS, including edits the payload omits. A real
/// <see cref="LocalStore"/>, <see cref="ReviewTriggerSnapshot"/> and <see cref="GitHubCodeHost"/> over a recording handler: no network.
/// </summary>
[Category("Unit")]
public sealed class CodeOwnersRefreshTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PastDeadline = TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1);
    private const string Repo = "acme/widgets";
    private const string Github = ".github/CODEOWNERS";
    private const string Root = "CODEOWNERS";
    private const string Docs = "docs/CODEOWNERS";

    [Test]
    public async Task Default_branch_owners_survive_a_restart_and_revalidate_with_the_persisted_etag_at_the_daily_deadline()
    {
        await using var world = new World();
        world.Http.Files[Github] = Script.File("acme/old", "\"v1\"");
        (await world.TeamAsync()).Team.ShouldBe("acme/old");

        world.Clock.Advance(TimeSpan.FromHours(23));
        world.Restart();
        world.Http.Mark();
        (await world.TeamAsync()).Team.ShouldBe("acme/old");
        world.Http.Contents().ShouldBeEmpty("a restart inside the day uses the stored copy");

        world.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        world.Store.Sweep();
        world.Http.Mark();
        var teams = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => world.TeamAsync()))).WaitAsync(Bound);
        teams.Select(team => team.Team).ShouldBe(["acme/old", "acme/old", "acme/old"]);
        world.Http.Contents().ShouldBe([Read(Github, "\"v1\"")],
            "at the daily deadline concurrent readers share one conditional read of the default-branch file with the persisted ETag");

        world.Clock.Advance(TimeSpan.FromHours(23) - TimeSpan.FromMinutes(1));
        world.Restart();
        world.Http.Mark();
        (await world.TeamAsync()).Team.ShouldBe("acme/old");
        world.Http.Contents().ShouldBeEmpty("the 304 moved the deadline");

        world.Http.Files[Github] = Script.File("acme/new", "\"v2\"");
        world.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(2));
        world.Http.Mark();
        (await world.TeamAsync()).Team.ShouldBe("acme/new");
        world.Http.Contents().ShouldBe([Read(Github, "\"v1\"")]);

        world.Restart();
        world.Clock.Advance(PastDeadline);
        world.Http.Mark();
        (await world.TeamAsync()).Team.ShouldBe("acme/new");
        world.Http.Contents().ShouldBe([Read(Github, "\"v2\"")], "the 200 replaced the stored ETag");
    }

    [Test]
    public async Task Default_branch_owner_validator_follows_the_winning_path_in_priority_order()
    {
        await using var world = new World();
        world.Http.Files[Docs] = Script.File("acme/docs", "\"d1\"");
        (await world.TeamAsync()).Team.ShouldBe("acme/docs");

        world.Clock.Advance(PastDeadline);
        world.Store.Sweep();
        world.Restart();
        world.Http.Mark();
        (await world.TeamAsync()).ShouldBe(new ReviewTriggerSnapshot.LayerTeam("acme/docs", Docs));
        world.Http.Contents().ShouldBe([Read(Github, null), Read(Root, null), Read(Docs, "\"d1\"")],
            "each location is probed in order; only the one that issued the ETag is sent it");

        world.Http.Files[Github] = Script.File("acme/top", "\"g1\"");
        world.Clock.Advance(PastDeadline);
        world.Http.Mark();
        (await world.TeamAsync()).ShouldBe(new ReviewTriggerSnapshot.LayerTeam("acme/top", Github));
        world.Http.Contents().ShouldBe([Read(Github, null)], "a new higher-priority file wins even though yesterday's winner was lower");

        world.Http.Files.Clear();
        world.Clock.Advance(PastDeadline);
        world.Http.Mark();
        (await world.TeamAsync()).ShouldBe(new ReviewTriggerSnapshot.LayerTeam(null, null));
        world.Http.Contents().ShouldBe([Read(Github, "\"g1\""), Read(Root, null), Read(Docs, null)]);

        world.Clock.Advance(TimeSpan.FromHours(23));
        world.Restart();
        world.Http.Mark();
        (await world.TeamAsync()).ShouldBe(new ReviewTriggerSnapshot.LayerTeam(null, null));
        world.Http.Contents().ShouldBeEmpty("the absence was stored");
    }

    [Test]
    public async Task A_failed_daily_owner_check_leaves_the_team_unknown_keeps_the_validator_and_retries_after_a_day()
    {
        await using var world = new World();
        var unknown = new ReviewTriggerSnapshot.LayerTeam(null, null);
        world.Http.Files[Github] = Script.Always304;
        (await world.TeamAsync()).ShouldBe(unknown);
        world.Store.Enumerate(ReviewCodeOwners.StoreNamespace).Select(entry => entry.Key)
            .ShouldNotContain($"{world.Id}#default-branch", "an unpaired 304 is a failure, not a file, and a cold failure is not kept");

        world.Http.Files[Github] = Script.File("acme/old", "\"v1\"");
        world.Http.Mark();
        (await world.TeamAsync()).Team.ShouldBe("acme/old");
        world.Http.Contents().ShouldBe([Read(Github, null)], "the cold failure was not cached");

        world.Restart();
        world.Clock.Advance(PastDeadline);
        world.Store.Sweep();
        world.Http.Files[Github] = Script.Fail(502);
        world.Http.Mark();
        (await world.TeamAsync()).ShouldBe(unknown, "a failed check does not serve the old owners");
        world.Http.Contents().ShouldBe([Read(Github, "\"v1\"")]);

        world.Http.Mark();
        (await world.TeamAsync()).ShouldBe(unknown);
        world.Http.Contents().ShouldBeEmpty("a failed check is not retried at once");

        world.Clock.Advance(TimeSpan.FromHours(23));
        world.Restart();
        world.Http.Mark();
        (await world.TeamAsync()).ShouldBe(unknown, "the failure survives a restart and still leaves the team unknown");
        world.Http.Contents().ShouldBeEmpty();

        world.Http.Files[Github] = Script.File("acme/old", "\"v1\"");
        world.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        world.Http.Mark();
        (await world.TeamAsync()).Team.ShouldBe("acme/old");
        world.Http.Contents().ShouldBe([Read(Github, "\"v1\"")], "the failed check kept the validator");

        world.Clock.Advance(PastDeadline);
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            Exception? thrown = null;
            try
            {
                await world.TeamAsync(cancelled.Token);
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
            thrown.ShouldBeAssignableTo<OperationCanceledException>("cancellation is not a failed check");
        }
        world.Http.Mark();
        (await world.TeamAsync()).Team.ShouldBe("acme/old");
        world.Http.Contents().ShouldBe([Read(Github, "\"v1\"")]);

        world.Clock.Advance(PastDeadline);
        world.Row = world.Row with { LayerTeam = "acme/explicit" };
        await world.Snapshot.ReloadAsync(CancellationToken.None).WaitAsync(Bound);
        world.Http.Mark();
        (await world.TeamAsync()).ShouldBe(new ReviewTriggerSnapshot.LayerTeam("acme/explicit", "explicit"));
        world.Http.Contents().ShouldBeEmpty("an explicit team wins over a due check");
    }

    [Test]
    public async Task An_omitted_codeowners_rename_is_found_by_one_compare_and_a_listed_edit_keeps_commit_entries()
    {
        await using var world = new World();
        world.Http.Files[Github] = Script.File("acme/old", "\"v1\"");
        world.Http.Files[Root] = Script.File("acme/new", "\"r1\"");
        var atCommit = $"{world.Id}@{new string('a', 40)}";
        await world.Store.PutAsync(ReviewCodeOwners.StoreNamespace, atCommit,
            JsonSerializer.SerializeToUtf8Bytes(new { Location = (string?)null, Text = (string?)null }), null, CancellationToken.None);
        (await world.TeamAsync()).Team.ShouldBe("acme/old");

        world.Http.Files[Github] = Script.Missing;
        var (before, after) = (Sha(), Sha());
        world.Http.Ranges[(before, after)] = Script.Compare(before, before, 3,
            [new { filename = ".github/OWNERS.old", previous_filename = Github, status = "renamed" }]);
        world.Http.Mark();
        await world.PushAsync(Push(before, after, size: 3, commits: [Commit("src/a.cs")]));
        world.Http.Compares(before, after).ShouldBe(1, "a push with omitted commits is compared once");
        (await world.TeamAsync()).ShouldBe(new ReviewTriggerSnapshot.LayerTeam("acme/new", Root));
        world.Http.Contents().ShouldBe([Read(Github, null), Read(Root, null)], "one priority scan");

        world.Http.Files[Root] = Script.File("acme/newer", "\"r2\"");
        (before, after) = (Sha(), Sha());
        await world.PushAsync(Push(before, after, size: 1, commits: [Commit(Root)]));
        world.Http.Compares(before, after).ShouldBe(0, "a listed edit needs no compare");
        (await world.TeamAsync()).Team.ShouldBe("acme/newer");
        world.Store.Enumerate(ReviewCodeOwners.StoreNamespace).Select(entry => entry.Key)
            .ShouldContain(atCommit, "a CODEOWNERS push keeps entries keyed by commit");
    }

    [Test]
    public async Task Push_evidence_compares_only_uncertain_default_branch_pushes_and_invalidates_unless_the_compare_proves_no_change()
    {
        await using var world = new World();
        world.Http.Files[Github] = Script.File("acme/old", "\"v1\"");
        (await world.TeamAsync()).Team.ShouldBe("acme/old");
        var twenty = Enumerable.Range(0, 20).Select(_ => Commit("src/x.cs")).ToArray();
        var clean = Enumerable.Range(0, 5).Select(i => (object)new { filename = $"src/f{i}.cs", status = "modified" }).ToArray();

        async Task Case(string name, Func<string, string, string> payload, Func<string, string, Script?> compare, int compares,
            bool invalidated, bool? routed = null)
        {
            var (before, after) = (Sha(), Sha());
            if (compare(before, after) is { } script)
                world.Http.Ranges[(before, after)] = script;
            world.Http.Mark();
            var route = await world.PushAsync(payload(before, after));
            world.Http.Compares(before, after).ShouldBe(compares, $"{name}: compares");
            (await world.TeamAsync()).Team.ShouldBe("acme/old", name);
            (world.Http.Contents().Count > 0).ShouldBe(invalidated, $"{name}: invalidated");
            if (routed is { } expected)
                (route is not null).ShouldBe(expected, $"{name}: routed");
        }

        await Case("1 clean", (b, a) => Push(b, a, size: 25, commits: twenty), (b, _) => Script.Compare(b, b, 25, clean), 1, false);
        await Case("2 cap without count", (b, a) => Push(b, a, commits: Enumerable.Range(0, 2048).Select(_ => Commit("src/x.cs")).ToArray()),
            (b, _) => Script.Compare(b, b, 2048, Enumerable.Range(0, 300).Select(i => (object)new { filename = $"src/g{i}.cs", status = "modified" }).ToArray()),
            1, true);
        await Case("3 compare fails", (b, a) => Push(b, a, size: 25, commits: twenty), (_, _) => Script.Fail(502), 1, true);
        await Case("4 divergent", (b, a) => Push(b, a, size: 25, commits: twenty), (b, _) => Script.Compare(b, Sha(), 25, clean), 1, true);
        await Case("5 missing list", (b, a) => Push(b, a), (b, _) => Script.Compare(b, b, 25, clean), 1, false);
        await Case("6 short list", (b, a) => Push(b, a, size: 2, commits: twenty[..2]), (_, _) => null, 0, false);

        world.Row = world.Row with { Enrolled = false };
        await world.Snapshot.ReloadAsync(CancellationToken.None).WaitAsync(Bound);
        await Case("7 filtered route", (b, a) => Push(b, a, size: 25, commits: twenty), (_, _) => Script.Fail(502), 1, true, routed: false);

        await Case("8 tag", (b, a) => Push(b, a, size: 25, commits: twenty, reference: "refs/tags/v1"), (_, _) => null, 0, false);
        await Case("8 deleted", (b, a) => Push(b, a, size: 25, commits: twenty, deleted: true), (_, _) => null, 0, false);
        await Case("8 other branch", (b, a) => Push(b, a, size: 25, commits: twenty, reference: "refs/heads/dev"), (_, _) => null, 0, false);
    }

    [Test]
    public async Task A_codeowners_push_during_an_inflight_default_branch_read_is_not_overwritten_by_the_old_owners()
    {
        await using var world = new World();
        world.Http.Files[Github] = Script.File("acme/old", "\"v1\"");
        world.Http.Hold(Github);
        var read = world.TeamAsync();
        await world.Http.Arrived.Task.WaitAsync(Bound);

        world.Http.Files[Github] = Script.File("acme/new", "\"v2\"");
        // The push runs up to its first real wait here, before the held read is released.
        var push = world.PushAsync(Push(Sha(), Sha(), size: 1, commits: [Commit(Github)]));
        world.Http.Release.TrySetResult();
        await read.WaitAsync(Bound);
        await push.WaitAsync(Bound);

        (await world.TeamAsync()).Team.ShouldBe("acme/new", "the read that started before the push did not write the old owners back");
    }

    private static string Read(string path, string? etag) => $"/repositories/1/contents/{path} {etag ?? "(no validator)"}";

    private static string Sha() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")[..8];

    private static object Commit(params string[] modified) =>
        new { id = Sha(), added = Array.Empty<string>(), modified, removed = Array.Empty<string>() };

    private static string Push(string before, string after, int? size = null, object[]? commits = null,
        string reference = "refs/heads/main", bool deleted = false)
    {
        var payload = new Dictionary<string, object?>
        {
            ["ref"] = reference, ["before"] = before, ["after"] = after,
            ["repository"] = new { id = 1, full_name = Repo, default_branch = "main", owner = new { login = "acme" } },
        };
        if (deleted)
            payload["deleted"] = true;
        if (size is { } count)
            payload["size"] = count;
        if (commits is not null)
        {
            payload["commits"] = commits;
            payload["head_commit"] = commits.LastOrDefault();
        }
        return JsonSerializer.Serialize(payload);
    }

    /// <summary>One scripted answer: a file (200, or 304 to its own ETag), a 404, a failure, an unconditional 304, or a comparison.</summary>
    private sealed record Script(int Status, string? Body = null, string? ETag = null)
    {
        public static Script File(string team, string etag) => new(200, $"* @{team}\n", etag);
        public static readonly Script Missing = new(404, """{"message":"Not Found"}""");
        public static Script Fail(int status) => new(status, """{"message":"boom"}""");
        public static readonly Script Always304 = new(304);

        public static Script Compare(string before, string mergeBase, int ahead, object[] files) =>
            new(200, JsonSerializer.Serialize(new
            {
                base_commit = new { sha = before }, merge_base_commit = new { sha = mergeBase }, ahead_by = ahead, behind_by = 0,
                commits = Array.Empty<object>(), files,
            }));
    }

    /// <summary>GitHub's REST API for one repository (id 1, default branch <c>main</c> at <see cref="Tip"/>), recording every request.</summary>
    private sealed class GitHub : HttpMessageHandler
    {
        private const string Tip = "1111111111111111111111111111111111111111";
        private static readonly Regex RepoPath = new("^/(?:repos/acme/widgets|repositories/1)(?<rest>/.*)?$", RegexOptions.CultureInvariant);
        private readonly object _gate = new();
        private readonly List<(string Path, string? Tag)> _requests = [];
        private int _mark;
        private string? _hold;

        public ConcurrentDictionary<string, Script> Files { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<(string Before, string After), Script> Ranges { get; } = new();
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Hold(string path)
        {
            lock (_gate)
                _hold = path;
        }

        public void Mark()
        {
            lock (_gate)
                _mark = _requests.Count;
        }

        public IReadOnlyList<string> Contents()
        {
            lock (_gate)
                return _requests.Skip(_mark).Where(request => request.Path.Contains("/contents/", StringComparison.Ordinal))
                    .Select(request => $"{request.Path} {request.Tag ?? "(no validator)"}").ToArray();
        }

        public int Compares(string before, string after)
        {
            lock (_gate)
                return _requests.Count(request => request.Path.EndsWith($"/compare/{before}...{after}", StringComparison.Ordinal));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var tag = request.Headers.TryGetValues("If-None-Match", out var values) ? string.Join(",", values) : null;
            lock (_gate)
                _requests.Add((uri.PathAndQuery, tag));
            var match = RepoPath.Match(uri.AbsolutePath);
            var rest = match.Success ? match.Groups["rest"].Value : null;
            HttpResponseMessage response;
            var held = false;
            if (rest is null)
                response = Answer(Script.Missing, null);
            else if (rest.Length == 0)
                response = Answer(new(200, $$"""{"id":1,"full_name":"{{Repo}}","default_branch":"main"}"""), null);
            else if (rest == "/compare/main...main")
                response = Answer(Script.Compare(Tip, Tip, 0, []), null);
            else if (rest.StartsWith("/contents/", StringComparison.Ordinal))
            {
                var path = Uri.UnescapeDataString(rest["/contents/".Length..]);
                var script = Files.GetValueOrDefault(path) ?? Script.Missing;
                response = script.Status == 200 && script.ETag == tag
                    ? Answer(new(304, ETag: script.ETag), null)
                    : Answer(script, script.ETag);
                lock (_gate)
                {
                    held = _hold == path;
                    if (held)
                        _hold = null;
                }
            }
            else if (rest.StartsWith("/compare/", StringComparison.Ordinal) && rest["/compare/".Length..].Split("...") is [var from, var to])
                response = Answer(Ranges.GetValueOrDefault((from, to)) ?? Script.Missing, null);
            else
                response = Answer(Script.Missing, null);

            if (held)
            {
                Arrived.TrySetResult();
                await Release.Task.WaitAsync(Bound, cancellationToken);
            }
            response.RequestMessage ??= request;
            return response;
        }

        private static HttpResponseMessage Answer(Script script, string? etag)
        {
            var response = new HttpResponseMessage((HttpStatusCode)script.Status);
            if (script.Body is not null)
                response.Content = new StringContent(script.Body, Encoding.UTF8, "application/json");
            if ((etag ?? script.ETag) is { } value)
                response.Headers.TryAddWithoutValidation("ETag", value);
            return response;
        }

    }

    /// <summary>One process over a shared store root, clock and GitHub: <see cref="Restart"/> starts a fresh store, snapshot and HTTP cache.</summary>
    private sealed class World : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "antiphon-store-tests", Guid.NewGuid().ToString("N"));
        private readonly CodeHostRepositoryIdentity _identity = new(new Uri("https://api.github.com/"), 1);
        private ServiceProvider _services;

        public World()
        {
            Row = new(ReviewHost.GitHub, Id, Repo, "acme", true);
            _services = Build();
        }

        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero));
        public GitHub Http { get; } = new();
        public string Id => _identity.Key;
        public ReviewTriggerRepository Row { get; set; }
        public ReviewTriggerSnapshot Snapshot => _services.GetRequiredService<ReviewTriggerSnapshot>();
        public LocalStore Store => (LocalStore)_services.GetRequiredService<ILocalStore>();
        private ReviewTriggerActions Actions => _services.GetRequiredService<ReviewTriggerActions>();

        public void Restart()
        {
            _services.Dispose();
            _services = Build();
        }

        public async Task<ReviewTriggerSnapshot.LayerTeam> TeamAsync(CancellationToken ct = default)
        {
            var snapshot = Snapshot;
            var current = await snapshot.GetAsync(CancellationToken.None).WaitAsync(Bound);
            return await snapshot.LayerTeamAsync(current, new ReviewPollingRepo { Repo = Repo }, Id, ct).WaitAsync(Bound);
        }

        public async Task<ReviewTriggerRoute?> PushAsync(string json)
        {
            using var document = JsonDocument.Parse(json);
            var evt = new ReviewWebhookEvent("push", null, document.RootElement.Clone(), Guid.NewGuid().ToString(), false);
            var action = ReviewWebhookEvents.Map(evt, "/antiphon");
            var route = await Actions.RouteAsync(action, evt, CancellationToken.None);
            if (route is not null)
                await Actions.ApplyAsync(route, action, evt, CancellationToken.None);
            return route;
        }

        public ValueTask DisposeAsync()
        {
            _services.Dispose();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
            Http.Dispose();
            return ValueTask.CompletedTask;
        }

        private ServiceProvider Build() => new ServiceCollection().AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build()).AddSingleton<TimeProvider>(Clock)
            .Configure<ReviewCodeHostSettings>(o =>
            {
                o.ApplyDefaults();
                o.Hosts[ReviewCodeHostSettings.DefaultGitHubHostId].Token = "tok";
            })
            .AddSingleton(Options.Create(new ReviewTriggerSettings { RefreshConcurrency = 1, RefreshAttempts = 1 }))
            .AddSingleton(Options.Create(new ReviewTriggerRuleSettings()))
            .AddSingleton<ICodeHost>(sp => new GitHubCodeHost(new HttpClient(Http, disposeHandler: false),
                sp.GetRequiredService<IOptions<ReviewCodeHostSettings>>(), new CodeHostResponseCache(), time: Clock))
            .AddSingleton<ILocalStore>(_ => new LocalStore(_root, new StaticMonitor(new StoreSettings()), Clock, NullLogger<LocalStore>.Instance))
            .AddSingleton<IReviewStore>(new InMemoryReviewStore()).AddSingleton<IEventBus, MockEventBus>()
            .AddSingleton(RefreshFixture.Port.For<IReviewTriggerStore>(Trigger)).AddSingleton(RefreshFixture.Port.For<IReviewTaskGateway>(Trigger))
            .AddScoped(_ => RefreshFixture.Port.For<IUnitOfWork>()).AddScoped(_ => RefreshFixture.Port.For<IReviewServiceStore>())
            .AddScoped(sp => new ReviewPublications(RefreshFixture.Port.For<IReviewPollingStore>(), RefreshFixture.Port.For<IReviewFindingSyncStore>(),
                sp.GetRequiredService<IUnitOfWork>(), sp.GetRequiredService<CodeHostRouter>(), sp.GetRequiredService<TimeProvider>(),
                NullLogger<ReviewPublications>.Instance))
            .AddSingleton<CodeHostRouter>().AddSingleton<ReviewReadScope>().AddSingleton<ReviewIntake>()
            .AddSingleton<ReviewWorkflowService>().AddSingleton<ReviewExecutorSignal>().AddSingleton<ReviewCredentialKeys>()
            .AddSingleton<ReviewCredentialResolver>().AddSingleton<ReviewPollingState>().AddSingleton<ReviewTriggerSnapshot>()
            .AddSingleton<ReviewRefreshQueue>().AddSingleton<ReviewTriggerHealth>().AddSingleton<ReviewPoller>()
            .AddSingleton<ReviewTriggerActions>().BuildServiceProvider();

        private object Trigger(string method, object?[] args) => method switch
        {
            "RepositoriesAsync" => Task.FromResult<IReadOnlyList<ReviewTriggerRepository>>([Row]),
            "RulesAsync" => Task.FromResult<IReadOnlyList<ReviewTriggerRule>>([]),
            "TrackedAsync" => Task.FromResult<IReadOnlyList<ReviewTrackedPr>>([]),
            "ActiveOverridesAsync" => Task.FromResult<IReadOnlyList<ReviewTriggerOverride>>([]),
            "RecordAsync" or "FlushSeenAsync" => Task.CompletedTask,
            _ => throw new NotSupportedException(method),
        };
    }

    private sealed class StaticMonitor(StoreSettings value) : IOptionsMonitor<StoreSettings>
    {
        public StoreSettings CurrentValue => value;

        public StoreSettings Get(string? name) => value;

        public IDisposable? OnChange(Action<StoreSettings, string?> listener) => null;
    }
}
