using System.Reflection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// CARD-2933 review: a failed read of the people directory is a failure, not "no teams" or "not an operator". Before, it was
/// cached as an answer for two to five minutes: the header count fell, and when the read worked again the old entries were
/// announced as new. Now the last good answer stays (and the next call reads again), and with none the call fails.
/// </summary>
[Category("Unit")]
public sealed class PersonDirectoryFailureTests
{
    private const string Login = "c2933.person";

    [Test]
    public async Task A_failed_teams_read_keeps_the_last_good_teams_and_reads_again_next_time()
    {
        var world = new World();
        world.Store.Memberships = [Member("core")];
        (await world.Directory.TeamsOfAsync(Login, CancellationToken.None)).ShouldBe(["core"]);

        world.Clock.Advance(TimeSpan.FromMinutes(3));
        world.Store.Failing = true;
        (await world.Directory.TeamsOfAsync(Login, CancellationToken.None)).ShouldBe(["core"]);
        var reads = world.Store.TeamReads;
        (await world.Directory.TeamsOfAsync(Login, CancellationToken.None)).ShouldBe(["core"]);
        world.Store.TeamReads.ShouldBeGreaterThan(reads, "a failure is not cached as an answer: the next call reads again");

        world.Store.Failing = false;
        world.Store.Memberships = [Member("core"), Member("payments")];
        (await world.Directory.TeamsOfAsync(Login, CancellationToken.None)).ShouldBe(["core", "payments"]);
    }

    [Test]
    public async Task A_failed_teams_read_with_no_earlier_answer_fails_instead_of_saying_no_teams()
    {
        var world = new World();
        world.Store.Failing = true;
        await Should.ThrowAsync<InvalidOperationException>(() => world.Directory.TeamsOfAsync(Login, CancellationToken.None));
        world.Store.Failing = false;
        world.Store.Memberships = [Member("core")];
        (await world.Directory.TeamsOfAsync(Login, CancellationToken.None)).ShouldBe(["core"]);
    }

    [Test]
    public async Task A_failed_operator_read_keeps_the_last_good_flag_or_fails()
    {
        var world = new World();
        world.Store.Operator = true;
        (await world.Directory.ResolveAsync(Login, null, "test", CancellationToken.None)).IsOperator.ShouldBeTrue();

        world.Clock.Advance(TimeSpan.FromMinutes(6));
        world.Store.Failing = true;
        (await world.Directory.IsOperatorAsync(Login, CancellationToken.None)).ShouldBeTrue();
        await Should.ThrowAsync<InvalidOperationException>(() => world.Directory.IsOperatorAsync("c2933.stranger", CancellationToken.None));
    }

    [Test]
    public async Task A_failed_person_write_keeps_the_last_good_person_and_never_caches_the_stand_in()
    {
        var world = new World();
        world.Store.Operator = true;
        var first = await world.Directory.ResolveAsync(Login, null, "test", CancellationToken.None);

        world.Clock.Advance(TimeSpan.FromMinutes(6));
        world.Store.Failing = true;
        (await world.Directory.ResolveAsync(Login, null, "test", CancellationToken.None)).ShouldBe(first);

        var stranger = await world.Directory.ResolveAsync("c2933.stranger", null, "test", CancellationToken.None);
        stranger.Id.ShouldBe(PersonDirectory.IdFor("c2933.stranger"));
        world.Store.Failing = false;
        var writes = world.Store.UserWrites;
        (await world.Directory.ResolveAsync("c2933.stranger", null, "test", CancellationToken.None)).IsOperator.ShouldBeTrue();
        world.Store.UserWrites.ShouldBe(writes + 1, "the stand-in for a failed write is not cached: the next request writes the row");
    }

    private static TeamMembership Member(string team) => new() { Id = Guid.NewGuid(), TeamKey = team, Login = Login, Synced = true };

    private sealed class World
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2027, 1, 2, 9, 0, 0, TimeSpan.Zero));
        public FakeStore Store { get; } = new();
        public PersonDirectory Directory { get; }

        public World()
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => FakeStore.Proxy(Store));
            var provider = services.BuildServiceProvider();
            Directory = new PersonDirectory(provider.GetRequiredService<IServiceScopeFactory>(), new Monitor(), Clock,
                NullLogger<PersonDirectory>.Instance);
        }
    }

    private sealed class Monitor : IOptionsMonitor<TeamHomeSettings>
    {
        public TeamHomeSettings CurrentValue { get; } = new();
        public TeamHomeSettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<TeamHomeSettings, string?> listener) => null;
    }

    /// <summary>The four reads the directory makes; every other member of the store is never called here.</summary>
    public class FakeStore
    {
        public bool Failing { get; set; }
        public bool Operator { get; set; }
        public IReadOnlyList<TeamMembership> Memberships { get; set; } = [];
        public int TeamReads { get; private set; }
        public int UserWrites { get; private set; }

        public static ITeamHomeStore Proxy(FakeStore store)
        {
            var proxy = DispatchProxy.Create<ITeamHomeStore, StoreProxy>();
            ((StoreProxy)(object)proxy).Store = store;
            return proxy;
        }

        internal object? Invoke(string name, object?[]? args)
        {
            if (name == nameof(ITeamHomeStore.ListTeamsAsync))
                TeamReads++;
            if (Failing)
                return Fail(name);
            switch (name)
            {
                case nameof(ITeamHomeStore.ListTeamsAsync):
                    return Task.FromResult<IReadOnlyList<Team>>([]);
                case nameof(ITeamHomeStore.ListMembershipsAsync):
                    return Task.FromResult(Memberships);
                case nameof(ITeamHomeStore.FindUserAsync):
                    return Task.FromResult<User?>(UserOf((string)args![0]!));
                case nameof(ITeamHomeStore.EnsureUserAsync):
                    UserWrites++;
                    return Task.FromResult(UserOf(((PersonSeen)args![0]!).Login));
                default:
                    throw new NotSupportedException(name);
            }
        }

        private User UserOf(string login) =>
            new() { Id = PersonDirectory.IdFor(login), UserName = login, IsOperator = Operator, AvatarSource = "seeded" };

        private static object Fail(string name) => name switch
        {
            nameof(ITeamHomeStore.ListTeamsAsync) => Task.FromException<IReadOnlyList<Team>>(new InvalidOperationException("database down")),
            nameof(ITeamHomeStore.ListMembershipsAsync) =>
                Task.FromException<IReadOnlyList<TeamMembership>>(new InvalidOperationException("database down")),
            nameof(ITeamHomeStore.FindUserAsync) => Task.FromException<User?>(new InvalidOperationException("database down")),
            nameof(ITeamHomeStore.EnsureUserAsync) => Task.FromException<User>(new InvalidOperationException("database down")),
            _ => throw new NotSupportedException(name),
        };
    }

    public class StoreProxy : DispatchProxy
    {
        internal FakeStore Store { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Store.Invoke(targetMethod!.Name, args);
    }
}
