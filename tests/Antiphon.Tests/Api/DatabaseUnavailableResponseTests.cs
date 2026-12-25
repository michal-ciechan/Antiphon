using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Antiphon.Resilience;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Resilience;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

/// <summary>
/// CARD-0570: a request whose first database connection cannot be opened answers 503 with Retry-After, not the generic
/// 500 of a code defect. Every failure here is the real exception Npgsql and EF raise against a loopback listener that
/// refuses, closes, stays silent or answers with a PostgreSQL error. A failure after a connection opened (a command
/// timeout, a lost connection, a deadlock, a constraint, a terminated session) may follow a write and keeps the 500.
/// No child process; the silent cases wait for a 1 s Npgsql timeout, every other fake server gets 5 s to answer.
/// </summary>
[Category("Unit")]
public sealed class DatabaseUnavailableResponseTests
{
    public enum Startup { Fatal, Close, Silent }

    [Test]
    public async Task A_refused_connection_answers_503_with_retry_after()
    {
        var connectionString = RefusedConnectionString();
        await AssertUnavailable(() => Query(connectionString));
    }

    [Test]
    [Arguments("57P03", "the database system is starting up")]
    [Arguments("57P03", "the database system is shutting down")]
    [Arguments("53300", "sorry, too many clients already")]
    public async Task A_server_that_refuses_the_session_at_startup_answers_503(string sqlState, string message)
    {
        await using var server = FakePostgres.Start(Startup.Fatal, sqlState, message);
        await AssertUnavailable(() => Query(server.ConnectionString()));
    }

    [Test]
    [Arguments("28P01", "password authentication failed for user \"fake\"")]
    [Arguments("3D000", "database \"fake\" does not exist")]
    [Arguments("08P01", "invalid length of startup packet")]
    public async Task A_startup_refusal_that_is_not_an_outage_keeps_the_500(string sqlState, string message)
    {
        await using var server = FakePostgres.Start(Startup.Fatal, sqlState, message);
        await AssertDefect(() => Query(server.ConnectionString()),
            logged => logged.ShouldBeOfType<PostgresException>().SqlState.ShouldBe(sqlState));
    }

    [Test]
    public async Task A_connection_lost_during_startup_answers_503()
    {
        // A port proxy whose backend is gone (Docker Desktop during a WSL restart) accepts and then closes.
        await using var server = FakePostgres.Start(Startup.Close);
        await AssertUnavailable(() => Query(server.ConnectionString()));
    }

    [Test]
    public async Task A_timed_out_connection_attempt_answers_503()
    {
        await using var server = FakePostgres.Start(Startup.Silent);
        await AssertUnavailable(() => Query(server.ConnectionString(timeout: 1)));
    }

    [Test]
    public async Task A_connect_failure_wrapped_by_EF_or_a_retry_limit_answers_503()
    {
        var connectionString = RefusedConnectionString();
        Func<Exception, Exception>[] wrappers =
        [
            inner => new RetryLimitExceededException("The maximum number of retries (6) was exceeded.", inner),
            inner => new InvalidOperationException("An exception has been raised that is likely due to a transient failure.", inner),
            inner => new DbUpdateException("An error occurred while saving the entity changes.", inner),
        ];
        foreach (var wrap in wrappers)
        {
            await AssertUnavailable(async () =>
            {
                try
                {
                    await Query(connectionString);
                }
                catch (Exception e)
                {
                    throw wrap(e);
                }
            });
        }
    }

    [Test]
    [NotInParallel("antiphon-resilience-meter")]
    public async Task A_retried_read_that_never_connects_answers_503()
    {
        // Each attempt is a new context with its own connect failure; the retry rethrows the last attempt's.
        var attempts = new AttemptCounter();
        await using var services = RetryingReads(RefusedConnectionString(), attempts);
        var executor = services.GetRequiredService<DatabaseResilienceExecutor>();
        await AssertUnavailable(() => executor.ExecuteReadAsync(
            ResilienceOperations.LlmProvidersList, (db, ct) => db.LlmProviders.AsNoTracking().CountAsync(ct), CancellationToken.None));
        attempts.Count.ShouldBe(3);
    }

    [Test]
    public async Task A_refused_sync_query_answers_503()
    {
        var connectionString = RefusedConnectionString();
        await AssertUnavailable(() =>
        {
            using var db = Context(connectionString);
            _ = db.Users.Any();
            return Task.CompletedTask;
        });
    }

    [Test]
    public async Task A_connect_failure_after_an_earlier_sync_open_keeps_the_500()
    {
        await using var server = FakePostgres.Start();
        var refused = RefusedConnectionString();
        await AssertDefect(async () =>
        {
            using (var first = Context(server.ConnectionString()))
            {
                first.Database.OpenConnection();
                first.Database.CloseConnection();
            }

            await Query(refused);
        }, logged => logged.ShouldBeOfType<NpgsqlException>().InnerException.ShouldBeOfType<SocketException>());
    }

    [Test]
    public async Task A_connect_failure_after_an_earlier_connection_opened_keeps_the_500()
    {
        // The earlier connection could have written; the request is not presented as safe to repeat.
        await using var server = FakePostgres.Start();
        var refused = RefusedConnectionString();
        await AssertDefect(async () =>
        {
            await using (var first = Context(server.ConnectionString()))
            {
                await first.Database.OpenConnectionAsync();
                await first.Database.CloseConnectionAsync();
            }

            await Query(refused);
        }, logged => logged.ShouldBeOfType<NpgsqlException>().InnerException.ShouldBeOfType<SocketException>());
    }

    [Test]
    [Arguments("silent")]
    [Arguments("close")]
    [Arguments("57P01")]
    [Arguments("40P01")]
    [Arguments("23505")]
    public async Task A_failure_after_the_connection_opened_keeps_the_500(string answer)
    {
        await using var server = FakePostgres.Start(queryAnswer: answer);
        await AssertDefect(() => Query(server.ConnectionString()), logged =>
        {
            switch (answer)
            {
                case "silent":
                    logged.ShouldBeOfType<NpgsqlException>().InnerException.ShouldBeOfType<TimeoutException>();
                    break;
                case "close":
                    logged.ShouldBeOfType<NpgsqlException>().InnerException.ShouldBeAssignableTo<IOException>();
                    break;
                default:
                    logged.ShouldBeOfType<PostgresException>().SqlState.ShouldBe(answer);
                    break;
            }
        });
    }

    [Test]
    public async Task A_transient_shape_thrown_without_a_connect_failure_keeps_the_500()
    {
        Exception[] shapes =
        [
            new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt")),
            new PostgresException("the database system is starting up", "FATAL", "FATAL", "57P03"),
        ];
        foreach (var shape in shapes)
            await AssertDefect(() => throw shape, logged => logged.ShouldBeSameAs(shape));
    }

    private static async Task Query(string connectionString)
    {
        await using var db = Context(connectionString);
        await db.Users.AnyAsync();
    }

    private static async Task AssertUnavailable(Func<Task> request)
    {
        var (context, body, logger) = await Invoke(request);

        context.Response.StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable,
            string.Join(Environment.NewLine, logger.Entries.Select(entry => entry.Exception?.ToString())));
        context.Response.Headers.RetryAfter.ToString().ShouldBe(ExceptionMiddleware.DatabaseRetryAfterSeconds.ToString(CultureInfo.InvariantCulture));
        using var problem = await Problem(body);
        problem.RootElement.GetProperty("code").GetString().ShouldBe(ExceptionMiddleware.DatabaseUnavailableCode);
        problem.RootElement.GetProperty("detail").GetString()!.ShouldContain("database is not reachable");
        logger.Entries.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Warning);
    }

    private static async Task AssertDefect(Func<Task> request, Action<Exception> loggedFailure)
    {
        var (context, body, logger) = await Invoke(request);

        context.Response.StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);
        context.Response.Headers.ContainsKey("Retry-After").ShouldBeFalse();
        using var problem = await Problem(body);
        problem.RootElement.GetProperty("detail").GetString().ShouldBe("An unexpected error occurred.");
        var entry = logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Error);
        // Npgsql EF's default execution strategy wraps a transient provider error in one InvalidOperationException.
        var logged = entry.Exception.ShouldNotBeNull();
        loggedFailure(logged is InvalidOperationException { InnerException: { } provider } ? provider : logged);
    }

    private static async Task<(DefaultHttpContext Context, MemoryStream Body, RecordingLogger<ExceptionMiddleware> Logger)> Invoke(
        Func<Task> request)
    {
        var logger = new RecordingLogger<ExceptionMiddleware>();
        var context = new DefaultHttpContext();
        var body = new MemoryStream();
        context.Response.Body = body;
        await new ExceptionMiddleware(_ => request(), logger).InvokeAsync(context);
        return (context, body, logger);
    }

    private static async Task<JsonDocument> Problem(MemoryStream body)
    {
        body.Position = 0;
        return await JsonDocument.ParseAsync(body);
    }

    private static ServiceProvider RetryingReads(string connectionString, AttemptCounter attempts)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAntiphonResilience(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.PostConfigure<ResilienceSettings>(settings =>
        {
            settings.Enabled = true;
            settings.BaseDelayMilliseconds = 1;
            settings.MaxDelayMilliseconds = 1;
            settings.MaxRetryAttempts = 2;
            // The first attempt also builds the EF model and query; only the retry path is under test, not the deadline.
            settings.AttemptTimeoutSeconds = 60;
            settings.TotalTimeoutSeconds = 120;
            settings.CircuitBreaker.SamplingDurationSeconds = 120;
        });
        services.AddSingleton(new DatabaseResilienceName("card-0570-" + Guid.NewGuid().ToString("N")));
        services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
        services.AddSingleton<IDatabaseReadObserver>(attempts);
        services.AddSingleton(sp => new DatabaseResilienceExecutor(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<DatabaseAttemptExecutor>(),
            sp.GetRequiredService<IOptionsMonitor<ResilienceSettings>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<DatabaseResilienceName>(),
            observer: sp.GetRequiredService<IDatabaseReadObserver>()));
        return services.BuildServiceProvider();
    }

    private sealed class AttemptCounter : IDatabaseReadObserver
    {
        private int _count;
        public int Count => _count;
        public void OnAttemptEnded(AppDbContext context) => Interlocked.Increment(ref _count);
    }

    private static AppDbContext Context(string connectionString) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options);

    private static string RefusedConnectionString()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return FakePostgres.ConnectionString(port);
    }

    /// <summary>
    /// Just enough of the PostgreSQL wire protocol for Npgsql to raise its own exceptions: answers SSL/GSS requests
    /// with 'N', then fails the startup as asked, or completes it and answers the first query as asked.
    /// </summary>
    private sealed class FakePostgres : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _clients = [];
        private Task _accept = Task.CompletedTask;

        public static FakePostgres Start(Startup? startup = null, string sqlState = "", string message = "", string queryAnswer = "")
        {
            var server = new FakePostgres();
            server._listener.Start();
            server._accept = server.AcceptAsync(startup, sqlState, message, queryAnswer);
            return server;
        }

        public string ConnectionString(int timeout = 5) => ConnectionString(((IPEndPoint)_listener.LocalEndpoint).Port, timeout);

        public static string ConnectionString(int port, int timeout = 5) =>
            $"Host=127.0.0.1;Port={port};Database=fake;Username=fake;Password=fake;Pooling=false;Timeout={timeout};Command Timeout=1;" +
            "Cancellation Timeout=-1;SSL Mode=Disable;Server Compatibility Mode=NoTypeLoading";

        private async Task AcceptAsync(Startup? startup, string sqlState, string message, string queryAnswer)
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    lock (_clients)
                        _clients.Add(client);
                    _ = ServeAsync(client, startup, sqlState, message, queryAnswer);
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
            }
        }

        private async Task ServeAsync(TcpClient client, Startup? startup, string sqlState, string message, string queryAnswer)
        {
            try
            {
                var stream = client.GetStream();
                var token = _stop.Token;
                while (true)
                {
                    var packet = await ReadStartupPacket(stream, token);
                    var code = BinaryPrimitives.ReadInt32BigEndian(packet);
                    if (code is 80877103 or 80877104)
                    {
                        await stream.WriteAsync("N"u8.ToArray(), token);
                        continue;
                    }

                    if (code == 80877102)
                    {
                        client.Close();
                        return;
                    }

                    break;
                }

                switch (startup)
                {
                    case Startup.Fatal:
                        await stream.WriteAsync(Error("FATAL", sqlState, message), token);
                        client.Close();
                        return;
                    case Startup.Close:
                        client.Close();
                        return;
                    case Startup.Silent:
                        await Task.Delay(Timeout.Infinite, token);
                        return;
                }

                await stream.WriteAsync(Concat(
                    Message('R', [0, 0, 0, 0]),
                    Message('S', Encoding.UTF8.GetBytes("server_version\u000016.0\u0000")),
                    Message('S', Encoding.UTF8.GetBytes("client_encoding\u0000UTF8\u0000")),
                    Message('S', Encoding.UTF8.GetBytes("integer_datetimes\u0000on\u0000")),
                    Message('K', [0, 0, 0, 1, 0, 0, 0, 2]),
                    Message('Z', "I"u8.ToArray())), token);

                while (true)
                {
                    var type = await ReadMessageType(stream, token);
                    if (type == 'X')
                    {
                        client.Close();
                        return;
                    }

                    if (type is not ('S' or 'Q'))
                        continue;
                    switch (queryAnswer)
                    {
                        case "silent":
                            await Task.Delay(Timeout.Infinite, token);
                            return;
                        case "close":
                            client.Close();
                            return;
                        case "57P01":
                            await stream.WriteAsync(Error("FATAL", "57P01", "terminating connection due to administrator command"), token);
                            client.Close();
                            return;
                        default:
                            await stream.WriteAsync(Concat(Error("ERROR", queryAnswer, "fake failure"), Message('Z', "I"u8.ToArray())), token);
                            break;
                    }
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static async Task<byte[]> ReadStartupPacket(NetworkStream stream, CancellationToken token)
        {
            var length = new byte[4];
            await stream.ReadExactlyAsync(length, token);
            var body = new byte[BinaryPrimitives.ReadInt32BigEndian(length) - 4];
            await stream.ReadExactlyAsync(body, token);
            return body;
        }

        private static async Task<char> ReadMessageType(NetworkStream stream, CancellationToken token)
        {
            var header = new byte[5];
            await stream.ReadExactlyAsync(header, token);
            var body = new byte[BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1)) - 4];
            await stream.ReadExactlyAsync(body, token);
            return (char)header[0];
        }

        private static byte[] Error(string severity, string sqlState, string message) =>
            Message('E', Encoding.UTF8.GetBytes(
                $"S{severity}\u0000V{severity}\u0000C{sqlState}\u0000M{message}\u0000\u0000"));

        private static byte[] Message(char type, byte[] body)
        {
            var message = new byte[5 + body.Length];
            message[0] = (byte)type;
            BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(1), body.Length + 4);
            body.CopyTo(message, 5);
            return message;
        }

        private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            lock (_clients)
            {
                foreach (var client in _clients)
                    client.Dispose();
            }

            await _accept;
            _stop.Dispose();
        }
    }
}
