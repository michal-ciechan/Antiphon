using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.E2E.Contracts;

/// <summary>
/// GitHub #240: the deterministic scenario behind the page stories that had none (Inbox, Attention, Board and card modal, Thread,
/// Workflow detail; Home reuses the earlier fixtures plus <c>attention.json</c>). As the signed-in person it opens two asks, adds two
/// inbox notifications, leaves two agent tasks needing a person (blocked on a question, failed), makes a board with four cards in four
/// statuses, and a workflow waiting at its review gate. Each response is cut to the scenario's own rows (the endpoints are
/// fleet-wide); GUIDs become placeholders through ONE map for the whole capture (so a board id is the same in every fixture) and
/// timestamps one instant. Returned by fixture name.
/// </summary>
public static class PageStoriesContract
{
    public static readonly Guid BlockedTask = Guid.Parse("eeeeeeee-0240-4000-8000-000000000001");
    public static readonly Guid FailedTask = Guid.Parse("eeeeeeee-0240-4000-8000-000000000002");
    public static readonly Guid GrillInvite = Guid.Parse("eeeeeeee-0240-4000-8000-000000000003");
    public static readonly Guid Disagreement = Guid.Parse("eeeeeeee-0240-4000-8000-000000000004");
    public static readonly Guid Project = Guid.Parse("eeeeeeee-0240-4000-8000-000000000010");
    public static readonly Guid Template = Guid.Parse("eeeeeeee-0240-4000-8000-000000000012");
    public static readonly Guid Workflow = Guid.Parse("eeeeeeee-0240-4000-8000-000000000013");
    private const string BoardName = "Payments (page stories)";

    public static async Task<IReadOnlyDictionary<string, string>> CaptureAsync(HttpClient client, IServiceProvider services, string recipient)
    {
        var now = DateTime.UtcNow;
        Guid boardId;
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await ResetAsync(db);
            db.AgentTasks.Add(Task(BlockedTask, "Split LedgerWriter into append and settle", AgentTaskStatus.Blocked,
                "Which branch should this land on: main or release/2026.12?", now.AddMinutes(-35)));
            db.AgentTasks.Add(Task(FailedTask, "Add retries to the settlement job", AgentTaskStatus.Failed,
                "dotnet test failed: 3 tests in SettlementJobTests", now.AddMinutes(-80)));
            db.Set<InboxItem>().AddRange(
                new InboxItem
                {
                    Id = GrillInvite, Recipient = recipient, Kind = "grill-invite", Title = "Grill: Outbox transport (CARD-2417)",
                    Body = "You were invited to grill the design before it is built.", Link = "/thread/c1", CreatedAt = now.AddMinutes(-50),
                },
                new InboxItem
                {
                    Id = Disagreement, Recipient = recipient, Kind = "disagreement", Title = "Reviewers disagree on payments-api#412",
                    Body = "Two reviewers split on whether the ledger writer needs a lock.", Link = "/reviews", CreatedAt = now.AddMinutes(-20),
                });
            db.Projects.Add(new Project
            {
                Id = Project, Name = "payments-api (page stories)", GitRepositoryUrl = "https://example.test/payments-api.git",
                LocalRepositoryPath = Path.Combine(Path.GetTempPath(), "antiphon-page-stories"), BaseBranch = "main", CreatedAt = now, UpdatedAt = now,
            });
            db.Set<WorkflowTemplate>().Add(new WorkflowTemplate
            {
                Id = Template, Name = "Plan, build, review", Description = "Plan it, build it, review it at a gate.", YamlDefinition = "name: plan-build-review",
                CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync();
            boardId = (await scope.ServiceProvider.GetRequiredService<BoardService>().CreateAsync(new CreateBoardRequest(Project, BoardName), default)).Id;
            var stages = new[]
            {
                Stage(1, "Plan", StageStatus.Completed, false, now),
                Stage(2, "Build", StageStatus.Completed, false, now),
                Stage(3, "Human review", StageStatus.Running, true, now),
                Stage(4, "Merge", StageStatus.Pending, false, now),
            };
            db.Set<Workflow>().Add(new Workflow
            {
                Id = Workflow, Name = "Split the ledger writer", Description = "Append and settle in separate classes; settlement as a job.",
                TemplateId = Template, ProjectId = Project, Status = WorkflowStatus.GateWaiting,
                InitialContext = "LedgerWriter appends and settles in one class; settlement stalls appends at month end.", FeatureName = "ledger-split",
                GitBranchName = "feature/ledger-split", CreatedAt = now.AddHours(-3), UpdatedAt = now.AddMinutes(-10), Stages = stages,
            });
            await db.SaveChangesAsync();
            // The current stage is set after both rows exist: Workflow -> Stage -> Workflow is a cycle EF cannot order in one save.
            await db.Set<Workflow>().Where(w => w.Id == Workflow).ExecuteUpdateAsync(u => u.SetProperty(w => w.CurrentStageId, stages[2].Id));
        }

        var cards = new List<(string Id, string Identifier)>();
        foreach (var (title, description) in new[]
                 {
                     ("Outbox transport", "Kafka or Postgres for the outbox? Kafka adds a broker; Postgres keeps it in one transaction."),
                     ("Ledger writer split", "Append and settle in separate classes."),
                     ("Payout CSV export", "Finance wants the daily payouts as CSV."),
                     ("Settlement retries", "Retry the settlement job with backoff."),
                 })
        {
            using var response = await client.PostAsJsonAsync($"/api/boards/{boardId}/cards", new { title, description });
            var text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"POST cards: {(int)response.StatusCode} {text}");
            var card = JsonNode.Parse(text)!;
            cards.Add((card["id"]!.GetValue<string>(), card["identifier"]!.GetValue<string>()));
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var statuses = new[] { CardStatus.NeedsDecision, CardStatus.InProgress, CardStatus.Review, CardStatus.Done };
            for (var i = 0; i < cards.Count; i++)
            {
                var id = Guid.Parse(cards[i].Id);
                await db.Cards.Where(c => c.Id == id).ExecuteUpdateAsync(c => c.SetProperty(x => x.Status, statuses[i]));
            }
        }

        var rename = await PostAskAsync(client, new
        {
            title = "Rename the settlement job?",
            recipients = new[] { recipient },
            body = "The agent wants to rename SettleJob to LedgerSettlementJob across 14 files.",
            options = new[] { new { id = "accept", label = "Accept" }, new { id = "reject", label = "Reject" } },
            allowsPrompt = true,
            link = "/thread/c1",
        });
        var plain = await PostAskAsync(client, new
        {
            title = "Which retry policy for payouts?",
            recipients = new[] { recipient },
            body = "Exponential from 30 s, capped at 5 tries, or a fixed 2 minutes?",
            allowsPrompt = true,
        });

        var scrub = new Scrubber();
        return new Dictionary<string, string>
        {
            ["asks-open.json"] = scrub.Json(await KeepAsync(client, "/api/asks?state=open", [rename, plain])),
            ["inbox.json"] = scrub.Json(await KeepAsync(client, "/api/inbox?limit=50", [GrillInvite.ToString("D"), Disagreement.ToString("D")])),
            ["attention.json"] = scrub.Json(await AttentionAsync(client)),
            ["ask-preferences.json"] = scrub.Json(await client.GetStringAsync("/api/asks/preferences")),
            ["boards-page.json"] = scrub.Json(await KeepAsync(client, "/api/boards", [boardId.ToString("D")])),
            ["board-detail.json"] = scrub.Json(await client.GetStringAsync($"/api/boards/{boardId}?view=summary")),
            ["board-columns.json"] = scrub.Json(await client.GetStringAsync($"/api/boards/{boardId}/columns")),
            ["card-thread.json"] = scrub.Json(await client.GetStringAsync($"/api/cards/{Uri.EscapeDataString(cards[0].Identifier)}/thread")),
            ["workflow-detail.json"] = scrub.Json(await client.GetStringAsync($"/api/workflows/{Workflow}")),
        };
    }

    private static async Task ResetAsync(AppDbContext db)
    {
        await db.AgentTasks.Where(t => t.Id == BlockedTask || t.Id == FailedTask).ExecuteDeleteAsync();
        await db.Set<InboxItem>().Where(i => i.Id == GrillInvite || i.Id == Disagreement).ExecuteDeleteAsync();
        await db.Set<Workflow>().Where(w => w.Id == Workflow).ExecuteUpdateAsync(u => u.SetProperty(w => w.CurrentStageId, (Guid?)null));
        await db.Set<Stage>().Where(s => s.WorkflowId == Workflow).ExecuteDeleteAsync();
        await db.Set<Workflow>().Where(w => w.Id == Workflow).ExecuteDeleteAsync();
        await db.Set<WorkflowTemplate>().Where(t => t.Id == Template).ExecuteDeleteAsync();
        var boards = await db.Boards.Where(b => b.ProjectId == Project).Select(b => b.Id).ToListAsync();
        await db.Cards.Where(c => boards.Contains(c.BoardId)).ExecuteDeleteAsync();
        await db.Set<BoardColumn>().Where(c => boards.Contains(c.BoardId)).ExecuteDeleteAsync();
        await db.Boards.Where(b => b.ProjectId == Project).ExecuteDeleteAsync();
        await db.Projects.Where(p => p.Id == Project).ExecuteDeleteAsync();
    }

    private static Stage Stage(int order, string name, StageStatus status, bool gate, DateTime now) => new()
    {
        Id = Guid.Parse($"eeeeeeee-0240-4000-8000-0000000001{order:D2}"), WorkflowId = Workflow, Name = name, Description = $"{name} the change.",
        StageOrder = order, Status = status, ExecutorType = gate ? "human" : "agent", GateRequired = gate, CreatedAt = now.AddHours(-3),
        CompletedAt = status == StageStatus.Completed ? now.AddHours(-3 + order) : null,
    };

    private static AgentTask Task(Guid id, string title, AgentTaskStatus status, string reason, DateTime at) => new()
    {
        Id = id, RootTaskId = id, Title = title, Goal = title, Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, ModelLevel = AgentModelLevel.High,
        Workspace = WorkspaceMode.Shared, WorkingDirectory = Path.GetTempPath(), Status = status, ReplyTo = AgentTaskReplyTo.None,
        FailureReason = reason, OwnerLogin = "alice", CreatedAt = at, DispatchedAt = at,
        CompletedAt = status == AgentTaskStatus.Failed ? at.AddMinutes(12) : null,
    };

    private static async Task<string> PostAskAsync(HttpClient client, object body)
    {
        using var response = await client.PostAsJsonAsync("/api/asks", body);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"POST /api/asks: {(int)response.StatusCode} {text}");
        return JsonNode.Parse(text)!["id"]!.GetValue<string>();
    }

    private static async Task<string> AttentionAsync(HttpClient client)
    {
        const string url = "/api/attention";
        static string Kind(JsonNode? row) => row!["kind"]!.GetValue<string>();

        var feed = JsonNode.Parse(await client.GetStringAsync(url))!;
        var items = feed["items"]!.AsArray();
        var counts = feed["kindCounts"]!.AsArray();
        var fleet = items.CountBy(Kind).ToDictionary();
        Keep(items, url, "taskId", [BlockedTask.ToString("D"), FailedTask.ToString("D")]);

        // The supervisor can add a Check interpreter alert even on a fresh host. Verify the real
        // census for each story kind before narrowing both rows and counts to the same tasks.
        var storyCounts = new JsonArray();
        foreach (var (kind, count) in items.CountBy(Kind))
        {
            var row = counts.Single(c => Kind(c) == kind)!.DeepClone();
            if (row["count"]!.GetValue<int>() != fleet[kind])
                throw new InvalidOperationException($"{url} kindCounts disagrees with the {fleet[kind]} {kind} items.");
            row["count"] = count;
            storyCounts.Add(row);
        }
        feed["kindCounts"] = storyCounts;
        return feed.ToJsonString();
    }

    private static async Task<string> KeepAsync(HttpClient client, string url, IReadOnlyList<string> ids)
    {
        var array = JsonNode.Parse(await client.GetStringAsync(url))!.AsArray();
        Keep(array, url, "id", ids);
        return array.ToJsonString();
    }

    /// <summary>Keep only the scenario's rows, in their order.</summary>
    private static void Keep(JsonArray array, string url, string idProperty, IReadOnlyList<string> ids)
    {
        var order = ids.Select(id => id.ToLowerInvariant()).ToList();
        var kept = array.Where(item => order.Contains((item![idProperty]?.GetValue<string>() ?? "").ToLowerInvariant()))
            .OrderBy(item => order.IndexOf(item![idProperty]!.GetValue<string>().ToLowerInvariant()))
            .Select(item => item!.DeepClone()).ToList();
        if (kept.Count != ids.Count)
            throw new InvalidOperationException($"{url} returned {kept.Count} of the scenario's {ids.Count} rows.");
        array.Clear();
        foreach (var item in kept)
            array.Add(item);
    }

    /// <summary>GUIDs to placeholders in order of first appearance across the whole capture; timestamps to one instant; indented.</summary>
    private sealed class Scrubber
    {
        private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);

        public string Json(string json)
        {
            var scrubbed = Regex.Replace(json, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", m =>
            {
                if (!_map.TryGetValue(m.Value, out var placeholder))
                    _map[m.Value] = placeholder = $"00000000-0000-0000-0240-{_map.Count + 1:D12}";
                return placeholder;
            });
            scrubbed = Regex.Replace(scrubbed, @"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?", "2026-02-03T09:00:00Z");
            return JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>(scrubbed), new JsonSerializerOptions { WriteIndented = true });
        }
    }
}
