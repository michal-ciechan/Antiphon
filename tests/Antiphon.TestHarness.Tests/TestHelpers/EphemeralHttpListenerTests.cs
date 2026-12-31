using System.Net;
using System.Net.Sockets;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-1808: a failed <see cref="HttpListener.Start"/> closes that listener, so the
/// stolen-port retry must bind a fresh listener on every attempt.
/// </summary>
[Category("Unit")]
public sealed class EphemeralHttpListenerTests
{
    [Test]
    public async Task Stolen_port_retries_on_a_fresh_listener()
    {
        var thief = new TcpListener(IPAddress.Loopback, 0);
        thief.Start();
        var stolen = ((IPEndPoint)thief.LocalEndpoint).Port;
        using var thief6 = StealIPv6Loopback(stolen);
        var attempts = 0;
        HttpListener? listener = null;
        try
        {
            var baseUrl = EphemeralHttpListener.BindLoopback(out listener, () => attempts++ == 0
                ? new EphemeralHttpListener.PortReservation(stolen, () => { })
                : EphemeralHttpListener.ReserveLoopbackPort());

            // A busy host can steal the next reserved port too. The first Start must fail, and a
            // later attempt must bind, never past the helper's own eight tries.
            attempts.ShouldBeInRange(2, 8, "a stolen port fails the first Start and a later attempt binds, within the helper's own limit");
            listener.IsListening.ShouldBeTrue();
            new Uri(baseUrl).Port.ShouldNotBe(stolen);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var get = http.GetAsync(baseUrl + "probe");
            var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(30));
            context.Request.Url!.AbsolutePath.ShouldBe("/probe");
            context.Response.StatusCode = (int)HttpStatusCode.NoContent;
            context.Response.Close();
            (await get).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }
        finally
        {
            listener?.Close();
            thief.Stop();
        }
    }

    [Test]
    public void Exhausted_retries_report_the_bind_failure()
    {
        var thief = new TcpListener(IPAddress.Loopback, 0);
        thief.Start();
        var stolen = ((IPEndPoint)thief.LocalEndpoint).Port;
        using var thief6 = StealIPv6Loopback(stolen);
        var attempts = 0;
        try
        {
            var error = Should.Throw<InvalidOperationException>(() => EphemeralHttpListener.BindLoopback(out _, () =>
            {
                attempts++;
                return new EphemeralHttpListener.PortReservation(stolen, () => { });
            }));

            attempts.ShouldBe(8);
            error.GetType().ShouldBe(typeof(InvalidOperationException), "a disposed-listener retry is an ObjectDisposedException, not the exhausted bind");
            error.InnerException.ShouldBeOfType<HttpListenerException>();
        }
        finally
        {
            thief.Stop();
        }
    }

    // HttpListener binds the first address localhost resolves to. That is ::1 on macOS (and in some
    // Linux containers), where an IPv4-only thief steals nothing, so hold the same port on IPv6
    // loopback as well. A host without IPv6 loopback has only the IPv4 thief to collide with.
    private static TcpListener? StealIPv6Loopback(int port)
    {
        var thief = new TcpListener(IPAddress.IPv6Loopback, port);
        try
        {
            thief.Start();
            return thief;
        }
        catch (SocketException)
        {
            thief.Dispose();
            return null;
        }
    }
}
