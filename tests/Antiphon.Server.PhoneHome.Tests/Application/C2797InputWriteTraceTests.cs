using System.Net;
using System.Net.Sockets;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2797. The answer "nothing was sent" is right only if both runner clients record what they write. A client that
/// forgets it would tell the caller to send a message again that is already in the session.
/// </summary>
[Category("Integration")]
[ParallelLimiter<PhoneHomeQueueLimit>]
public class C2797InputWriteTraceTests
{
    [Test]
    [Arguments("input", false)]
    [Arguments("input", true)]
    [Arguments("conditional", false)]
    [Arguments("conditional", true)]
    public async Task C2797_The_desktop_client_records_a_write_unless_its_connection_was_refused(string kind, bool accepted)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var lost = accepted ? LoseOneRequestAsync(listener) : Task.CompletedTask;
        if (!accepted) listener.Stop();
        using var http = new HttpClient();
        var client = new SessionRunnerHttpClient(http, null!, Options.Create(new SessionRunnerSettings { BaseUrl = url }));

        var trace = InputWriteTrace.Begin();
        await WriteAsync(client, kind, "a prompt", CancellationToken.None);

        trace.MayHaveLeft.ShouldBe(accepted);
        await lost;
    }

    [Test]
    [Arguments("input")]
    [Arguments("conditional")]
    public async Task C2797_The_phone_home_client_records_a_write_whose_answer_did_not_come(string kind)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync();
        await using var peer = await h.RecoverAsync();
        var operation = kind == "input" ? PhoneHomeOperation.Input : PhoneHomeOperation.ConditionalInput;
        peer.SilentFor(operation);
        var client = new RoutingSessionRunnerClient(h.Host.Directory);
        using var caller = new CancellationTokenSource();

        var trace = InputWriteTrace.Begin();
        var write = WriteAsync(client, kind, "a prompt", caller.Token, h.SessionId);
        await PhoneHomeOutageHarness.UntilAsync(() => peer.RequestCount(operation) == 1);
        caller.Cancel();
        await write;

        trace.MayHaveLeft.ShouldBeTrue();
    }

    /// <summary>CARD-2815. The real connection refuses a frame above its limit before it writes a byte of it.</summary>
    [Test]
    [Arguments("input")]
    [Arguments("conditional")]
    public async Task C2815_The_phone_home_client_records_no_write_of_a_message_above_the_limit(string kind)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync();
        await using var peer = await h.RecoverAsync();
        var client = new RoutingSessionRunnerClient(h.Host.Directory);

        var trace = InputWriteTrace.Begin();
        var refused = await Should.ThrowAsync<PhoneHomeTransportException>(() => WriteAsync(
            client, kind, new string('x', PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes), CancellationToken.None, h.SessionId));

        refused.Code.ShouldBe(PhoneHomeProblemTypes.MessageTooLarge);
        trace.MayHaveLeft.ShouldBeFalse();
        peer.RequestCount(kind == "input" ? PhoneHomeOperation.Input : PhoneHomeOperation.ConditionalInput).ShouldBe(0);
    }

    [Test]
    public async Task C2797_A_refused_write_does_not_take_back_an_earlier_one_and_an_Esc_is_no_message()
    {
        static Task Refused() => Task.FromException(new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        var trace = InputWriteTrace.Begin();

        await InputWriteTrace.WriteAsync("\u001b", () => Task.CompletedTask);
        trace.MayHaveLeft.ShouldBeFalse();

        await InputWriteTrace.WriteAsync("a prompt", () => Task.CompletedTask);
        await Should.ThrowAsync<HttpRequestException>(() => InputWriteTrace.WriteAsync("\r", Refused));
        trace.MayHaveLeft.ShouldBeTrue();

        InputWriteTrace.Begin().MayHaveLeft.ShouldBeFalse("each request has its own record");
    }

    /// <summary>One failed write. How it fails is not the question here.</summary>
    private static async Task WriteAsync(
        Antiphon.Server.Application.Interfaces.ISessionRunnerClient client, string kind, string input, CancellationToken ct, Guid? session = null)
    {
        var id = session ?? Guid.NewGuid();
        try
        {
            if (kind == "input")
                await client.SendInputAsync(id, input, ct);
            else
                (await client.SendConditionalInputAsync(id, new(DateTime.UtcNow, 1, input), ct))
                    .Outcome.ShouldBe(ConditionalInputOutcomes.Unknown);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
        }
    }

    private static async Task LoseOneRequestAsync(TcpListener listener)
    {
        using var connection = await listener.AcceptTcpClientAsync();
        (await connection.GetStream().ReadAsync(new byte[1])).ShouldBe(1);
    }
}
