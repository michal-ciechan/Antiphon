using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #280, #281: the rows of a named policy list (<c>queueFilters</c>, <c>queueSections</c>) as they apply to the signed-in viewer: the
/// instance's, then the stored org layer of each org the viewer has a team in, then each of the viewer's team layers. A later row replaces
/// an earlier one of the same name (case ignored), or one <paramref name="sameRow"/> says it stands for; a row with <c>$delete: true</c>
/// removes it, and <c>$replace</c> starts the list over. A row that does not read or fails <paramref name="problem"/> is skipped with a
/// warning. GitHub #302: with <paramref name="bundles"/>, the bundle layers too, in the order a run's policy reads them: the stored org
/// layers, then the org bundle (every viewer's, as it is every repo's), then for each team its stored layer and then its bundle.
/// </summary>
internal static class ReviewViewerLayerRows
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<List<(T Row, string Source)>> CollectAsync<T>(object? instance, string property, ReviewViewer viewer,
        IReviewPolicyStore? layers, Func<string, T, string?> problem, ILogger? logger, CancellationToken ct, Func<T, T, bool>? sameRow = null,
        Layers.IReviewBundlePolicies? bundles = null)
        where T : class
    {
        var rows = new List<(T Row, string Source, string Name)>();
        Add(rows, instance is null ? null : JsonSerializer.SerializeToNode(instance, Json), ReviewPolicyLayering.InstanceLayer, problem, logger, sameRow);
        var teams = viewer.Teams.Select(t => ReviewTriggerSnapshot.NormalizeTeam(t)).OfType<string>().Distinct().ToList();
        var stored = layers is null || teams.Count == 0 ? [] : await layers.ListAsync(ct);
        foreach (var org in teams.Select(t => t.Split('/')[0]).Distinct())
            AddStored(ReviewPolicyLayering.OrgLayer, org);
        if (bundles is not null)
            Add(rows, (await bundles.OrgAsync(ct))?[property], $"{ReviewPolicyLayering.OrgLayer} bundle", problem, logger, sameRow);
        foreach (var team in teams)
        {
            AddStored(ReviewPolicyLayering.TeamLayer, team);
            if (bundles is not null)
                Add(rows, (await bundles.TeamAsync(team, ct))?[property], $"{ReviewPolicyLayering.TeamLayer}:{team} bundle", problem, logger, sameRow);
        }

        return Rows(rows);

        void AddStored(string scope, string key)
        {
            var layer = stored.FirstOrDefault(l => l.Scope == scope && string.Equals(l.Key, key, StringComparison.OrdinalIgnoreCase));
            if (layer is null)
                return;
            try
            {
                Add(rows, JsonNode.Parse(layer.PolicyJson)?[property], $"{scope}:{layer.Key}", problem, logger, sameRow);
            }
            catch (JsonException ex)
            {
                logger?.LogWarning(ex, "The {Scope} layer {Key} does not hold readable JSON; its {Property} are skipped", scope, layer.Key, property);
            }
        }
    }

    private static List<(T Row, string Source)> Rows<T>(List<(T Row, string Source, string Name)> rows) =>
        rows.Select(r => (r.Row, r.Source)).ToList();

    private static void Add<T>(List<(T Row, string Source, string Name)> rows, JsonNode? node, string source, Func<string, T, string?> problem, ILogger? logger,
        Func<T, T, bool>? sameRow) where T : class
    {
        var items = node;
        if (node is JsonObject directive)
        {
            if (directive["$replace"] is JsonArray replace)
            {
                rows.Clear();
                items = replace;
            }
            else
            {
                items = directive["$merge"] ?? directive["items"];
            }
        }

        if (items is not JsonArray array)
            return;
        foreach (var item in array.OfType<JsonObject>())
        {
            var name = item["name"]?.GetValueKind() == JsonValueKind.String ? item["name"]!.GetValue<string>().Trim() : "";
            if (name.Length == 0)
                continue;
            rows.RemoveAll(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (item["$delete"]?.GetValueKind() == JsonValueKind.True)
                continue;
            T? row;
            try
            {
                row = item.Deserialize<T>(Json);
            }
            catch (JsonException)
            {
                row = null;
            }

            var wrong = row is null ? "it does not read" : problem(source, row);
            if (row is null || wrong is not null)
            {
                logger?.LogWarning("The row {Name} from {Source} is skipped: {Problem}", name, source, wrong);
                continue;
            }

            if (sameRow is not null)
                rows.RemoveAll(r => sameRow(r.Row, row));
            rows.Add((row, source, name));
        }
    }
}
