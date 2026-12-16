using System.Net;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Postgres;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Composition;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>CARD-2418 S7 (GitHub #95, D-7, D-10): the OCI registry read behind a shipped source's image revision label.</summary>
[Category("Unit")]
public class ReviewImageRevisionReaderTests
{
    private const string Token = "oci-token-value";
    private const string Sha = "3030303030303030303030303030303030303030";

    private sealed record Sent(Uri Uri, string? Authorization);

    private sealed class ScriptedRegistry(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new Sent(request.RequestUri!, request.Headers.Authorization?.ToString()));
            var response = respond(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Body(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>A well-formed digest that the labelled blob served under it does not hash to.</summary>
    private static readonly string Mismatched = "sha256:" + new string('c', 64);

    private static string Digest(string blob) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(blob)));

    private static string Manifest(string configDigest) =>
        $$"""{"schemaVersion":2,"mediaType":"application/vnd.oci.image.manifest.v1+json","config":{"mediaType":"application/vnd.oci.image.config.v1+json","digest":"{{configDigest}}","size":10},"layers":[{"digest":"sha256:{{new string('e', 64)}}","size":1}]}""";

    [Test]
    [Timeout(20_000)]
    public async Task A_registry_read_stays_on_the_allowlist_and_omits_the_token(CancellationToken ct)
    {
        // CARD-2418 S7 (D-7, D-10): only an https registry whose host is in Review:Oci:AllowHosts is requested, its token goes to that
        // host only, and no failure (nor the range failure built from it) carries the token, a header or the request URL.
        var labelled = """{"architecture":"amd64","config":{"Labels":{""" + $"\"{OciImageRevisionReader.RevisionLabel}\":\"{Sha}\"" + "}}}";
        var unlabelled = """{"architecture":"amd64","config":{"Labels":{"org.opencontainers.image.revision":"v1.2.170"}}}""";
        var annotatedIndex = """{"schemaVersion":2,"mediaType":"application/vnd.oci.image.index.v1+json","manifests":[],"annotations":{"""
            + $"\"{OciImageRevisionReader.RevisionLabel}\":\"{Sha}\"" + "}}";
        var handler = new ScriptedRegistry(request =>
        {
            var uri = request.RequestUri!;
            var auth = request.Headers.Authorization?.ToString();
            return (uri.Host, uri.AbsolutePath) switch
            {
                (_, "/v2/acme/orders/manifests/1.2.150") => Body(HttpStatusCode.OK, Manifest(Digest(labelled))),
                (_, var blob) when blob == $"/v2/acme/orders/blobs/{Digest(labelled)}" => Body(HttpStatusCode.OK, labelled),
                (_, "/v2/acme/orders/manifests/1.2.160") => Body(HttpStatusCode.OK, annotatedIndex),
                (_, "/v2/acme/orders/manifests/1.2.170") => Body(HttpStatusCode.OK, Manifest(Digest(unlabelled))),
                (_, var blob) when blob == $"/v2/acme/orders/blobs/{Digest(unlabelled)}" => Body(HttpStatusCode.OK, unlabelled),
                (_, "/v2/acme/orders/manifests/1.2.180") => Body(HttpStatusCode.OK, Manifest(Mismatched)),
                (_, var blob) when blob == $"/v2/acme/orders/blobs/{Mismatched}" => Body(HttpStatusCode.OK, labelled),
                (_, "/v2/acme/orders/manifests/1.2.500") => Body(HttpStatusCode.InternalServerError, $"{{\"echo\":\"{auth} {uri}\"}}"),
                (_, "/v2/acme/orders/manifests/1.2.301") => new HttpResponseMessage(HttpStatusCode.Found)
                    { Headers = { Location = new Uri("https://other.example/v2/acme/orders/manifests/1.2.150") } },
                (_, "/v2/acme/orders/manifests/1.2.302") => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                    { Headers = { Location = new Uri("/v2/acme/orders/manifests/1.2.150", UriKind.Relative) } },
                (_, "/v2/acme/orders/manifests/1.2.401") => new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    { Headers = { WwwAuthenticate = { new("Bearer", "realm=\"https://other.example/token\",service=\"registry.example\"") } } },
                (_, "/v2/acme/orders/manifests/1.2.402") when auth == "Bearer exchanged-pull-token" => Body(HttpStatusCode.OK, annotatedIndex),
                (_, "/v2/acme/orders/manifests/1.2.402") => new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    { Headers = { WwwAuthenticate = { new("Bearer", "realm=\"https://registry.example/token\",service=\"registry.example\",scope=\"repository:other/x:push\"") } } },
                (_, "/token") => Body(HttpStatusCode.OK, """{"token":"exchanged-pull-token"}"""),
                (_, "/v2/acme/orders/manifests/1.2.999") => Body(HttpStatusCode.OK, new string(' ', OciImageRevisionReader.MaxBodyBytes + 1)),
                var other => throw new InvalidOperationException($"Unexpected request {other}"),
            };
        });
        var settings = new ReviewOciSettings { AllowHosts = ["registry.example"] };
        settings.Registries["registry.example"] = new ReviewOciRegistry { Token = Token };
        settings.Registries["other.example"] = new ReviewOciRegistry { Token = "other-token-value" };
        var http = new HttpClient(handler);
        IImageRevisionReader reader = new OciImageRevisionReader(http, Options.Create(settings));
        const string registry = "https://registry.example";

        (await reader.ReadRevisionAsync(registry, "acme/orders", "1.2.150", ct)).ShouldBe(ImageRevision.Found(Sha));
        handler.Requests.Select(r => r.Uri.Host).ShouldContain("registry.example");
        handler.Requests.Select(r => r.Uri.AbsolutePath).ToList().ShouldBe(["/v2/acme/orders/manifests/1.2.150", $"/v2/acme/orders/blobs/{Digest(labelled)}"],
            "the manifest, then its config blob; no layer");

        // A registry outside the allowlist, a plain-http one and one with user info are not requested.
        var refusals = new List<(string Registry, ImageRevision Revision)>();
        foreach (var refused in new[] { "https://other.example", "http://registry.example", "https://user:pw@registry.example", "registry.example", "" })
            refusals.Add((refused, await reader.ReadRevisionAsync(refused, "acme/orders", "1.2.150", ct)));
        handler.Requests.Select(r => r.Uri.Host).ShouldNotContain("other.example", "a host outside Review:Oci:AllowHosts is never requested");
        refusals.Select(r => r.Revision.Status).ShouldAllBe(status => status == ImageRevisionStatus.NotAllowed);
        handler.Requests.Count.ShouldBe(2);

        var failures = new List<string>();
        async Task<ImageRevision> Failed(string tag, string expected)
        {
            var revision = await reader.ReadRevisionAsync(registry, "acme/orders", tag, ct);
            revision.Status.ShouldBe(ImageRevisionStatus.Failed, tag);
            revision.Failure.ShouldNotBeNull().ShouldContain(expected, Case.Insensitive, tag);
            failures.Add(revision.Failure);
            return revision;
        }

        await Failed("1.2.500", "HTTP 500");
        await Failed("1.2.301", "redirected off");
        await Failed("1.2.401", "realm");
        await Failed("1.2.999", "over 1 MiB");
        await Failed("1.2.180", "digest");
        await Failed("../x", "not a valid reference");
        foreach (var failure in failures)
        {
            failure.ShouldNotContain(Token, Case.Insensitive, "the registry token never enters a failure");
            failure.ShouldNotContain("Bearer", Case.Insensitive);
            failure.ShouldNotContain("/v2/", Case.Sensitive);
            failure.ShouldNotContain("https://", Case.Insensitive);
        }

        handler.Requests.Select(r => r.Uri.Host).ShouldNotContain("other.example", "neither a redirect nor a token realm off the host is followed");
        handler.Requests.ShouldAllBe(r => r.Uri.Scheme == "https" && r.Uri.Host == "registry.example");
        handler.Requests.ShouldAllBe(r => r.Authorization == $"Bearer {Token}" || r.Authorization == "Bearer exchanged-pull-token");
        http.Timeout.ShouldBe(TimeSpan.FromSeconds(OciImageRevisionReader.TimeoutSeconds), "10 seconds per request, one attempt");
        OciImageRevisionReader.TimeoutSeconds.ShouldBe(10);

        // An annotated index answers without a blob read; a non-SHA label is no label; a same-host redirect is followed once; a
        // same-host bearer realm is exchanged once with our own pull scope.
        (await reader.ReadRevisionAsync(registry, "acme/orders", "1.2.160", ct)).ShouldBe(ImageRevision.Found(Sha));
        (await reader.ReadRevisionAsync(registry, "acme/orders", "1.2.170", ct)).Status.ShouldBe(ImageRevisionStatus.Missing);
        (await reader.ReadRevisionAsync(registry, "acme/orders", "1.2.302", ct)).ShouldBe(ImageRevision.Found(Sha));
        (await reader.ReadRevisionAsync(registry, "acme/orders", "1.2.402", ct)).ShouldBe(ImageRevision.Found(Sha));
        var exchange = handler.Requests.Where(r => r.Uri.AbsolutePath == "/token").ShouldHaveSingleItem();
        Uri.UnescapeDataString(exchange.Uri.Query).ShouldContain("scope=repository:acme/orders:pull", Case.Sensitive, "our own pull scope, not the challenge's");
        exchange.Uri.Query.ShouldNotContain("push");
        Uri.UnescapeDataString(exchange.Uri.Query).ShouldContain("service=registry.example", Case.Sensitive);
        handler.Requests.Last().Authorization.ShouldBe("Bearer exchanged-pull-token");

        // Anonymous when the host has no token.
        settings.Registries.Clear();
        var anonymous = new ScriptedRegistry(_ => Body(HttpStatusCode.OK, annotatedIndex));
        (await new OciImageRevisionReader(new HttpClient(anonymous), Options.Create(settings)).ReadRevisionAsync(registry, "acme/orders", "1.2.160", ct))
            .ShouldBe(ImageRevision.Found(Sha));
        anonymous.Requests.ShouldHaveSingleItem().Authorization.ShouldBeNull();

        // The range failure built from a failed read carries no token, header or request URL either.
        settings.Registries["registry.example"] = new ReviewOciRegistry { Token = Token };
        var host = new ScriptedCodeHost();
        var codeHosts = new ReviewCodeHostSettings();
        codeHosts.Hosts[ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost { Kind = ReviewHost.GitHub };
        var bump = new ShippedBump("tenants/orders/values.yaml", "image.tag", "1.2.150", "1.2.500", "acme/orders", "v1.2.150", "v1.2.500")
        {
            ImageRegistry = registry, ImageRepository = "acme/orders",
        };
        var range = (await ReviewShippedChanges.ResolveAsync(new CodeHostRouter([host], Options.Create(codeHosts)), ReviewHost.GitHub, [bump], ct,
            new OciImageRevisionReader(new HttpClient(handler), Options.Create(settings)))).ShouldHaveSingleItem();
        range.Failure.ShouldNotBeNull().ShouldContain("HTTP 500");
        range.Failure.ShouldNotContain(Token, Case.Insensitive);
        range.Failure.ShouldNotContain("https://", Case.Insensitive);
        host.SourceReads.ShouldBeEmpty("a failed read compares nothing");
    }

    /// <summary>A body stream that yields its first bytes, then fails the way a connection closed mid-body does (HttpIOException is an IOException).</summary>
    private sealed class EndsEarly(byte[] head) : Stream
    {
        public const string Secret = "connection to https://registry.example/v2/acme/orders closed; Bearer oci-token-value";

        private int _position;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= head.Length)
                throw new IOException(Secret);
            var read = Math.Min(count, head.Length - _position);
            Array.Copy(head, _position, buffer, offset, read);
            _position += read;
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Test]
    [Timeout(20_000)]
    public async Task A_registry_connection_that_ends_mid_body_is_a_failed_read(CancellationToken ct)
    {
        // CARD-2418 S7 Review 7325f447 D-1: a registry that closes the connection mid-body makes the body read throw an IOException
        // (HttpIOException), not an HttpRequestException. That is a failed read: an unresolved range with no compare, and no exception
        // text in either failure. It never escapes ResolveAsync, which would fail the intake and selection steps for every bump.
        var handler = new ScriptedRegistry(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new EndsEarly(Encoding.UTF8.GetBytes("""{"schemaVersion":2,"""))),
        });
        var settings = new ReviewOciSettings { AllowHosts = ["registry.example"] };
        settings.Registries["registry.example"] = new ReviewOciRegistry { Token = Token };
        const string registry = "https://registry.example";

        var revision = await new OciImageRevisionReader(new HttpClient(handler), Options.Create(settings))
            .ReadRevisionAsync(registry, "acme/orders", "1.2.150", ct);
        revision.Status.ShouldBe(ImageRevisionStatus.Failed);
        revision.Failure.ShouldBe("the registry connection ended early");
        handler.Requests.ShouldHaveSingleItem().Uri.AbsolutePath.ShouldBe("/v2/acme/orders/manifests/1.2.150");

        var host = new ScriptedCodeHost();
        var codeHosts = new ReviewCodeHostSettings();
        codeHosts.Hosts[ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost { Kind = ReviewHost.GitHub };
        var bump = new ShippedBump("tenants/orders/values.yaml", "image.tag", "1.2.150", "1.2.160", "acme/orders", "v1.2.150", "v1.2.160")
        {
            ImageRegistry = registry, ImageRepository = "acme/orders",
        };
        var range = (await ReviewShippedChanges.ResolveAsync(new CodeHostRouter([host], Options.Create(codeHosts)), ReviewHost.GitHub, [bump], ct,
            new OciImageRevisionReader(new HttpClient(handler), Options.Create(settings)))).ShouldHaveSingleItem();
        range.Failure.ShouldNotBeNull().ShouldContain("the registry connection ended early");
        range.Failure.ShouldNotContain(Token, Case.Insensitive);
        range.Failure.ShouldNotContain("https://", Case.Insensitive);
        range.Failure.ShouldNotContain(EndsEarly.Secret);
        host.SourceReads.ShouldBeEmpty("a failed read compares nothing, not even the template refs");
    }

    [Test]
    [Timeout(60_000)]
    public async Task The_composed_reader_client_does_not_follow_redirects(CancellationToken ct)
    {
        // CARD-2418 S7 Review 7325f447 A-5 (D-7): the reader follows one redirect itself, only on the registry host. A handler that
        // followed redirects would send the request wherever the registry pointed. Composed as Program does; nothing is opened.
        var root = Directory.CreateTempSubdirectory("antiphon-oci-reader-composition-");
        IServiceCollection services;
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Production,
                ContentRootPath = root.FullName,
            });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                // Never opened: the test only builds the registrations.
                ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Port=1;Database=antiphon;Username=antiphon;Password=unused",
            });
            var postgres = builder.Configuration.GetSection(PostgresSettings.SectionName).Get<PostgresConnectionSettings>()
                ?? new PostgresConnectionSettings();
            builder.AddAntiphonServices(builder.Configuration.GetConnectionString("DefaultConnection"), postgres);
            services = builder.Services;
        }
        finally
        {
            root.Delete(recursive: true);
        }

        await using var provider = services.BuildServiceProvider();
        using var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(nameof(IImageRevisionReader));
        HttpMessageHandler primary = handler;
        while (primary is DelegatingHandler { InnerHandler: { } inner })
            primary = inner;
        primary.ShouldBeOfType<SocketsHttpHandler>("the primary handler of the reader client").AllowAutoRedirect
            .ShouldBeFalse("the handler never follows a registry redirect; the reader decides");
        ct.ThrowIfCancellationRequested();
    }
}
