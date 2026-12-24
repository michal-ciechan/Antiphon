using System.Net;
using System.Net.Sockets;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2722: the stub APIs of TaskCeilingScriptTests and DelegateScriptBindDiagnosisTests failed their Dispose with
/// "HttpListenerException: Address already in use" in whole-project runs, when another test took the stub's port as
/// it was released. Shutdown must not need the port again once it has let it go.
/// </summary>
[Category("Unit")]
public sealed class EphemeralHttpListenerShutdownTests
{
    [Test]
    public void A_port_taken_while_the_pump_unwinds_does_not_fail_shutdown()
    {
        var baseUrl = EphemeralHttpListener.BindLoopback(out var listener);
        var port = new Uri(baseUrl).Port;
        var thieves = new List<TcpListener>();
        using var cts = new CancellationTokenSource();
        // The stubs' pump returns when GetContextAsync faults; this one takes the port first, as another test may.
        var pump = Task.Run(async () =>
        {
            try { await listener.GetContextAsync(); }
            catch (Exception) { }
            Steal(IPAddress.Loopback);
            Steal(IPAddress.IPv6Loopback);
        });
        try
        {
            Should.NotThrow(() => EphemeralHttpListener.Shutdown(listener, cts, pump));
            pump.IsCompleted.ShouldBeTrue();
            thieves.ShouldNotBeEmpty("the released port must be taken, or this proves nothing");
        }
        finally
        {
            foreach (var thief in thieves) thief.Stop();
        }

        void Steal(IPAddress address)
        {
            var thief = new TcpListener(address, port);
            try
            {
                thief.Start();
                lock (thieves) thieves.Add(thief);
            }
            catch (SocketException)
            {
                // No IPv6 loopback on this host, or the port is still held: the IPv4 thief decides.
            }
        }
    }
}
