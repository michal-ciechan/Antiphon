using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// GitHub #242: each configuration-guide example is checked through <c>POST /api/config/check</c> with a key that holds only
/// <c>reviews.read</c>, as an agent checks a file it has not pushed. The host boot is Integration, so it stays off the Unit class
/// <see cref="ConfigGuideExamplesTests"/>.
/// </summary>
[Category("Integration")]
public sealed class ConfigGuideExamplesRouteTests
{
    [Test]
    [ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerClass)]
    public async Task Every_guide_example_checks_clean_through_the_route_with_a_key_that_only_reads(AntiphonWebAppFactory factory)
    {
        await factory.ResetAsync();
        using var client = factory.CreateClient();
        var reader = await KeyAsync(client, "reviews.read");

        foreach (var example in ConfigGuides.Examples())
        {
            var (status, result) = await CheckAsync(client, reader, example.File, example.Text);
            status.ShouldBe(HttpStatusCode.OK, $"{example.Guide} {example.File}");
            result!.Ok.ShouldBeTrue($"{example.Guide} {example.File}: {string.Join("; ", result.Problems)}");
            result.File.ShouldBe(example.File);
            result.Read.ShouldNotBeEmpty();
        }

        // A flow the agent has not pushed, with a mistake: the key sees what the catalog would report, with nothing pushed or stored.
        var (_, broken) = await CheckAsync(client, reader, ".antiphon/flows/default.yaml", "name: default\nstages:\n  - id: code\n    review: kode\n");
        broken!.Ok.ShouldBeFalse();
        broken.Problems.ShouldContain(p => p.Contains("review 'kode' is not one of"));

        // The route reads nothing stored, so a key of any area may call it; a file Antiphon does not read is refused as such.
        var cards = await KeyAsync(client, "cards.read");
        (await CheckAsync(client, cards, ".antiphon/screens.yaml", "book: true\n")).Status.ShouldBe(HttpStatusCode.OK);
        (await CheckAsync(client, cards, "README.md", "# hello")).Status.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static async Task<string> KeyAsync(HttpClient client, string scope)
    {
        var response = await client.PostAsJsonAsync("/api/byoa/keys", new { name = $"config check {scope}", scopes = new[] { scope } });
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("secret").GetString()!;
    }

    private static async Task<(HttpStatusCode Status, ConfigCheckDto? Result)> CheckAsync(HttpClient client, string key, string file, string text)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/config/check") { Content = JsonContent.Create(new { file, text }) };
        request.Headers.Add("X-Antiphon-Api-Key", key);
        using var response = await client.SendAsync(request);
        return (response.StatusCode, response.StatusCode == HttpStatusCode.OK ? await response.Content.ReadFromJsonAsync<ConfigCheckDto>(Web) : null);
    }
}
