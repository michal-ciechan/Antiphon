using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Agents;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-2790. A default implementation of <see cref="ISessionRunnerClient"/> is there for test fakes. A production
/// client that only passes calls on and forgets a member compiles, and then answers from that default: pane attach
/// threw in production and three checks always said "fine". Every member is called here and has to arrive, with
/// each argument in its own place.
/// </summary>
[Category("Unit")]
public sealed class RoutingSessionRunnerClientForwardingTests
{
    private const string Remote = "runner-a";
    private static readonly Guid RemoteSession = Guid.NewGuid();
    private static readonly Guid LocalSession = Guid.NewGuid();

    /// <summary>These name a session that may have no row yet. Herdr runs only beside the desktop runner.</summary>
    private static readonly string[] DesktopOnly =
        [nameof(ISessionRunnerClient.CheckHerdrPlacementAsync), nameof(ISessionRunnerClient.AttachHerdrAsync)];

    [Test]
    public async Task The_routing_client_passes_every_member_to_the_runner_it_belongs_to()
    {
        var wrong = new List<string>();
        foreach (var member in Members())
        {
            foreach (var session in new[] { RemoteSession, LocalSession })
            {
                var arrived = new List<string>();
                var directory = new TwoRunners(arrived);
                var (named, sent) = await CallAsync(new RoutingSessionRunnerClient(directory), member, session);
                var expected = named && session == RemoteSession && !DesktopOnly.Contains(member.Name) ? Remote : "local";
                if (!arrived.SequenceEqual([Line(expected, member, sent)]))
                    wrong.Add($"{member.Name}: expected at {expected}, arrived [{string.Join(", ", arrived)}]");
            }
        }

        wrong.Distinct().ShouldBeEmpty();
    }

    [Test]
    public async Task The_client_of_one_remote_runner_passes_every_member_to_it()
    {
        var wrong = new List<string>();
        foreach (var member in Members())
        {
            var arrived = new List<string>();
            var (_, sent) = await CallAsync(
                new RunnerScopedSessionRunnerClient(new TwoRunners(arrived), Remote), member, RemoteSession);
            if (!arrived.SequenceEqual([Line(Remote, member, sent)]))
                wrong.Add($"{member.Name}: arrived [{string.Join(", ", arrived)}]");
        }

        wrong.ShouldBeEmpty();
    }

    /// <summary>CARD-2877: a client that does not implement the stop does not compile.</summary>
    [Test]
    public async Task A_client_that_forgets_a_generation_stop_does_not_compile()
    {
        var gone = new[]
        {
            nameof(ISessionRunnerClient.KillGenerationAsync),
            nameof(ISessionRunnerClient.GetTaskTranscriptRangesAsync),
            nameof(ISessionRunnerClient.ReadTaskTranscriptRangeAsync),
            nameof(ISessionRunnerClient.CheckHerdrPlacementAsync),
        };
        var members = typeof(ISessionRunnerClient).GetInterfaces().Prepend(typeof(ISessionRunnerClient))
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public))
            .Where(method => gone.Contains(method.Name))
            .ToArray();
        members.Select(method => method.Name).Distinct().Order().ShouldBe(gone.Order());

        // A default interface method is callable only through the interface. The concrete double
        // has no method of its own, so the call answers Missing and the counter stays at zero.
        var unseen = new List<string>();
        foreach (var method in members.Where(method => !method.IsAbstract))
            unseen.Add($"{method.DeclaringType?.Name}.{method.Name} still has a default");

        var runner = new ListedInventoryRunner();
        await ((ISessionRunnerClient)runner).KillGenerationAsync(
            Guid.NewGuid(), DateTime.UtcNow, CancellationToken.None);
        if (runner.GenerationStops != 1)
            unseen.Add($"generation stop counted {runner.GenerationStops}");
        unseen.ShouldBeEmpty();
    }

    /// <summary>A remote runner's own report decides, and no report is no evidence.</summary>
    [Test]
    [Arguments(AgentKind.Codex, "claude,grok", "Runner 'runner-a' cannot tail a 'codex' transcript")]
    [Arguments(AgentKind.Codex, "claude,codex", null)]
    [Arguments(AgentKind.Codex, null, null)]
    [Arguments(AgentKind.ClaudeCode, "grok", null)]
    public async Task A_remote_runner_answers_for_its_own_transcript_formats(AgentKind kind, string? formats, string? expected)
    {
        using var socket = WebSocket.CreateFromStream(new MemoryStream(), new WebSocketCreationOptions());
        await using var connection = new PhoneHomeLiveConnection(Remote, Guid.NewGuid(), Guid.NewGuid(), 1,
            socket, new PhoneHomeLimits(), TimeProvider.System,
            capabilities: new RunnerCapabilitiesDto("", "", "", false, formats?.Split(',')));

        // No receive loop runs, so a request to the runner would never return.
        var mismatch = await new PhoneHomeRunnerClient(connection)
            .GetTranscriptCapabilityMismatchAsync(kind, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        socket.Abort();

        if (expected is null)
            mismatch.ShouldBeNull();
        else
            mismatch.ShouldNotBeNull().Message.ShouldStartWith(expected);
    }

    private static MethodInfo[] Members()
    {
        var members = typeof(ISessionRunnerClient).GetInterfaces().Prepend(typeof(ISessionRunnerClient))
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public)).ToArray();
        members.ShouldContain(m => m.Name == nameof(ISessionRunnerClient.AttachHerdrAsync) && !m.IsAbstract);
        members.ShouldContain(m => m.Name == nameof(IRunnerHostPollClient.PollHostStatsAsync));
        return members;
    }

    private static readonly CancellationToken Token = new CancellationTokenSource().Token;

    /// <summary>One call as text, so that a request which the client copies is compared by its content.</summary>
    private static string Line(string runner, MethodInfo member, object?[] arguments) =>
        $"{runner} {member.Name}({string.Join(", ", arguments.Select(a => a is CancellationToken ct ? $"token {ct == Token}" : a?.ToString()))})";

    /// <summary>Calls the member for <paramref name="session"/> and says whether its arguments name a session.</summary>
    private static async Task<(bool Named, object?[] Sent)> CallAsync(ISessionRunnerClient client, MethodInfo member, Guid session)
    {
        var named = false;
        var arguments = member.GetParameters().Select(p => Argument(p.ParameterType, p.Name!, session, ref named)).ToArray();
        try
        {
            var result = member.Invoke(client, arguments);
            if (result is Task task)
                await task;
        }
        catch (Exception ex) when (ex is NotSupportedException or TargetInvocationException { InnerException: NotSupportedException })
        {
            // A default that refuses. The call did not arrive, which is what the caller reports.
        }

        return (named, arguments);
    }

    private static object? Argument(Type type, string name, Guid session, ref bool named)
    {
        if (type == typeof(Guid) && name.Equals("sessionId", StringComparison.OrdinalIgnoreCase))
        {
            named = true;
            return session;
        }

        // Each argument is recognisable, so two of the same type cannot change places unnoticed.
        if (type == typeof(string))
            return name;
        if (type == typeof(Guid))
            return new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name)));
        var plain = Nullable.GetUnderlyingType(type) ?? type;
        if (plain == typeof(int) || plain == typeof(long))
            return Convert.ChangeType(name.Sum(c => c), plain, null);
        if (type == typeof(bool))
            return true;
        if (type == typeof(CancellationToken))
            return Token;
        if (type.IsValueType)
            return Activator.CreateInstance(type);

        // The clients only pass a request on, so the session it names is the one part of it that matters.
        var request = RuntimeHelpers.GetUninitializedObject(type);
        foreach (var property in type.GetProperties().Where(p => p.CanWrite
            && (p.PropertyType == typeof(Guid) || p.PropertyType == typeof(VerificationSessionGeneration))))
            property.SetValue(request, Argument(property.PropertyType, property.Name, session, ref named));
        return request;
    }

    /// <summary>Records which runner got which call, whatever the member.</summary>
    public class RecordingClient : DispatchProxy
    {
        private string _runner = "";
        private List<string> _arrived = [];

        public static ISessionRunnerClient Create(string runner, List<string> arrived)
        {
            var client = Create<ISessionRunnerClient, RecordingClient>();
            var recorder = (RecordingClient)(object)client;
            (recorder._runner, recorder._arrived) = (runner, arrived);
            return client;
        }

        protected override object? Invoke(MethodInfo? member, object?[]? args)
        {
            _arrived.Add(Line(_runner, member!, args!));
            if (member!.ReturnType == typeof(Task))
                return Task.CompletedTask;
            return member.ReturnType.IsGenericType && member.ReturnType.GetGenericTypeDefinition() == typeof(Task<>)
                ? typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(member.ReturnType.GetGenericArguments())
                    .Invoke(null, [null])
                : null;
        }
    }

    private sealed class TwoRunners(List<string> arrived) : ISessionRunnerDirectory
    {
        public ISessionRunnerClient Local { get; } = RecordingClient.Create("local", arrived);
        public ISessionRunnerClient Resolve(string? runnerId) => RecordingClient.Create(runnerId!, arrived);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<SessionRunnerBinding>(
            sessionId == RemoteSession ? new SessionRunnerBinding.Remote(new(Remote, Guid.NewGuid(), "/work"))
            : sessionId == LocalSession ? SessionRunnerBinding.Local.Instance : SessionRunnerBinding.Missing.Instance);
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public IReadOnlyList<string> KnownRunnerIds => [Remote];
        public Guid? GetLiveStoreId(string? runnerId) => null;
    }
}
