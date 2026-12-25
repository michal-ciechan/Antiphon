// GitHub #255: what the daily herdr upstream check reads from herdr's GitHub repository: its releases (with the
// SHA-256 digest GitHub records for each asset), a file at a ref (the published API schema, the protocol constant), the
// head of a branch, and the commits and files between two commits. Read-only: nothing is written upstream. A token
// (GH_TOKEN or GITHUB_TOKEN) only raises the rate limit; the repository is public. ASCII only.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Antiphon.Nightly
{
    /// <summary>GitHub #255: one herdr release; drafts are never listed.</summary>
    public sealed record HerdrRelease(string Tag, bool Prerelease, DateTimeOffset PublishedAt, string Body, string Url,
        IReadOnlyList<HerdrReleaseAsset> Assets);

    /// <summary>GitHub #255: a release asset; <see cref="Digest"/> is GitHub's <c>sha256:&lt;hex&gt;</c>, or null when it has none.</summary>
    public sealed record HerdrReleaseAsset(string Name, string Digest, string DownloadUrl);

    /// <summary>GitHub #255: one upstream commit: its sha, the first line of its message, and its page.</summary>
    public sealed record HerdrCommit(string Sha, string Subject, string Url);

    /// <summary>GitHub #255: the repository's default branch (herdr's is <c>master</c>) and the sha at its head.</summary>
    public sealed record HerdrHead(string Branch, string Sha);

    /// <summary>GitHub #255: what changed between two commits: the commits and the paths of the changed files.</summary>
    public sealed record HerdrComparison(IReadOnlyList<HerdrCommit> Commits, IReadOnlyList<string> Files);

    /// <summary>GitHub #255: herdr's repository, as the upstream check reads it. Tests use a fake: no test reaches GitHub.</summary>
    public interface IHerdrUpstreamSource
    {
        /// <summary>The repository, <c>owner/name</c>, for links.</summary>
        string Repository { get; }

        /// <summary>The latest releases, drafts excluded, newest first.</summary>
        Task<IReadOnlyList<HerdrRelease>> ReleasesAsync(CancellationToken ct);

        /// <summary>A file's text at a ref, or null when the file does not exist there.</summary>
        Task<string> FileAsync(string path, string gitRef, CancellationToken ct);

        /// <summary>The default branch and the sha at its head.</summary>
        Task<HerdrHead> DefaultHeadAsync(CancellationToken ct);

        /// <summary>The commits and changed files from <paramref name="baseSha"/> to <paramref name="headSha"/>.</summary>
        Task<HerdrComparison> CompareAsync(string baseSha, string headSha, CancellationToken ct);
    }

    /// <summary>GitHub #255: a read of herdr's repository failed (a status, the rate limit, a malformed answer).</summary>
    public sealed class HerdrUpstreamException : Exception
    {
        public HerdrUpstreamException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>GitHub #255: <see cref="IHerdrUpstreamSource"/> over the GitHub REST API.</summary>
    public sealed class GitHubHerdrUpstreamSource : IHerdrUpstreamSource
    {
        public const string DefaultRepository = "herdrdev/herdr";

        private readonly HttpClient _http;

        public GitHubHerdrUpstreamSource(HttpClient http, string repository)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            Repository = string.IsNullOrWhiteSpace(repository) ? DefaultRepository : repository.Trim();
        }

        public string Repository { get; }

        /// <summary>An API client: a generic user agent, the API version header, and the token when one is set.</summary>
        public static HttpClient CreateClient(string token)
        {
            var client = new HttpClient { BaseAddress = new Uri("https://api.github.com/"), Timeout = TimeSpan.FromSeconds(60) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("antiphon-herdr-upstream-check");
            client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
            if (!string.IsNullOrWhiteSpace(token))
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            return client;
        }

        public async Task<IReadOnlyList<HerdrRelease>> ReleasesAsync(CancellationToken ct)
        {
            using var doc = await GetJsonAsync("repos/" + Repository + "/releases?per_page=30", ct);
            var releases = new List<HerdrRelease>();
            foreach (var r in doc.RootElement.EnumerateArray())
            {
                if (Bool(r, "draft"))
                    continue;
                var assets = new List<HerdrReleaseAsset>();
                if (r.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in list.EnumerateArray())
                        assets.Add(new HerdrReleaseAsset(Text(a, "name"), Text(a, "digest"), Text(a, "browser_download_url")));
                }

                var published = DateTimeOffset.TryParse(Text(r, "published_at"), out var at) ? at : DateTimeOffset.MinValue;
                releases.Add(new HerdrRelease(Text(r, "tag_name"), Bool(r, "prerelease"), published, Text(r, "body") ?? "",
                    Text(r, "html_url"), assets));
            }

            return releases.OrderByDescending(r => r.PublishedAt).ToList();
        }

        public async Task<string> FileAsync(string path, string gitRef, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "repos/" + Repository + "/contents/" + path + "?ref=" + Uri.EscapeDataString(gitRef));
            request.Headers.Accept.ParseAdd("application/vnd.github.raw");
            using var response = await SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            await EnsureAsync(response, path + " at " + gitRef, ct);
            return await response.Content.ReadAsStringAsync(ct);
        }

        public async Task<HerdrHead> DefaultHeadAsync(CancellationToken ct)
        {
            string branch;
            using (var repo = await GetJsonAsync("repos/" + Repository, ct))
                branch = Text(repo.RootElement, "default_branch") ?? throw new HerdrUpstreamException("GitHub answered " + Repository + " without a default branch.");
            using var doc = await GetJsonAsync("repos/" + Repository + "/commits/" + Uri.EscapeDataString(branch), ct);
            var sha = Text(doc.RootElement, "sha") ?? throw new HerdrUpstreamException("GitHub answered the head of " + branch + " without a sha.");
            return new HerdrHead(branch, sha);
        }

        public async Task<HerdrComparison> CompareAsync(string baseSha, string headSha, CancellationToken ct)
        {
            using var doc = await GetJsonAsync("repos/" + Repository + "/compare/" + baseSha + "..." + headSha, ct);
            var commits = new List<HerdrCommit>();
            if (doc.RootElement.TryGetProperty("commits", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in list.EnumerateArray())
                {
                    var message = c.TryGetProperty("commit", out var commit) ? Text(commit, "message") ?? "" : "";
                    commits.Add(new HerdrCommit(Text(c, "sha"), message.Split('\n')[0].Trim(), Text(c, "html_url")));
                }
            }

            var files = new List<string>();
            if (doc.RootElement.TryGetProperty("files", out var changed) && changed.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in changed.EnumerateArray())
                {
                    var name = Text(f, "filename");
                    if (!string.IsNullOrEmpty(name))
                        files.Add(name);
                }
            }

            return new HerdrComparison(commits, files);
        }

        private async Task<JsonDocument> GetJsonAsync(string uri, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await SendAsync(request, ct);
            await EnsureAsync(response, uri, ct);
            try
            {
                return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            }
            catch (JsonException e)
            {
                throw new HerdrUpstreamException("GitHub answered " + uri + " with malformed JSON.", e);
            }
        }

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                return await _http.SendAsync(request, ct);
            }
            catch (HttpRequestException e)
            {
                throw new HerdrUpstreamException("GitHub could not be reached: " + e.Message, e);
            }
            catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new HerdrUpstreamException("GitHub did not answer in time.", e);
            }
        }

        private static async Task EnsureAsync(HttpResponseMessage response, string what, CancellationToken ct)
        {
            if (response.IsSuccessStatusCode)
                return;
            var body = await response.Content.ReadAsStringAsync(ct);
            var limited = response.StatusCode == HttpStatusCode.Forbidden || (int)response.StatusCode == 429;
            throw new HerdrUpstreamException("GitHub answered " + (int)response.StatusCode + " for " + what
                + (limited ? " (rate limited? set GH_TOKEN to raise the limit)" : "") + ": " + Trim(body, 200));
        }

        private static string Text(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static bool Bool(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

        private static string Trim(string text, int max) =>
            string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text.Substring(0, max) + "...";
    }
}
