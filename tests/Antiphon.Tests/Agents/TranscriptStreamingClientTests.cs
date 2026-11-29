using System.Net;
using System.Text;
using Antiphon.Resilience;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

[Category("Unit")]
public class TranscriptStreamingClientTests
{
    [Test]
    public async Task Transcript_is_deserialized_without_copying_content()
    {
        var session = Guid.NewGuid();
        var content = new ObservedContent($$"""{"sessionId":"{{session}}","entries":[],"lastSequence":0}""");
        await using var services = Services(content);
        using var primary = new HttpClient();

        var result = await Client(primary, services).GetTranscriptAsync(session, default);

        result.SessionId.ShouldBe(session);
        content.BufferCopies.ShouldBe(0, "the admitted handler and HttpClient must leave the body as a stream");
    }

    [Test]
    public async Task Truncated_json_is_a_failed_read_and_does_not_retry()
    {
        var content = new ObservedContent("""{"entries":[""");
        await using var services = Services(content);
        using var primary = new HttpClient();

        await Should.ThrowAsync<System.Text.Json.JsonException>(
            () => Client(primary, services).GetTranscriptAsync(Guid.NewGuid(), default));

        content.Opens.ShouldBe(1);
    }

    private static SessionRunnerHttpClient Client(HttpClient primary, ServiceProvider services) =>
        new(primary, services.GetRequiredService<IHttpClientFactory>(),
            Options.Create(new SessionRunnerSettings { BaseUrl = "http://runner.test" }));

    private static ServiceProvider Services(ObservedContent content)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAntiphonResilience(new ConfigurationBuilder().Build());
        services.AddHttpClient(ResilienceClientNames.RunnerRead, client => client.BaseAddress = new Uri("http://runner.test"))
            .ConfigurePrimaryHttpMessageHandler(() => new Runner(content));
        return services.BuildServiceProvider();
    }

    private sealed class Runner(ObservedContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    private sealed class ObservedContent(string json) : HttpContent
    {
        private readonly byte[] _body = Encoding.UTF8.GetBytes(json);
        public int BufferCopies { get; private set; }
        public int Opens { get; private set; }

        protected override Task<Stream> CreateContentReadStreamAsync() => Open();

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => Open();

        private Task<Stream> Open()
        {
            Opens++;
            return Task.FromResult<Stream>(new MemoryStream(_body, writable: false));
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            BufferCopies++;
            return stream.WriteAsync(_body.AsMemory()).AsTask();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
