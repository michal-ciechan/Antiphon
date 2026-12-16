using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.E2E.Fixtures;
using Microsoft.Playwright;
using Shouldly;
using TUnit.Core;
using static Microsoft.Playwright.Assertions;

namespace Antiphon.E2E;

[NotInParallel]
[ParallelLimiter<ProcessSpawnLimit>]
[Category("OptIn")]
public class ConfigurationSettingsE2ETests
{
    private const string ListPath = "Review:Policy:QueueFilters";
    private const string NameKey = ListPath + ":0:Name";
    private const string QueryKey = ListPath + ":0:Query";

    private readonly AntiphonAppFixture _app = new() { UsePrebuiltFrontend = true };
    private readonly PlaywrightFixture _browser = new();

    [Before(Test)]
    public async Task SetupAsync()
    {
        await _app.InitializeAsync();
        await _browser.InitializeAsync();
    }

    [After(Test)]
    public async Task TeardownAsync()
    {
        await _browser.DisposeAsync();
        await _app.DisposeAsync();
    }

    [Test]
    public async Task Creates_and_removes_a_two_field_queue_filter()
    {
        var (page, context) = await _browser.NewPageAsync();
        var passed = false;
        try
        {
            await page.GotoAsync($"{_app.PlaywrightAddress}/settings?tab=configuration&q={ListPath}");
            await Expect(page.GetByTestId("configuration-entries")).ToBeVisibleAsync();
            (await ReadFiltersAsync()).ShouldBeEmpty();
            var add = page.GetByRole(AriaRole.Button, new() { Name = "Add list row" });
            await Expect(add).ToBeVisibleAsync();
            await add.ClickAsync();
            var dialog = page.GetByRole(AriaRole.Dialog);
            await dialog.GetByLabel("List path").FillAsync(ListPath);
            await dialog.GetByLabel("Field 1", new() { Exact = true }).FillAsync("Name");
            await dialog.GetByLabel("Value 1").FillAsync("Hide bots");
            await dialog.GetByLabel("Field 2", new() { Exact = true }).FillAsync("Query");
            await dialog.GetByLabel("Value 2").FillAsync("-author:*[bot]");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Create row" }).ClickAsync();

            var name = page.GetByTestId($"configuration-entry-{NameKey}");
            var query = page.GetByTestId($"configuration-entry-{QueryKey}");
            await Expect(name).ToContainTextAsync("Hide bots");
            await Expect(query).ToContainTextAsync("-author:*[bot]");
            var saved = await ReadFiltersAsync();
            saved.Count.ShouldBe(2);
            saved[NameKey].ShouldBe("Hide bots");
            saved[QueryKey].ShouldBe("-author:*[bot]");

            await page.ReloadAsync();
            await name.GetByRole(AriaRole.Button, new() { Name = "Remove row" }).ClickAsync();
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Remove row" }).ClickAsync();
            await Expect(name).ToHaveCountAsync(0);
            await Expect(query).ToHaveCountAsync(0);
            await Expect(page.GetByText("No key matches.")).ToBeVisibleAsync();
            (await ReadFiltersAsync()).ShouldBeEmpty();
            passed = true;
        }
        finally
        {
            await TestDiagnostics.ForCurrentTest().CompleteAsync(page, passed);
            await context.CloseAsync();
        }
    }

    private async Task<Dictionary<string, string?>> ReadFiltersAsync()
    {
        var catalog = await _app.HttpClient.GetFromJsonAsync<JsonElement>("/api/settings/catalog");
        return catalog.GetProperty("entries").EnumerateArray()
            .Where(entry => entry.GetProperty("key").GetString()!.StartsWith(ListPath + ":", StringComparison.Ordinal))
            .ToDictionary(entry => entry.GetProperty("key").GetString()!, entry => entry.GetProperty("value").GetString());
    }
}
