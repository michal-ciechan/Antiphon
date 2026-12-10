using System.Net.WebSockets;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2398. A silent phone-home server socket aborts on the test clock.</summary>
[Category("Unit")]
public class PhoneHomeServerHeartbeatDeadlineTests
{
    [Test]
    public async Task silent_socket_aborts_inside_the_deadline()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));
        var socket = new PhoneHomeTestWebSocket();
        await using var connection = new PhoneHomeLiveConnection(
            "server2", Guid.NewGuid(), Guid.NewGuid(), 4, socket,
            new PhoneHomeLimits(), clock, heartbeatDeadline: TimeSpan.FromSeconds(60));
        var loop = connection.ReceiveLoopAsync(CancellationToken.None);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(60));
            var finished = await Task.WhenAny(loop, Task.Delay(TimeSpan.FromSeconds(5)));
            finished.ShouldBe(loop);
            if (loop.IsFaulted)
                loop.Exception!.GetBaseException().ShouldBeOfType<WebSocketException>();
            connection.LastDisconnectReason.ShouldBe("heartbeat_deadline");
            connection.SocketOpen.ShouldBeFalse();
            connection.TryRecordDisconnect("transport_abort").ShouldBeFalse();
            connection.LastDisconnectReason.ShouldBe("heartbeat_deadline");
        }
        finally
        {
            await connection.DisposeAsync();
            try { await loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* the red witness is still in ReadFrameAsync */ }
        }
    }
}
