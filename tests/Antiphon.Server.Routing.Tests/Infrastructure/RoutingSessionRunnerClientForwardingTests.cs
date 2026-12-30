using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;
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

        var unseen = new List<string>();
        foreach (var method in members.Where(method => !method.IsAbstract))
            unseen.Add($"{method.DeclaringType?.Name}.{method.Name} still has a default");

        var runner = new ListedInventoryRunner();
        await ((ISessionRunnerClient)runner).KillGenerationAsync(
            Guid.NewGuid(), DateTime.UtcNow, CancellationToken.None);
        if (runner.GenerationStops != 1)
            unseen.Add($"generation stop counted {runner.GenerationStops}");
        if (runner.Kills != 0)
            unseen.Add($"session kill counted {runner.Kills}");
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

    /// <summary>
    /// CARD-2877. Every member of the two production clients either reaches the wire, refuses, or is one
    /// of the unchanged answers named here. A quiet claim that something is gone is neither.
    /// </summary>
    [Test]
    public async Task The_http_and_phone_home_clients_reach_the_wire_or_refuse()
    {
        var wrong = new List<string>();
        await Exercise(() => Task.FromResult(NewHttp()), "http", HttpUnchanged, wrong);
        await Exercise(NewPhoneAsync, "phone", PhoneUnchanged, wrong);
        wrong.ShouldBeEmpty();
    }

    private static readonly Dictionary<string, string> HttpUnchanged = new(StringComparer.Ordinal)
    {
        ["get_ConnectionEpoch"] = "null",
        [nameof(ISessionRunnerClient.InspectDecisionPathsAsync)] = "null",
        [nameof(ISessionRunnerClient.GetProviderAuthAsync)] = "null",
        [nameof(ISessionRunnerClient.CancelLaunchGenerationAsync)] = "false",
    };

    private static readonly Dictionary<string, string> PhoneUnchanged = new(StringComparer.Ordinal)
    {
        ["get_ConnectionEpoch"] = "epoch",
        [nameof(ISessionRunnerClient.GetTranscriptCapabilityMismatchAsync)] = "null",
        [nameof(ISessionRunnerClient.AcquireBuildSlotAsync)] = "null",
        [nameof(ISessionRunnerClient.ReleaseBuildSlotAsync)] = "false",
        [nameof(ISessionRunnerClient.StreamEventsAsync)] = "channel",
    };

    private static async Task Exercise(Func<Task<Wired>> open, string who, Dictionary<string, string> unchanged, List<string> wrong)
    {
        foreach (var member in Members())
        {
            var client = await open();
            try
            {
                client.Reset();
                var named = false;
                var arguments = member.GetParameters()
                    .Select(p => WireArgument(p.ParameterType, p.Name!, client, ref named)).ToArray();
                object? result = null;
                Exception? error = null;
                try
                {
                    result = member.Invoke(client.Client, arguments);
                    if (who == "http" && result is IAsyncEnumerable<SessionRunnerEvent> events)
                    {
                        await using var enumerator = events.GetAsyncEnumerator();
                        await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    else if (result is Task task)
                    {
                        await task.WaitAsync(TimeSpan.FromSeconds(5));
                        if (task.GetType().IsGenericType)
                            result = task.GetType().GetProperty("Result")!.GetValue(task);
                    }
                }
                catch (Exception ex)
                {
                    error = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
                    if (error is AggregateException { InnerException: { } buried })
                        error = buried;
                }

                var sent = client.Sent;
                var refused = error is NotSupportedException or HostStatsUnsupportedException || Unsupported(result);
                var kill = member.Name is nameof(ISessionRunnerClient.KillGenerationAsync)
                    or nameof(ISessionRunnerClient.StopGenerationAsync)
                    || (who == "phone" && member.Name == nameof(ISessionRunnerClient.CancelLaunchGenerationAsync));
                if (kill && !client.SawGenerationStop)
                    wrong.Add($"{who} {member.Name} did not send a generation stop");
                if (sent || refused)
                    continue;
                if (error is null && unchanged.TryGetValue(member.Name, out var expect) && Quiet(expect, result))
                    continue;
                wrong.Add($"{who} {member.Name} neither sent nor refused ({error?.GetType().Name}: {error?.Message})");
            }
            finally
            {
                if (client.Phone is not null)
                    await client.Phone.DisposeAsync();
                client.Http?.Dispose();
            }
        }
    }

    /// <summary>A named unsupported answer. It is a refusal, not a claim that the subject is gone.</summary>
    private static bool Unsupported(object? result) => result switch
    {
        VerificationCustodyStatus { State: VerificationCustodyState.UnsupportedBackend } => true,
        _ when PollStatus(result) is RunnerHostPollStatus.Unsupported => true,
        _ => false,
    };

    private static RunnerHostPollStatus? PollStatus(object? result)
    {
        var type = result?.GetType();
        if (type is not { IsGenericType: true } || type.GetGenericTypeDefinition() != typeof(RunnerHostPollResult<>))
            return null;
        return type.GetProperty("Status")!.GetValue(result) as RunnerHostPollStatus?;
    }

    private static bool Quiet(string expect, object? result) => expect switch
    {
        "null" => result is null,
        "false" => result is false,
        "epoch" => result is long epoch && epoch == 7,
        "channel" => result is IAsyncEnumerable<SessionRunnerEvent>,
        _ => false,
    };

    private static object? WireArgument(Type type, string name, Wired client, ref bool named)
    {
        if (type == typeof(CancellationToken))
            return client.Call.Token;
        if (type == typeof(Guid) && name.Equals("runnerStoreId", StringComparison.OrdinalIgnoreCase))
            return client.StoreId;
        if (type == typeof(AgentKind))
            return AgentKind.Codex;
        if (type == typeof(AgentLaunchSpec))
            return new AgentLaunchSpec("fake", AgentKind.ClaudeCode, "cmd", [], new Dictionary<string, string>(), "/tmp", 80, 24);
        if (type == typeof(WorkspaceRepositoryIdentityRequest))
            return new WorkspaceRepositoryIdentityRequest(RemoteSession, "/tmp", client.StoreId, DateTime.UnixEpoch);
        if (type == typeof(WorkspaceParkCommand))
            return new WorkspaceParkCommand(RemoteSession);
        return Argument(type, name, RemoteSession, ref named);
    }

    private static Wired NewHttp()
    {
        var handler = new RecordingHandler();
        var http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new SessionRunnerHttpClient(http, new SharedFactory(handler),
            Options.Create(new SessionRunnerSettings { BaseUrl = "http://runner.test" }));
        return new Wired(client, handler, null, null, http, Guid.Empty);
    }

    private static async Task<Wired> NewPhoneAsync()
    {
        var store = Guid.NewGuid();
        var socket = new FrameSocket();
        var connection = new PhoneHomeLiveConnection("runner-a", store, Guid.NewGuid(), 7,
            socket, new PhoneHomeLimits(), TimeProvider.System);
        connection.DispatchEligible = true;
        await Task.CompletedTask;
        return new Wired(new PhoneHomeRunnerClient(connection), null, socket, connection, null, store);
    }

    private sealed class Wired(
        ISessionRunnerClient client,
        RecordingHandler? handler,
        FrameSocket? socket,
        PhoneHomeLiveConnection? phone,
        HttpClient? http,
        Guid storeId)
    {
        public ISessionRunnerClient Client { get; } = client;
        public PhoneHomeLiveConnection? Phone { get; } = phone;
        public HttpClient? Http { get; } = http;
        public Guid StoreId { get; } = storeId;
        private readonly CancellationTokenSource _call = new();
        public CancellationTokenSource Call => socket?.Call ?? _call;
        public bool Sent => (handler?.Calls.Count ?? 0) + (socket?.Sent.Count ?? 0) > 0;
        public bool SawGenerationStop =>
            handler?.Calls.Any(call => call.Contains("kill-generation", StringComparison.Ordinal)) == true
            || socket?.Sent.Any(frame => frame.Operation == PhoneHomeOperation.KillGeneration) == true;

        public void Reset()
        {
            handler?.Calls.Clear();
            socket?.Sent.Clear();
            socket?.Arm();
        }
    }

    private sealed class SharedFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.PathAndQuery ?? "";
            Calls.Add($"{request.Method} {path}");
            var body = path.Contains("/events", StringComparison.Ordinal)
                ? ""
                : """{"ptyBackend":"x","ptyBackendRequested":"x","ptyBackendReason":"x","ptyBackendFellBack":false}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class FrameSocket : WebSocket
    {
        public List<PhoneHomeFrame> Sent { get; } = [];
        public CancellationTokenSource Call { get; private set; } = new();

        public void Arm()
        {
            if (!Call.IsCancellationRequested)
                Call.Dispose();
            Call = new CancellationTokenSource();
        }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) => throw new NotSupportedException();

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var frame = JsonSerializer.Deserialize<PhoneHomeFrame>(buffer.AsSpan(), PhoneHomeFraming.Json);
            if (frame is not null)
                Sent.Add(frame);
            Call.Cancel();
            return Task.CompletedTask;
        }

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            new(SendAsync(new ArraySegment<byte>(buffer.ToArray()), messageType, endOfMessage, cancellationToken));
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
