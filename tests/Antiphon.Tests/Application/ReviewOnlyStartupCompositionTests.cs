using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Antiphon.Postgres;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Composition;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.HostLoad;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

// GitHub #184 follow-up: composes the server as Program does (AntiphonComposition.AddAntiphonServices) with
// ReviewOnly:Enabled=true, lists every hosted service it registers, and fails on any that polls the session runner or the
// runner directory. A full host runs the same check to prove it finds the runner pollers review-only mode removes.
//
// "Polls" is read from the code: starting at a hosted service's StartAsync/ExecuteAsync/StopAsync, the check follows every
// call (async state machines, lambdas, and interface or virtual calls to each implementation the composition registers)
// and flags a runner read that names no session or task: the runner's session list, a describe or inventory through the
// directory, a capability or host-stats probe, a host poll. The walk does not enter a method that takes an id (a Guid) or
// a stored row (a Domain entity): that acts on work the host already holds, and a review-only host holds none for a runner.
[Category("Unit")]
public sealed class ReviewOnlyStartupCompositionTests
{
    [Test]
    public void A_review_only_host_starts_no_hosted_service_that_polls_the_session_runner()
    {
        var services = Compose(reviewOnly: true);
        var hosted = HostedServices(services);
        var calls = new RunnerCallGraph(services);

        foreach (var type in hosted)
            Console.WriteLine("review-only hosted service: " + type.FullName);
        hosted.ShouldContain(typeof(ReviewOnlyComposition.StartupNotice));
        foreach (var removed in ReviewOnlyComposition.RunnerServices)
            hosted.ShouldNotContain(removed);
        var polling = hosted.Select(calls.PollPath).OfType<string>().ToArray();
        foreach (var path in polling)
            Console.WriteLine("review-only poller: " + path);
        polling.ShouldBeEmpty("a review-only host has no session runner; add these to ReviewOnlyComposition.RunnerServices:\n"
            + string.Join("\n", polling));
    }

    [Test]
    public void A_review_only_host_with_messaging_on_reads_ask_traffic_without_the_agent_channel_bridge()
    {
        // GitHub #225: the ask consumer is the one inbound reader; the agent chat services are not started.
        var services = Compose(reviewOnly: true, messaging: true);
        var hosted = HostedServices(services);
        var calls = new RunnerCallGraph(services);

        foreach (var type in hosted)
            Console.WriteLine("review-only + messaging hosted service: " + type.FullName);
        hosted.ShouldContain(typeof(AskInboundHostedService));
        hosted.ShouldNotContain(typeof(ChannelBridgeService));
        hosted.ShouldNotContain(typeof(Antiphon.Server.Infrastructure.Supervision.ChannelOutboundHostedService));
        hosted.ShouldNotContain(typeof(Antiphon.Server.Infrastructure.Messaging.InboundUnconsumedEventConsumer));
        calls.PollPath(typeof(AskInboundHostedService)).ShouldBeNull("the ask consumer never reads the session runner");
        services.ShouldContain(d => d.IsKeyedService && d.ServiceType == typeof(Antiphon.Messaging.Client.IAntiphonMessagingConsumer)
            && Equals(d.ServiceKey, AskInboundHostedService.ConsumerKey), "it reads with its own consumer (its own group)");
    }

    [Test]
    public void A_full_host_starts_the_runner_pollers_and_the_check_finds_them()
    {
        var services = Compose(reviewOnly: false);
        var hosted = HostedServices(services);
        var calls = new RunnerCallGraph(services);

        // Every service review-only mode removes is registered by the real host, under the type the removal matches
        // (the host-load pump is a factory registration).
        foreach (var poller in ReviewOnlyComposition.RunnerServices)
            hosted.ShouldContain(poller);
        var polling = hosted.Where(type => calls.PollPath(type) is not null).ToArray();
        foreach (var type in polling)
            Console.WriteLine("full host poller: " + calls.PollPath(type));
        polling.ShouldContain(typeof(HostLoadIngestPump), "the pump lists the runners and reads each one's host-load history");
        polling.ShouldContain(typeof(HostStatsPollService));
        polling.ShouldContain(typeof(SessionReconciliationHostedService));
        polling.ShouldBeSubsetOf(ReviewOnlyComposition.RunnerServices,
            "every hosted service that polls a runner is one review-only mode removes");
    }

    /// <summary>The server's composition, as Program runs it, over a configuration that names only what the test sets.</summary>
    private static IServiceCollection Compose(bool reviewOnly, bool? messaging = null)
    {
        var root = Directory.CreateTempSubdirectory("antiphon-review-only-composition-");
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Production,
                ContentRootPath = root.FullName,
            });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                // Never opened: the test only reads the registrations.
                ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Port=1;Database=antiphon;Username=antiphon;Password=unused",
                [ReviewOnlyComposition.ReviewOnlyKey] = reviewOnly ? "true" : "false",
            });
            if (messaging is { } on)
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [ReviewOnlyComposition.MessagingKey] = on ? "true" : "false" });
            var postgres = builder.Configuration.GetSection(PostgresSettings.SectionName).Get<PostgresConnectionSettings>()
                ?? new PostgresConnectionSettings();
            builder.AddAntiphonServices(builder.Configuration.GetConnectionString("DefaultConnection"), postgres);
            return builder.Services;
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static Type[] HostedServices(IServiceCollection services) => services
        .Where(d => d.ServiceType == typeof(IHostedService) && !d.IsKeyedService)
        .Select(d => ReviewOnlyComposition.ImplementationTypeOf(d)
            ?? throw new InvalidOperationException("A hosted service registration does not name the type it builds."))
        .Distinct()
        .ToArray();

    /// <summary>The calls reachable from a hosted service's lifecycle methods, over the composition's registrations.</summary>
    private sealed class RunnerCallGraph
    {
        private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
            | BindingFlags.Static | BindingFlags.DeclaredOnly;

        /// <summary>The session runner and the runner directory. Calls into them are the boundary: a read is flagged, nothing is followed inside.</summary>
        private static readonly Type[] RunnerSeams =
        [
            typeof(ISessionRunnerDirectory),
            typeof(ISessionRunnerClient),
            typeof(IRunnerHostPollClient),
            typeof(IDirectWorkspaceSlotClient),
        ];

        private static readonly string[] HostedEntryPoints =
            ["StartAsync", "ExecuteAsync", "StopAsync", "StartingAsync", "StartedAsync", "StoppingAsync", "StoppedAsync"];

        private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => (OpCode)f.GetValue(null)!)
            .ToDictionary(op => op.Value);

        private readonly Type[] _registered;
        private readonly Dictionary<MethodBase, MethodBase[]> _callees = new();
        private readonly Dictionary<MethodBase, MethodBase[]> _dispatch = new();

        public RunnerCallGraph(IServiceCollection services) =>
            _registered = services.Select(ReviewOnlyComposition.ImplementationTypeOf)
                .OfType<Type>()
                .Where(type => type is { IsAbstract: false, IsInterface: false, ContainsGenericParameters: false })
                .Distinct()
                .ToArray();

        /// <summary>The first call path from the hosted service to a runner fleet read, or null.</summary>
        public string? PollPath(Type hosted)
        {
            var entries = SelfAndOurBases(hosted)
                .SelectMany(type => type.GetMethods(Declared))
                .Where(method => HostedEntryPoints.Any(name => method.Name == name || method.Name.EndsWith("." + name, StringComparison.Ordinal)))
                .Cast<MethodBase>()
                .SelectMany(Dispatch)
                .Distinct()
                .ToArray();
            var seen = new HashSet<MethodBase>(entries);
            var queue = new Queue<(MethodBase Method, string Path)>(entries.Select(m => (m, Describe(m))));
            while (queue.TryDequeue(out var node))
            {
                foreach (var callee in Callees(node.Method))
                {
                    if (callee.DeclaringType is { } owner && IsRunnerSeam(owner))
                    {
                        if (IsFleetRead(callee))
                            return node.Path + " -> " + owner.Name + "." + callee.Name;
                        if (!ReferenceEquals(owner, hosted) && !IsSelfCall(hosted, owner))
                            continue;
                    }

                    foreach (var target in Dispatch(callee))
                        if (seen.Add(target))
                            queue.Enqueue((target, node.Path + " -> " + Describe(target)));
                }
            }

            return null;
        }

        private static bool IsSelfCall(Type hosted, Type owner) => hosted.IsAssignableTo(owner) && IsRunnerSeam(hosted);

        private static bool IsRunnerSeam(Type type) => RunnerSeams.Any(type.IsAssignableTo);

        /// <summary>A read of the runner fleet: no session or task named, and a list, probe, describe, get or poll.</summary>
        private static bool IsFleetRead(MethodBase method)
        {
            if (IsWorkScoped(method))
                return false;
            // An explicit interface implementation is named Namespace.IInterface.Member.
            var name = method.Name[(method.Name.LastIndexOf('.') + 1)..];
            name = name.StartsWith("get_", StringComparison.Ordinal) ? name[4..] : name;
            // The directory's runner list and polling resolve are in memory; the call on what they hand out is the read.
            return new[] { "List", "Probe", "Describe", "Get", "Poll", "ReadCapabilities" }.Any(verb => name.StartsWith(verb, StringComparison.Ordinal))
                && name.EndsWith("Async", StringComparison.Ordinal);
        }

        /// <summary>A method that names a session, task, card or review by id, or takes its stored row, acts on work the host holds.</summary>
        private static bool IsWorkScoped(MethodBase method) => method.GetParameters().Any(p =>
            p.ParameterType == typeof(Guid) || p.ParameterType == typeof(Guid?)
            || p.ParameterType.Namespace == typeof(Antiphon.Server.Domain.Entities.AgentSession).Namespace);

        private static IEnumerable<Type> SelfAndOurBases(Type type)
        {
            for (var current = type; current is not null && IsOurs(current); current = current.BaseType)
                yield return current;
        }

        private static bool IsOurs(Type type) => type.Assembly.GetName().Name?.StartsWith("Antiphon", StringComparison.Ordinal) == true;

        private static string Describe(MethodBase method)
        {
            var owner = method.DeclaringType!;
            // An async state machine or a lambda closure reads better as the method that owns it.
            return owner.IsDefined(typeof(CompilerGeneratedAttribute)) && owner.DeclaringType is { } outer
                ? outer.Name + "." + owner.Name
                : owner.Name + "." + method.Name;
        }

        /// <summary>What a call site can run: the method itself, its async or iterator body, and each registered override or implementation.</summary>
        private MethodBase[] Dispatch(MethodBase callee)
        {
            if (_dispatch.TryGetValue(callee, out var known))
                return known;
            var targets = new List<MethodBase>();
            var owner = callee.DeclaringType;
            if (owner is not null && IsOurs(owner))
            {
                if (owner.IsInterface && callee is MethodInfo interfaceMethod)
                {
                    if (!interfaceMethod.IsAbstract)
                        targets.Add(interfaceMethod);
                    foreach (var type in _registered.Where(type => type.IsAssignableTo(owner)))
                    {
                        InterfaceMapping map;
                        try { map = type.GetInterfaceMap(owner); }
                        catch (ArgumentException) { continue; }
                        var index = Array.FindIndex(map.InterfaceMethods, m => m.MetadataToken == interfaceMethod.MetadataToken && m.Module == interfaceMethod.Module);
                        if (index >= 0)
                            targets.Add(map.TargetMethods[index]);
                    }
                }
                else if (callee is MethodInfo { IsVirtual: true, IsFinal: false } virtualMethod)
                {
                    if (!virtualMethod.IsAbstract)
                        targets.Add(virtualMethod);
                    var root = virtualMethod.GetBaseDefinition();
                    foreach (var type in _registered.Where(type => type != owner && type.IsAssignableTo(owner)))
                        targets.AddRange(type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                            .Where(m => m.DeclaringType == type && m.GetBaseDefinition() == root));
                }
                else
                {
                    targets.Add(callee);
                }
            }

            // A method that takes an id or a stored row acts on a given session, task, card or review: work, not a poll.
            targets.RemoveAll(IsWorkScoped);
            foreach (var target in targets.ToArray())
                if (target.GetCustomAttribute<StateMachineAttribute>()?.StateMachineType is { } machine
                    && machine.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) is { } moveNext)
                    targets.Add(moveNext);
            return _dispatch[callee] = targets.Distinct().ToArray();
        }

        /// <summary>Every method a body calls, constructs or takes a delegate to.</summary>
        private MethodBase[] Callees(MethodBase method)
        {
            if (_callees.TryGetValue(method, out var known))
                return known;
            var callees = new List<MethodBase>();
            byte[]? il;
            try { il = method.GetMethodBody()?.GetILAsByteArray(); }
            catch (Exception) { il = null; }
            for (var i = 0; il is not null && i < il.Length;)
            {
                var twoBytes = il[i] == 0xFE && i + 1 < il.Length;
                if (!OpCodesByValue.TryGetValue(twoBytes ? unchecked((short)(0xFE00 | il[i + 1])) : il[i], out var op))
                    break;
                i += twoBytes ? 2 : 1;

                if (op.OperandType == OperandType.InlineMethod && Resolve(method, BitConverter.ToInt32(il, i)) is { } callee)
                    callees.Add(callee);
                i += op.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                    _ => 4,
                };
            }

            return _callees[method] = callees.Distinct().ToArray();
        }

        private static MethodBase? Resolve(MethodBase method, int token)
        {
            try
            {
                var resolved = method.Module.ResolveMethod(token,
                    method.DeclaringType is { IsGenericType: true } owner ? owner.GetGenericArguments() : null,
                    method.IsGenericMethod ? method.GetGenericArguments() : null);
                return resolved is MethodInfo { IsGenericMethod: true, IsGenericMethodDefinition: false } generic
                    && generic.DeclaringType is { } declaring && IsOurs(declaring)
                    ? generic.GetGenericMethodDefinition()
                    : resolved;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
