using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Review;

public sealed partial class ReviewApprovalPublicationTests
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => reply(request, ct);
    }

    private sealed class HeldContent(Func<CancellationToken, Task> hold) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => hold(default);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct) => hold(ct);
    }

    private async Task DeadlineAsync(CancellationToken ct)
    {
        foreach (var authorize in new[] { true, false })
        {
            var seed = await SeedAsync(ct);
            var posting = await CutRoundAsync(seed, ct, "deadline");
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task HoldAsync(CancellationToken token)
            {
                entered.TrySetResult(token);
                await release.Task;
                token.ThrowIfCancellationRequested();
            }
            using var client = new HttpClient(new Handler(async (request, token) =>
            {
                if (authorize)
                {
                    request.RequestUri!.AbsolutePath.ShouldEndWith("/access_tokens");
                    await HoldAsync(token);
                }
                return new HttpResponseMessage(HttpStatusCode.Created) { RequestMessage = request, Content = new HeldContent(HoldAsync) };
            })) { Timeout = Timeout.InfiniteTimeSpan };
            using var key = RSA.Create(2048);
            var settings = new ReviewCodeHostSettings();
            settings.Hosts["github"] = new ReviewCodeHost
            {
                BaseUrl = Identity.Issuer.AbsoluteUri, Kind = ReviewHost.GitHub, TimeoutSeconds = 4, Token = "fixture",
                App = authorize ? new ReviewGitHubApp { AppId = "fixture", InstallationId = 7, PrivateKey = key.ExportRSAPrivateKeyPem() } : null,
            };
            factory.Adapter = new GitHubCodeHost(client, Options.Create(settings), new CodeHostResponseCache(), new GitHubAppTokens(), Clock);
            var sending = SendAsync(posting, ct);
            try
            {
                (await Task.WhenAny(entered.Task, sending).WaitAsync(ct)).ShouldBeSameAs(entered.Task);
                var token = await entered.Task;
                token.IsCancellationRequested.ShouldBeFalse();
                Clock.Advance(TimeSpan.FromSeconds(4));
                token.IsCancellationRequested.ShouldBeTrue("deadline");
            }
            finally
            {
                release.TrySetResult();
                factory.Adapter = null;
                await sending;
            }
            await RecoverAsync(ct);
            seed.Current().ShouldBe(seed.Withdrawal);
        }
    }

    private async Task PagingAsync(CancellationToken ct)
    {
        var seed = await SeedAsync(ct);
        var target = new CodeHostTarget("github", ReviewHost.GitHub, Repo, seed.Number, Repository: Identity);
        var truncated = false;
        var historical = new CodeHostWriteIntent(Guid.NewGuid(), Guid.NewGuid(), "status_set", seed.Head,
            "github", ReviewHost.GitHub, Repo, seed.Number, Identity.Key, Context, "success");
        var wire = (historical.Marker + " ").PadRight(140, 'x');
        using var http = new HttpClient(new Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/statuses"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent(JsonSerializer.Serialize(new[] { new { id = 23, context = Context, description = wire } })),
                });
            var second = request.RequestUri!.Query.Contains("page=2");
            var rows = second
                ? new[] { new { context = Context, state = "pending", description = seed.Withdrawal.Description, target_url = seed.Link } }
                : Enumerable.Range(0, truncated ? 99 : 100).Select(n => new
                    { context = n == 0 ? "antiphon/review" : $"check-{n}", state = "success", description = "ok", target_url = seed.Link }).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(JsonSerializer.Serialize(new { total_count = 101, statuses = rows })),
            });
        }));
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["github"] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = Identity.Issuer.AbsoluteUri, Token = "fixture" };
        var host = new GitHubCodeHost(http, Options.Create(settings), new CodeHostResponseCache(), time: Clock);
        CodeHostCommitStatus.RenderDescription(wire).ShouldBe(wire);
        (await host.FindWriteAsync(target, historical, ct)).ShouldNotBeNull().Id.ShouldBe("23");
        (await host.CurrentStatusAsync(target, seed.Head, Context, ct)).ShouldBe(seed.Withdrawal, "page-two");
        truncated = true;
        await Should.ThrowAsync<CodeHostException>(() => host.CurrentStatusAsync(target, seed.Head, Context, ct));
    }
}
