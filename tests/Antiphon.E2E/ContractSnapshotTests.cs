using Antiphon.Tests.TestHelpers;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.E2E.Fixtures;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.E2E;

/// <summary>
/// The backend↔frontend CONTRACT snapshots. Each test drives the REAL app (shared
/// WebApplicationFactory/Kestrel + Postgres — see <see cref="SharedApp"/>) through a deterministic
/// scenario and snapshots the scrubbed response JSON into
/// <c>client/src/test/fixtures/contract/</c> — the ONLY data Storybook stories may seed their
/// mocks from. A drifted backend response fails here (delete the fixture file to re-capture after
/// verifying the frontend against the new shape), so stories/screenshots can never silently mock
/// a shape the backend no longer produces.
/// </summary>
[NotInParallel]
[ParallelLimiter<ProcessSpawnLimit>]
[Category("OptIn")]
public class ContractSnapshotTests
{
    [Test]
    public async Task Review_workflow_validation_problem_contract()
    {
        var app = await SharedApp.GetAsync();
        var samples = new Dictionary<string, string>
        {
            ["malformed"] = "{\"nodes\":[",
            ["nesting"] = "{\"params\":" + new string('[', 80) + "0" + new string(']', 80) + "}",
            ["graph"] = JsonSerializer.Serialize(new { nodes = new object?[257] }),
        };
        var problems = new JsonObject();
        foreach (var (name, payload) in samples)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/review-workflows/validate");
            request.Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
            request.Headers.Add("X-Correlation-Id", "review-workflow-contract");
            using var response = await app.HttpClient.SendAsync(request);
            ((int)response.StatusCode).ShouldBe(400, name);
            response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json", name);
            problems[name] = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        }

        const string fixture = "review-workflow-validation-problems.json";
        var expected = await File.ReadAllTextAsync(Path.Combine(FixturesDir(), fixture));
        Normalize(problems.ToJsonString()).ShouldBe(Normalize(expected), $"Backend contract drifted from {fixture}.");
    }

    /// <summary>
    /// CARD-2548 (rc runs 10c0fae6 and 691dca88, e2e-ordinary-all-split-46): the shared host boots Program in Development, whose
    /// host defaults add the server assembly's <c>dotnet user-secrets</c> store (antiphon-server). On the desktop that store holds
    /// the operator's review settings, <c>Review:DefaultViewerLogin</c> among them, so every request ran as that login rather than
    /// the seeded admin and <see cref="Page_story_contracts"/> saw none of the asks it opened for "admin"; server2, with no store,
    /// passed. The E2E host reads no user-secrets source at all, whatever machine it boots on (the service host's twin is
    /// <c>ProductionRunnerIsolationTests.The_shared_host_reads_no_user_secrets_store</c>).
    /// </summary>
    [Test]
    public async Task The_shared_host_reads_no_user_secrets_store()
    {
        var app = await SharedApp.GetAsync();
        (await app.HttpClient.GetAsync("/health")).IsSuccessStatusCode.ShouldBeTrue("control: the shared host is up");

        var root = (IConfigurationRoot)app.Services.GetRequiredService<IConfiguration>();
        UserSecretsProviders(root.Providers).ShouldBeEmpty("the machine's user-secrets store must not configure the E2E host");
    }

    private static IEnumerable<string> UserSecretsProviders(IEnumerable<IConfigurationProvider> providers) =>
        providers.SelectMany(p => p switch
        {
            JsonConfigurationProvider { Source.Path: AntiphonAppFixture.UserSecretsFileName } json => new[] { json.Source.Path! },
            ChainedConfigurationProvider { Configuration: IConfigurationRoot inner } => UserSecretsProviders(inner.Providers),
            _ => Enumerable.Empty<string>(),
        });

    /// <summary>
    /// GitHub #240: the page stories that had none seed from these: the Inbox (open asks, notifications, ask preferences), Attention
    /// (a blocked and a failed agent task), a board with its columns and a card's thread, and a workflow at its review gate (see
    /// <see cref="Contracts.PageStoriesContract"/>).
    /// </summary>
    [Test]
    public async Task Page_story_contracts()
    {
        var app = await SharedApp.GetAsync();
        var fixtures = await Contracts.PageStoriesContract.CaptureAsync(app.HttpClient, app.Services, "admin");
        foreach (var (name, json) in fixtures)
        {
            var path = Path.Combine(FixturesDir(), name);
            if (!File.Exists(path))
            {
                await File.WriteAllTextAsync(path, json);
                Console.WriteLine($"CAPTURED contract fixture {name}");
                continue;
            }

            Normalize(await File.ReadAllTextAsync(path)).ShouldBe(Normalize(json),
                $"Backend contract drifted from {name}. If the change is intentional, verify the stories against the new shape, delete the fixture "
                + "and re-run to re-capture.");
        }
    }

    [Test]
    public async Task Agent_files_review_threads_and_content_contracts()
    {
        var app = await SharedApp.GetAsync();

        // ---- deterministic scenario: a git workspace with known files + agent activity ----
        var workspace = Path.Combine(Path.GetTempPath(), $"antiphon-contract-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        try
        {
            (await GitAsync(workspace, "init")).ShouldBeTrue("git CLI required for the contract scenario");
            await GitAsync(workspace, "config", "user.email", "contract@antiphon.local");
            await GitAsync(workspace, "config", "user.name", "Contract Tests");
            await File.WriteAllTextAsync(
                Path.Combine(workspace, "README.md"),
                "# Contract Workspace\n\nOriginal committed content.\n");
            await GitAsync(workspace, "add", ".");
            await GitAsync(workspace, "commit", "-m", "seed");
            await File.WriteAllTextAsync(
                Path.Combine(workspace, "README.md"),
                "# Contract Workspace\n\nEdited by the agent for the contract scenario.\n");
            Directory.CreateDirectory(Path.Combine(workspace, "notes"));
            await File.WriteAllTextAsync(
                Path.Combine(workspace, "notes", "report.md"),
                "# Report\n\n- finding one\n- finding two\n");

            var create = await app.HttpClient.PostAsJsonAsync("/api/agents", new
            {
                // The provisioner includes this name in CLAUDE.md, whose real hash is snapshotted.
                name = "Contract Agent",
                workingDirectory = workspace,
            });
            create.EnsureSuccessStatusCode();
            var agent = JsonNode.Parse(await create.Content.ReadAsStringAsync())!;
            var agentId = agent["id"]!.GetValue<string>();

            // Agent activity + an ANSWERED review thread, seeded at the DB tier (transcript entries
            // and agent comments are produced by live sessions in production).
            var sessionId = Guid.NewGuid();
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var dbAgent = await db.Agents.FirstAsync(a => a.Id == Guid.Parse(agentId));
                dbAgent.PersistentSessionId = sessionId.ToString("D");
                db.AgentSessions.Add(new AgentSession
                {
                    Id = sessionId, CardId = null, DefinitionName = "fake",
                    AgentKind = Server.Domain.Enums.AgentKind.ClaudeCode,
                    Status = Server.Domain.Enums.SessionStatus.Running,
                    Cwd = workspace, Cols = 120, Rows = 30,
                    CreatedAt = DateTime.UtcNow, StartedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow,
                });
                // A deterministic two-turn conversation with API-call usage + spaced timestamps —
                // the transcript contract carries the token/wall-clock metrics the UI computes
                // (fixed instants; this snapshot is captured with timestamp scrubbing OFF because
                // the offsets ARE the data). Uuids/apiCallIds are non-GUID strings on purpose so
                // the GUID scrubber leaves them alone.
                var t0 = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
                // The tool input is a Windows-captured agent path (CARD-1648): seed it with a fixed
                // backslash separator so every host serialises the snapshot text Windows captured.
                var readmePath = WindowsSeedPath(workspace, "README.md");
                db.TranscriptEntries.AddRange(
                    Entry(sessionId, 1, TranscriptKinds.UserPrompt, t0,
                        e => { e.Role = "user"; e.Text = "Update the README for the new invoice flow."; }),
                    Entry(sessionId, 2, TranscriptKinds.Thinking, t0.AddSeconds(2), e =>
                    {
                        e.Role = "assistant"; e.Text = "The wording needs to mention the invoice flow.";
                        Usage(e, "msg_contract_1", 4, 210, 15000, 2000);
                    }),
                    Entry(sessionId, 3, TranscriptKinds.ToolCall, t0.AddSeconds(3), e =>
                    {
                        e.Role = "assistant"; e.ToolName = "Edit"; e.ToolUseId = "toolu_contract_1";
                        e.ToolInput = JsonSerializer.Serialize(new { file_path = readmePath });
                        Usage(e, "msg_contract_1", 4, 210, 15000, 2000);
                    }),
                    Entry(sessionId, 4, TranscriptKinds.ToolResult, t0.AddSeconds(6),
                        e => { e.Role = "user"; e.ToolUseId = "toolu_contract_1"; e.Text = "OK"; e.ToolIsError = false; }),
                    Entry(sessionId, 5, TranscriptKinds.AssistantText, t0.AddSeconds(8), e =>
                    {
                        e.Role = "assistant"; e.Text = "README updated for the invoice flow.";
                        Usage(e, "msg_contract_2", 6, 180, 17000, 0);
                    }),
                    Entry(sessionId, 6, TranscriptKinds.TurnEnd, t0.AddSeconds(8), e =>
                    {
                        e.Role = "assistant"; e.StopReason = "end_turn";
                        Usage(e, "msg_contract_2", 6, 180, 17000, 0);
                    }),
                    Entry(sessionId, 7, TranscriptKinds.UserPrompt, t0.AddSeconds(90),
                        e => { e.Role = "user"; e.Text = "Great — anything else changed?"; }),
                    Entry(sessionId, 8, TranscriptKinds.AssistantText, t0.AddSeconds(94), e =>
                    {
                        e.Role = "assistant"; e.Text = "No — only the README changed.";
                        Usage(e, "msg_contract_3", 3, 45, 17200, 0);
                    }),
                    Entry(sessionId, 9, TranscriptKinds.TurnEnd, t0.AddSeconds(95), e =>
                    {
                        e.Role = "assistant"; e.StopReason = "end_turn";
                        Usage(e, "msg_contract_3", 3, 45, 17200, 0);
                    }));
                await db.SaveChangesAsync();
            }

            var threadResponse = await app.HttpClient.PostAsJsonAsync($"/api/agents/{agentId}/review/threads", new
            {
                path = "README.md",
                line = 3,
                snippet = "Edited by the agent for the contract scenario.",
                body = "Is this edit intentional?",
                dispatch = false,
            });
            threadResponse.EnsureSuccessStatusCode();
            var threadId = JsonNode.Parse(await threadResponse.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.ReviewComments.Add(new ReviewComment
                {
                    Id = Guid.NewGuid(), ThreadId = Guid.Parse(threadId),
                    Author = ReviewCommentAuthor.Agent,
                    Body = "Yes — intentional; the wording matches the new invoice flow.",
                    CreatedAt = DateTime.UtcNow,
                });
                var thread = await db.ReviewThreads.FirstAsync(t => t.Id == Guid.Parse(threadId));
                thread.Status = ReviewThreadStatus.AwaitingHuman;
                await db.SaveChangesAsync();
            }

            var mark = await app.HttpClient.PostAsJsonAsync($"/api/agents/{agentId}/files/review", new
            {
                paths = new[] { "notes/report.md" },
                prefix = (string?)null,
                level = "viewed",
            });
            mark.EnsureSuccessStatusCode();

            // ---- snapshot the contracts ----
            await SnapshotAsync(app, $"/api/agents/{agentId}/files", "agent-files.json", workspace);
            await SnapshotAsync(app, $"/api/agents/{agentId}/review/threads", "review-threads.json", workspace);
            await SnapshotAsync(
                app, $"/api/agents/{agentId}/files/content?path=README.md&rev=work", "file-content-work.json", workspace);
            await SnapshotAsync(
                app, $"/api/agents/{agentId}/files/content?path=README.md&rev=head", "file-content-head.json", workspace);
            // Timestamps NOT scrubbed here: the seeded instants are already fixed, and the offsets
            // between them are what the transcript UI turns into duration/idle metrics.
            await SnapshotAsync(
                app, $"/api/sessions/{sessionId:D}/transcript", "session-transcript.json", workspace,
                scrubTimestamps: false);
        }
        finally
        {
            try { ReadOnlyDirectory.Delete(workspace); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task Delegated_task_board_and_drawer_contracts()
    {
        var app = await SharedApp.GetAsync();

        // A run with the shape the design is FOR — orchestrator → sub-orchestrator → worker —
        // carrying every state the board has to render: all four tiers, all four lanes, an
        // escalation, and each workspace mode. Seeded at the DB tier (like the transcript above)
        // because the interesting part is the projection, not the creation path, which
        // AgentTaskServiceIntegrationTests already covers.
        const string cwd = @"C:\src\antiphon";
        var t0 = new DateTime(2026, 2, 3, 9, 0, 0, DateTimeKind.Utc);
        var root = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        var schema = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
        var suite = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");
        var install = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000004");
        var hang = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000005");

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (await db.AgentTasks.AnyAsync(t => t.RootTaskId == root))
            {
                db.AgentTaskEvents.RemoveRange(db.AgentTaskEvents.Where(e => db.AgentTasks
                    .Where(t => t.RootTaskId == root).Select(t => t.Id).Contains(e.AgentTaskId)));
                db.AgentTasks.RemoveRange(db.AgentTasks.Where(t => t.RootTaskId == root));
                await db.SaveChangesAsync();
            }

            // Fixed agent ids as well as fixed task ids: the snapshot carries agentId, so a random
            // one would make this test fail on its own second run instead of on a real drift.
            var agents = new Dictionary<string, Guid>
            {
                ["task-upgrade"] = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001"),
                ["task-schema"] = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002"),
                ["task-suite"] = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000003"),
                ["task-install"] = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000004"),
                ["task-hang"] = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000005"),
            };
            var levels = new Dictionary<string, Server.Domain.Enums.AgentModelLevel>
            {
                ["task-upgrade"] = Server.Domain.Enums.AgentModelLevel.Frontier,
                ["task-schema"] = Server.Domain.Enums.AgentModelLevel.Frontier,
                ["task-suite"] = Server.Domain.Enums.AgentModelLevel.Low,
                ["task-install"] = Server.Domain.Enums.AgentModelLevel.Medium,
                ["task-hang"] = Server.Domain.Enums.AgentModelLevel.Frontier,
            };
            var existing = await db.Agents
                .Where(a => agents.Values.Contains(a.Id)).Select(a => a.Id).ToListAsync();
            foreach (var (name, id) in agents.Where(a => !existing.Contains(a.Value)))
                db.Agents.Add(DelegateAgent(id, name, cwd, levels[name], t0));
            await db.SaveChangesAsync();

            var projectX = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1");
            var projectY = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa2");
            var boardB1 = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbb1");
            var boardC = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbb3");
            var cardB1 = Guid.Parse("cccccccc-cccc-cccc-cccc-ccccccccccc1");
            var cardC = Guid.Parse("cccccccc-cccc-cccc-cccc-ccccccccccc3");
            if (!await db.Projects.AnyAsync(p => p.Id == projectX))
            {
                db.Add(new Project
                {
                    Id = projectX, Name = "Antiphon", GitRepositoryUrl = "https://example.test/antiphon",
                    CreatedAt = t0, UpdatedAt = t0,
                });
                db.Add(new Project
                {
                    Id = projectY, Name = "gym-stat", GitRepositoryUrl = "https://example.test/gym-stat",
                    CreatedAt = t0, UpdatedAt = t0,
                });
                db.Add(new Board
                {
                    Id = boardB1, ProjectId = projectX, Name = "Antiphon board",
                    MaxConcurrentSessions = 1, CreatedAt = t0, UpdatedAt = t0,
                });
                db.Add(new Board
                {
                    Id = boardC, ProjectId = projectY, Name = "gym-stat board",
                    MaxConcurrentSessions = 1, CreatedAt = t0, UpdatedAt = t0,
                });
                var colB1 = new BoardColumn
                {
                    Id = Guid.Parse("dddddddd-dddd-dddd-dddd-ddddddddddd1"),
                    BoardId = boardB1, StateKey = "backlog-b1", Name = "Backlog",
                    ColumnOrder = 0, CardStatus = CardStatus.Backlog, CreatedAt = t0, UpdatedAt = t0,
                };
                var colC = new BoardColumn
                {
                    Id = Guid.Parse("dddddddd-dddd-dddd-dddd-ddddddddddd3"),
                    BoardId = boardC, StateKey = "backlog-c", Name = "Backlog",
                    ColumnOrder = 0, CardStatus = CardStatus.Backlog, CreatedAt = t0, UpdatedAt = t0,
                };
                db.AddRange(colB1, colC);
                db.Add(new Card
                {
                    Id = cardB1, BoardId = boardB1, BoardColumnId = colB1.Id,
                    Identifier = "CARD-0039", Title = "CARD-0039", Description = "scope",
                    CreatedAt = t0, UpdatedAt = t0,
                });
                db.Add(new Card
                {
                    Id = cardC, BoardId = boardC, BoardColumnId = colC.Id,
                    Identifier = "CARD-0039", Title = "CARD-0039", Description = "scope",
                    CreatedAt = t0, UpdatedAt = t0,
                });
                await db.SaveChangesAsync();
            }

            db.AgentTasks.AddRange(
                Task(root, root, null, 0, "Ship the Postgres 18 upgrade", cwd, t0, agents["task-upgrade"], "task-upgrade", t =>
                {
                    t.Kind = Server.Domain.Enums.AgentTaskKind.Orchestrator;
                    t.Role = Server.Domain.Enums.AgentTaskRole.Plan;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Frontier;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Working;
                    t.ProjectId = projectX;
                    t.CardId = cardB1;
                    t.DispatchedAt = t0;
                    t.TokensIn = 84_000; t.CacheReadTokens = 2_400_000; t.CacheCreationTokens = 41_000;
                    t.TokensOut = 3_100; t.CostUsd = 0.412m; t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }),
                Task(schema, root, root, 1, "Migrate the schema and connection strings", cwd, t0.AddMinutes(2),
                    agents["task-schema"], "task-schema", t =>
                {
                    t.Kind = Server.Domain.Enums.AgentTaskKind.Orchestrator;
                    t.Role = Server.Domain.Enums.AgentTaskRole.Code;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Frontier;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Working;
                    t.CardId = cardB1;
                    t.Workspace = Server.Domain.Enums.WorkspaceMode.Worktree;
                    t.MergeTargetRef = "feat/pg18";
                    t.DispatchedAt = t0.AddMinutes(2);
                    t.TokensIn = 61_500; t.CacheReadTokens = 1_850_000; t.CacheCreationTokens = 32_000;
                    t.TokensOut = 4_800; t.CostUsd = 0.318m; t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }),
                Task(suite, root, schema, 2, "Run the integration suite and report failures", cwd, t0.AddMinutes(9),
                    agents["task-suite"], "task-suite", t =>
                {
                    t.Role = Server.Domain.Enums.AgentTaskRole.Test;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Low;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Succeeded;
                    t.ProjectId = projectX;
                    t.Scope = "tests/**";
                    t.DispatchedAt = t0.AddMinutes(9);
                    t.CompletedAt = t0.AddMinutes(13).AddSeconds(24);
                    t.Result = "3 failures, all in Antiphon.Tests.Application.CardServiceTests — "
                        + "each is a missing checkpoint dependency, not a schema problem. Rerun with "
                        + "dotnet run --project tests/Antiphon.Tests.";
                    t.TokensIn = 22_000; t.CacheReadTokens = 430_000; t.CacheCreationTokens = 9_000;
                    t.TokensOut = 900; t.CostUsd = 0.019m; t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }),
                Task(install, root, root, 1, "Rewrite the Windows install section", cwd, t0.AddMinutes(3),
                    agents["task-install"], "task-install", t =>
                {
                    t.Role = Server.Domain.Enums.AgentTaskRole.Docs;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Medium;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Blocked;
                    t.ProjectId = projectY;
                    t.CardId = cardC;
                    t.Workspace = Server.Domain.Enums.WorkspaceMode.ReadOnly;
                    t.Scope = "docs/setup.md";
                    t.DispatchedAt = t0.AddMinutes(3);
                    t.Result = "Rewrote \"## Windows install\" in docs/setup.md — 34 lines changed, "
                        + "every command now pwsh 7.\n\nOne decision is yours: should the old cmd "
                        + "examples be deleted, or kept alongside?";
                    t.TokensIn = 18_400; t.CacheReadTokens = 520_000; t.CacheCreationTokens = 11_000;
                    t.TokensOut = 1_250; t.CostUsd = 0.031m; t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }),
                Task(hang, root, root, 1, "Find out why the suite hangs on CI", cwd, t0.AddMinutes(4),
                    agents["task-hang"], "task-hang", t =>
                {
                    t.Role = Server.Domain.Enums.AgentTaskRole.Debug;
                    // The escalation ladder, visible on the chip: started at opus, now on fable.
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Frontier;
                    t.EscalatedFrom = Server.Domain.Enums.AgentModelLevel.High;
                    t.Attempt = 2;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Queued;
                    t.Result = "Could not reproduce in 25 minutes; the hang only appears under load.";
                    t.TokensIn = 40_100; t.CacheReadTokens = 1_150_000; t.CacheCreationTokens = 21_000;
                    t.TokensOut = 2_600; t.CostUsd = 0.204m; t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }));

            db.AgentTaskEvents.AddRange(
                Event(install, Server.Domain.Enums.AgentTaskEventType.Created,
                    "Worker/Docs at Medium (role policy) in " + cwd, t0.AddMinutes(3),
                    Server.Domain.Enums.AgentModelLevel.Medium),
                Event(install, Server.Domain.Enums.AgentTaskEventType.Dispatched,
                    "Dispatched to agent 'task-install' (sonnet) in " + cwd, t0.AddMinutes(3).AddSeconds(4),
                    Server.Domain.Enums.AgentModelLevel.Medium),
                Event(install, Server.Domain.Enums.AgentTaskEventType.Blocked,
                    "Delegate asked a question.", t0.AddMinutes(7).AddSeconds(11), null));
            await db.SaveChangesAsync();
        }

        // Timestamps NOT scrubbed: the chips show elapsed and the drawer shows a timeline, so the
        // OFFSETS between these instants are the data. Ids are fixed, so there is nothing to scrub.
        await SnapshotAsync(app, $"/api/agent-tasks?rootId={root:D}", "agent-tasks.json",
            workspace: null, scrubTimestamps: false, scrubGuids: false);
        await SnapshotAsync(app, $"/api/agent-tasks/{install:D}", "agent-task-detail.json",
            workspace: null, scrubTimestamps: false, scrubGuids: false);

        // CARD-0508 V-10. The legacy drawer above proves the four-null/Unset default shape; this
        // half proves the same five fields carry a REAL recorded decision out over HTTP, by their
        // exact JSON names, without disturbing the merge target that sits beside them. Asserted on
        // the raw body rather than a DTO so a rename cannot pass by deserialising into the old
        // property, and asserted on the Worktree task because that is the only workspace mode for
        // which a base is ever recorded.
        const string baseSha = "4d1f0a9c7b2e5d3846af90c1b7e25d8f3a6c0b14";
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var worktreeTask = await db.AgentTasks.SingleAsync(t => t.Id == schema);
            worktreeTask.WorktreeBaseRequestedRef = "feat/pg18";
            worktreeTask.WorktreeBaseRef = "master";
            worktreeTask.WorktreeBaseSource = Server.Domain.Enums.WorktreeBaseSource.DefaultBranch;
            worktreeTask.WorktreeBaseTaskId = null;
            worktreeTask.WorktreeBaseSha = baseSha;
            await db.SaveChangesAsync();
        }

        var drawer = await app.HttpClient.GetAsync($"/api/agent-tasks/{schema:D}");
        drawer.EnsureSuccessStatusCode();
        var drawerJson = await drawer.Content.ReadAsStringAsync();
        using var drawerDoc = JsonDocument.Parse(drawerJson);
        var drawerRoot = drawerDoc.RootElement;
        // GetProperty throws on a renamed field, so each line pins the wire NAME as well as value.
        drawerRoot.GetProperty("worktreeBaseRequestedRef").GetString().ShouldBe("feat/pg18");
        drawerRoot.GetProperty("worktreeBaseRef").GetString().ShouldBe("master");
        drawerRoot.GetProperty("worktreeBaseSource").GetString().ShouldBe("DefaultBranch");
        drawerRoot.GetProperty("worktreeBaseTaskId").ValueKind.ShouldBe(JsonValueKind.Null);
        drawerRoot.GetProperty("worktreeBaseSha").GetString().ShouldBe(baseSha);
        // The base is a new, independent field: recording it never edits the merge target.
        drawerRoot.GetProperty("mergeTargetRef").GetString().ShouldBe("feat/pg18");

        // Board summaries are deliberately NOT widened by this card: the five fields belong to the
        // drawer only, so a board row must still not mention any of them.
        var board = await app.HttpClient.GetAsync($"/api/agent-tasks?rootId={root:D}");
        board.EnsureSuccessStatusCode();
        (await board.Content.ReadAsStringAsync()).ShouldNotContain("worktreeBase");
    }

    /// <summary>
    /// CARD-0002 S2. Own test so a pre-existing <c>agent-tasks.json</c> drift (extra summary
    /// fields the fixture was never recaptured against) cannot block capturing the home-rail
    /// contract. Seeds the same unbound-task run plus a Review card, a NeedsDecision card,
    /// and a bound Working task.
    /// </summary>
    [Test]
    public async Task Home_tasks_rail_contract()
    {
        var app = await SharedApp.GetAsync();
        const string cwd = @"C:\src\antiphon";
        var t0 = new DateTime(2026, 2, 3, 9, 0, 0, DateTimeKind.Utc);
        var root = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        var schema = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
        var suite = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");
        var install = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000004");
        var hang = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000005");

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (await db.AgentTasks.AnyAsync(t => t.RootTaskId == root))
            {
                db.AgentTaskEvents.RemoveRange(db.AgentTaskEvents.Where(e => db.AgentTasks
                    .Where(t => t.RootTaskId == root).Select(t => t.Id).Contains(e.AgentTaskId)));
                db.AgentTasks.RemoveRange(db.AgentTasks.Where(t => t.RootTaskId == root));
                await db.SaveChangesAsync();
            }

            var agents = new Dictionary<string, Guid>
            {
                ["task-upgrade"] = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001"),
                ["task-schema"] = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002"),
                ["task-suite"] = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000003"),
                ["task-install"] = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000004"),
                ["task-hang"] = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000005"),
            };
            var levels = new Dictionary<string, Server.Domain.Enums.AgentModelLevel>
            {
                ["task-upgrade"] = Server.Domain.Enums.AgentModelLevel.Frontier,
                ["task-schema"] = Server.Domain.Enums.AgentModelLevel.Frontier,
                ["task-suite"] = Server.Domain.Enums.AgentModelLevel.Low,
                ["task-install"] = Server.Domain.Enums.AgentModelLevel.Medium,
                ["task-hang"] = Server.Domain.Enums.AgentModelLevel.Frontier,
            };
            var existing = await db.Agents
                .Where(a => agents.Values.Contains(a.Id)).Select(a => a.Id).ToListAsync();
            foreach (var (name, id) in agents.Where(a => !existing.Contains(a.Value)))
                db.Agents.Add(DelegateAgent(id, name, cwd, levels[name], t0));
            await db.SaveChangesAsync();

            db.AgentTasks.AddRange(
                Task(root, root, null, 0, "Ship the Postgres 18 upgrade", cwd, t0, agents["task-upgrade"], "task-upgrade", t =>
                {
                    t.Kind = Server.Domain.Enums.AgentTaskKind.Orchestrator;
                    t.Role = Server.Domain.Enums.AgentTaskRole.Plan;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Frontier;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Working;
                    t.DispatchedAt = t0;
                    t.TokensIn = 84_000; t.CacheReadTokens = 2_400_000; t.CacheCreationTokens = 41_000;
                    t.TokensOut = 3_100; t.CostUsd = 0.412m; t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }),
                Task(schema, root, root, 1, "Migrate the schema and connection strings", cwd, t0.AddMinutes(2),
                    agents["task-schema"], "task-schema", t =>
                {
                    t.Kind = Server.Domain.Enums.AgentTaskKind.Orchestrator;
                    t.Role = Server.Domain.Enums.AgentTaskRole.Code;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Frontier;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Working;
                    t.Workspace = Server.Domain.Enums.WorkspaceMode.Worktree;
                    t.MergeTargetRef = "feat/pg18";
                    t.DispatchedAt = t0.AddMinutes(2);
                    t.TokensIn = 61_500; t.CacheReadTokens = 1_850_000; t.CacheCreationTokens = 32_000;
                    t.TokensOut = 4_800; t.CostUsd = 0.318m; t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }),
                Task(suite, root, schema, 2, "Run the integration suite and report failures", cwd, t0.AddMinutes(9),
                    agents["task-suite"], "task-suite", t =>
                {
                    t.Role = Server.Domain.Enums.AgentTaskRole.Test;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Low;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Succeeded;
                    t.Scope = "tests/**";
                    t.DispatchedAt = t0.AddMinutes(9);
                    t.CompletedAt = t0.AddMinutes(13).AddSeconds(24);
                    t.TokensIn = 22_000; t.CacheReadTokens = 430_000; t.CacheCreationTokens = 9_000;
                    t.TokensOut = 900; t.CostUsd = 0.019m; t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }),
                Task(install, root, root, 1, "Rewrite the Windows install section", cwd, t0.AddMinutes(3),
                    agents["task-install"], "task-install", t =>
                {
                    t.Role = Server.Domain.Enums.AgentTaskRole.Docs;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Medium;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Blocked;
                    t.Workspace = Server.Domain.Enums.WorkspaceMode.ReadOnly;
                    t.Scope = "docs/setup.md";
                    t.DispatchedAt = t0.AddMinutes(3);
                    t.TokensIn = 18_400; t.CacheReadTokens = 520_000; t.CacheCreationTokens = 11_000;
                    t.TokensOut = 1_250; t.CostUsd = 0.031m; t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }),
                Task(hang, root, root, 1, "Find out why the suite hangs on CI", cwd, t0.AddMinutes(4),
                    agents["task-hang"], "task-hang", t =>
                {
                    t.Role = Server.Domain.Enums.AgentTaskRole.Debug;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Frontier;
                    t.EscalatedFrom = Server.Domain.Enums.AgentModelLevel.High;
                    t.Attempt = 2;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Queued;
                    t.TokensIn = 40_100; t.CacheReadTokens = 1_150_000; t.CacheCreationTokens = 21_000;
                    t.TokensOut = 2_600; t.CostUsd = 0.204m; t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }));
            await db.SaveChangesAsync();
            await SeedHomeTasksScenarioAsync(db, cwd, t0);
        }

        var homeIds = new HashSet<Guid>
        {
            root, schema, suite, install, hang,
            HomeReviewCardId, HomeDecisionCardId, HomeRunningCardId,
        };
        await SnapshotHomeTasksAsync(app, homeIds);
    }

    /// <summary>
    /// CARD-0031 S3. Own scenario so a home-rail recapture cannot pick up a bound Plan worker.
    /// Seeds one in-flight Shared writer, one queued task behind that lease, and one ready card.
    /// </summary>
    [Test]
    public async Task Pipeline_status_contract()
    {
        var app = new AntiphonAppFixture
        {
            ConfigureOwnedHost = PipelineContractScenario.Configure,
            ConfigureOwnedServices = PipelineContractScenario.ConfigureServices,
        };
        await app.InitializeAsync();
        try
        {
        const string cwd = @"C:\src\antiphon-pipeline";
        var t0 = new DateTime(2026, 2, 3, 9, 0, 0, DateTimeKind.Utc);

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await SeedPipelineScenarioAsync(db, cwd, t0);
            await scope.ServiceProvider.GetRequiredService<RunnerDefaultSettingsService>()
                .EnsureInitializedAsync(CancellationToken.None);
            (await db.RunnerRoutingSettings.SingleAsync()).UpdatedAt = t0;
            await db.SaveChangesAsync();
        }

        // Seed the observation before capture regardless of when the periodic poll first runs.
        await app.Services.GetRequiredService<ISessionRunnerDirectory>()
            .DescribeForPollingAsync(null, CancellationToken.None);
        await SnapshotPipelineAsync(
            app,
            new HashSet<Guid> { PipelineHolderTaskId, PipelineQueuedTaskId, PipelinePlanTaskId, PipelineBlockedTaskId },
            PipelineCandidateCardIds.Append(PipelineReadyCardId).ToHashSet());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    /// <summary>
    /// CARD-0094 S3. Fleet-global <c>GET /api/cards?status=Backlog</c> is otherwise polluted by
    /// whatever else SharedApp has written. Keep the scenario's own ids so the fixture is what
    /// Storybook seeds, and leave timestamps/ids unscrubbed — they are fixed in the seed, and
    /// quadrant/rank on the wire are computed at capture from those stored values.
    /// </summary>
    [Test]
    public async Task Backlog_quadrant_contract()
    {
        var app = await SharedApp.GetAsync();
        var t0 = new DateTime(2026, 2, 3, 9, 0, 0, DateTimeKind.Utc);

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await SeedBacklogScenarioAsync(db, t0);
        }

        var cardIds = new HashSet<Guid>
        {
            BacklogDoFirstCardId, BacklogScheduleCardId,
            BacklogSomeday1CardId, BacklogSomeday2CardId, BacklogSomeday3CardId,
            BacklogClearCardId, BacklogGymSomedayCardId,
        };
        await SnapshotCardsBacklogAsync(app, cardIds);
        await SnapshotBoardsBacklogAsync(app, new HashSet<Guid> { BacklogAntiphonBoardId, BacklogGymBoardId });
    }

    // ---- scenario helpers ----

    private static readonly Guid HomeProjectId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid HomeBoardId = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
    private static readonly Guid HomeReviewCardId = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    private static readonly Guid HomeDecisionCardId = Guid.Parse("cccccccc-0000-0000-0000-000000000004");
    private static readonly Guid HomeRunningCardId = Guid.Parse("cccccccc-0000-0000-0000-000000000005");
    private static readonly Guid HomeBoundTaskId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000006");
    private static readonly Guid HomeBoundAgentId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000006");
    private static readonly Guid PipelineHolderTaskId = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
    private static readonly Guid PipelineQueuedTaskId = Guid.Parse("dddddddd-0000-0000-0000-000000000002");
    private static readonly Guid PipelinePlanTaskId = Guid.Parse("dddddddd-0000-0000-0000-000000000003");
    private static readonly Guid PipelineBlockedTaskId = Guid.Parse("dddddddd-0000-0000-0000-000000000004");
    private static readonly Guid PipelineHolderAgentId = Guid.Parse("dddddddd-0000-0000-0000-000000000011");
    private static readonly Guid PipelineQueuedAgentId = Guid.Parse("dddddddd-0000-0000-0000-000000000012");
    private static readonly Guid PipelineProjectId = Guid.Parse("dddddddd-0000-0000-0000-000000000021");
    private static readonly Guid PipelineBoardId = Guid.Parse("dddddddd-0000-0000-0000-000000000022");
    private static readonly Guid PipelineReadyCardId = Guid.Parse("dddddddd-0000-0000-0000-000000000023");
    private static readonly Guid[] PipelineCandidateCardIds = Enumerable.Range(40, 7)
        .Select(n => Guid.Parse($"dddddddd-0000-0000-0000-{n:000000000000}")).ToArray();
    private static readonly Guid BacklogAntiphonProjectId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");
    private static readonly Guid BacklogAntiphonBoardId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000002");
    private static readonly Guid BacklogGymProjectId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000003");
    private static readonly Guid BacklogGymBoardId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000004");
    private static readonly Guid BacklogDoFirstCardId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000101");
    private static readonly Guid BacklogScheduleCardId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000102");
    private static readonly Guid BacklogSomeday1CardId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000103");
    private static readonly Guid BacklogSomeday2CardId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000104");
    private static readonly Guid BacklogSomeday3CardId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000105");
    private static readonly Guid BacklogClearCardId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000201");
    private static readonly Guid BacklogGymSomedayCardId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000202");

    private static async Task SeedHomeTasksScenarioAsync(AppDbContext db, string cwd, DateTime t0)
    {
        db.AgentTasks.RemoveRange(db.AgentTasks.Where(t => t.Id == HomeBoundTaskId));
        db.Cards.RemoveRange(db.Cards.Where(c =>
            c.Id == HomeReviewCardId || c.Id == HomeDecisionCardId || c.Id == HomeRunningCardId));
        await db.SaveChangesAsync();

        if (!await db.Agents.AnyAsync(a => a.Id == HomeBoundAgentId))
            db.Agents.Add(DelegateAgent(HomeBoundAgentId, "task-bound", cwd, Server.Domain.Enums.AgentModelLevel.High, t0));

        if (!await db.Projects.AnyAsync(p => p.Id == HomeProjectId))
        {
            db.Projects.Add(new Project
            {
                Id = HomeProjectId,
                Name = "Home tasks contract",
                GitRepositoryUrl = "https://example.test/antiphon.git",
                LocalRepositoryPath = cwd,
                BaseBranch = "master",
                CreatedAt = t0,
                UpdatedAt = t0,
            });
        }

        if (!await db.Boards.AnyAsync(b => b.Id == HomeBoardId))
        {
            db.Boards.Add(new Board
            {
                Id = HomeBoardId,
                ProjectId = HomeProjectId,
                Name = "Home",
                CreatedAt = t0,
                UpdatedAt = t0,
            });
            var columns = new (Guid Id, string Key, string Name, Server.Domain.Enums.CardStatus Status, bool Active, bool Terminal)[]
            {
                (Guid.Parse("cccccccc-0000-0000-0000-000000000011"), "backlog", "Backlog", Server.Domain.Enums.CardStatus.Backlog, false, false),
                (Guid.Parse("cccccccc-0000-0000-0000-000000000012"), "in-progress", "In Progress", Server.Domain.Enums.CardStatus.InProgress, true, false),
                (Guid.Parse("cccccccc-0000-0000-0000-000000000013"), "review", "Review", Server.Domain.Enums.CardStatus.Review, false, false),
                (Guid.Parse("cccccccc-0000-0000-0000-000000000014"), "needs-decision", "Needs decision", Server.Domain.Enums.CardStatus.NeedsDecision, false, false),
                (Guid.Parse("cccccccc-0000-0000-0000-000000000015"), "done", "Done", Server.Domain.Enums.CardStatus.Done, false, true),
                (Guid.Parse("cccccccc-0000-0000-0000-000000000016"), "canceled", "Canceled", Server.Domain.Enums.CardStatus.Canceled, false, true),
            };
            for (var i = 0; i < columns.Length; i++)
            {
                var col = columns[i];
                db.BoardColumns.Add(new BoardColumn
                {
                    Id = col.Id,
                    BoardId = HomeBoardId,
                    StateKey = col.Key,
                    Name = col.Name,
                    ColumnOrder = i,
                    CardStatus = col.Status,
                    IsActive = col.Active,
                    IsTerminal = col.Terminal,
                    CreatedAt = t0,
                    UpdatedAt = t0,
                });
            }

            await db.SaveChangesAsync();
        }

        var columnByStatus = await db.BoardColumns
            .Where(c => c.BoardId == HomeBoardId)
            .ToDictionaryAsync(c => c.CardStatus);

        db.Cards.AddRange(
            HomeCard(HomeReviewCardId, "CARD-0002", "Tasks section on the home rail",
                Server.Domain.Enums.CardStatus.Review, columnByStatus, t0.AddMinutes(-40)),
            HomeCard(HomeDecisionCardId, "CARD-0003", "Should validation errors block save?",
                Server.Domain.Enums.CardStatus.NeedsDecision, columnByStatus, t0.AddMinutes(-20)),
            HomeCard(HomeRunningCardId, "CARD-0004", "Ship the Postgres 18 upgrade",
                Server.Domain.Enums.CardStatus.InProgress, columnByStatus, t0, startedAt: t0));
        await db.SaveChangesAsync();

        db.AgentTasks.Add(Task(
            HomeBoundTaskId, HomeBoundTaskId, null, 0,
            "CARD-0004 bound code pass", cwd, t0.AddMinutes(1),
            HomeBoundAgentId, "task-bound", t =>
            {
                t.CardId = HomeRunningCardId;
                t.Role = Server.Domain.Enums.AgentTaskRole.Code;
                t.ModelLevel = Server.Domain.Enums.AgentModelLevel.High;
                t.Status = Server.Domain.Enums.AgentTaskStatus.Working;
                t.DispatchedAt = t0.AddMinutes(1);
                t.CostUsd = 0.11m;
                t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
            }));
        await db.SaveChangesAsync();
    }

    private static async Task SeedPipelineScenarioAsync(AppDbContext db, string cwd, DateTime t0)
    {
        db.AgentTaskEvents.RemoveRange(db.AgentTaskEvents.Where(e =>
            e.AgentTaskId == PipelineHolderTaskId
            || e.AgentTaskId == PipelineQueuedTaskId
            || e.AgentTaskId == PipelinePlanTaskId
            || e.AgentTaskId == PipelineBlockedTaskId));
        db.AgentTasks.RemoveRange(db.AgentTasks.Where(t =>
            t.Id == PipelineHolderTaskId
            || t.Id == PipelineQueuedTaskId
            || t.Id == PipelinePlanTaskId
            || t.Id == PipelineBlockedTaskId));
        db.Cards.RemoveRange(db.Cards.Where(c => c.Id == PipelineReadyCardId));
        await db.SaveChangesAsync();

        if (!await db.Agents.AnyAsync(a => a.Id == PipelineHolderAgentId))
            db.Agents.Add(DelegateAgent(PipelineHolderAgentId, "pipe-holder", cwd, Server.Domain.Enums.AgentModelLevel.Medium, t0));
        if (!await db.Agents.AnyAsync(a => a.Id == PipelineQueuedAgentId))
            db.Agents.Add(DelegateAgent(PipelineQueuedAgentId, "pipe-queued", cwd, Server.Domain.Enums.AgentModelLevel.Medium, t0));

        if (!await db.Projects.AnyAsync(p => p.Id == PipelineProjectId))
        {
            db.Projects.Add(new Project
            {
                Id = PipelineProjectId,
                Name = "Pipeline contract",
                GitRepositoryUrl = "https://example.test/pipeline.git",
                LocalRepositoryPath = cwd,
                BaseBranch = "master",
                CreatedAt = t0,
                UpdatedAt = t0,
            });
        }

        if (!await db.Boards.AnyAsync(b => b.Id == PipelineBoardId))
        {
            db.Boards.Add(new Board
            {
                Id = PipelineBoardId,
                ProjectId = PipelineProjectId,
                Name = "Pipeline",
                CreatedAt = t0,
                UpdatedAt = t0,
            });
            db.BoardColumns.Add(new BoardColumn
            {
                Id = Guid.Parse("dddddddd-0000-0000-0000-000000000031"),
                BoardId = PipelineBoardId,
                StateKey = "review",
                Name = "Review",
                ColumnOrder = 0,
                CardStatus = Server.Domain.Enums.CardStatus.Review,
                CreatedAt = t0,
                UpdatedAt = t0,
            });
            db.BoardColumns.Add(new BoardColumn
            {
                Id = Guid.Parse("dddddddd-0000-0000-0000-000000000032"),
                BoardId = PipelineBoardId,
                StateKey = "backlog", Name = "Backlog", ColumnOrder = 1,
                CardStatus = Server.Domain.Enums.CardStatus.Backlog,
                CreatedAt = t0, UpdatedAt = t0,
            });
            await db.SaveChangesAsync();
        }

        var reviewColumnId = await db.BoardColumns
            .Where(c => c.BoardId == PipelineBoardId && c.CardStatus == Server.Domain.Enums.CardStatus.Review)
            .Select(c => c.Id)
            .SingleAsync();
        var backlogColumnId = await db.BoardColumns
            .Where(c => c.BoardId == PipelineBoardId && c.CardStatus == Server.Domain.Enums.CardStatus.Backlog)
            .Select(c => c.Id).SingleAsync();

        db.Cards.Add(new Card
        {
            Id = PipelineReadyCardId,
            BoardId = PipelineBoardId,
            BoardColumnId = reviewColumnId,
            Identifier = "CARD-0031",
            Title = "Project status view",
            Status = Server.Domain.Enums.CardStatus.Review,
            Importance = CardImportance.High,
            CreatedAt = t0.AddDays(-3),
            UpdatedAt = t0.AddDays(-3),
        });
        var rankings = new (CardImportance Importance, CardUrgency Urgency)[]
        {
            (CardImportance.Critical, CardUrgency.Normal),
            (CardImportance.Normal, CardUrgency.Now),
            (CardImportance.Low, CardUrgency.Now),
            (CardImportance.Normal, CardUrgency.Normal),
            (CardImportance.Low, CardUrgency.Normal),
            (CardImportance.Low, CardUrgency.Normal),
            (CardImportance.Low, CardUrgency.Normal),
        };
        for (var i = 0; i < PipelineCandidateCardIds.Length; i++)
        {
            db.Cards.Add(new Card
            {
                Id = PipelineCandidateCardIds[i], BoardId = PipelineBoardId,
                BoardColumnId = backlogColumnId,
                Identifier = $"CARD-{100 + i:0000}", Title = $"Pipeline candidate {i + 1}",
                Status = Server.Domain.Enums.CardStatus.Backlog,
                Importance = rankings[i].Importance, Urgency = rankings[i].Urgency,
                Position = i + 1, CreatedAt = t0.AddDays(-20), UpdatedAt = t0.AddDays(-20),
            });
        }
        await db.SaveChangesAsync();

        db.AgentTasks.AddRange(
            Task(PipelineHolderTaskId, PipelineHolderTaskId, null, 0,
                "in-flight docs pass", cwd, t0.AddMinutes(-20),
                PipelineHolderAgentId, "pipe-holder", t =>
                {
                    t.Role = Server.Domain.Enums.AgentTaskRole.Docs;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Medium;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Working;
                    t.Workspace = Server.Domain.Enums.WorkspaceMode.Shared;
                    t.DispatchedAt = t0.AddMinutes(-20);
                    t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }),
            Task(PipelineQueuedTaskId, PipelineQueuedTaskId, null, 0,
                "queued behind the checkout", cwd, t0.AddMinutes(-10),
                PipelineQueuedAgentId, "pipe-queued", t =>
                {
                    t.Role = Server.Domain.Enums.AgentTaskRole.Docs;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Medium;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Queued;
                    t.Workspace = Server.Domain.Enums.WorkspaceMode.Shared;
                    t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }),
            Task(PipelinePlanTaskId, PipelinePlanTaskId, null, 0,
                "CARD-0031 plan", cwd, t0.AddDays(-3),
                PipelineHolderAgentId, "pipe-holder", t =>
                {
                    t.CardId = PipelineReadyCardId;
                    t.Role = Server.Domain.Enums.AgentTaskRole.Plan;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Frontier;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Succeeded;
                    t.DispatchedAt = t0.AddDays(-3);
                    t.CompletedAt = t0.AddDays(-3).AddHours(2);
                    t.DeliverablePath = "docs/superpowers/plans/2026-09-02-card-0031-project-status-view-plan.md";
                    t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }),
            Task(PipelineBlockedTaskId, PipelineBlockedTaskId, null, 0,
                "blocked deploy", cwd, t0.AddMinutes(-5),
                PipelineQueuedAgentId, "pipe-queued", t =>
                {
                    t.Role = Server.Domain.Enums.AgentTaskRole.Deploy;
                    t.ModelLevel = Server.Domain.Enums.AgentModelLevel.Medium;
                    t.Status = Server.Domain.Enums.AgentTaskStatus.Blocked;
                    t.Workspace = Server.Domain.Enums.WorkspaceMode.Shared;
                    t.CostPricingVersion = Server.Application.Services.DelegationCost.PricingVersion;
                }));
        await db.SaveChangesAsync();
    }

    private static async Task SeedBacklogScenarioAsync(AppDbContext db, DateTime t0)
    {
        var cardIds = new[]
        {
            BacklogDoFirstCardId, BacklogScheduleCardId,
            BacklogSomeday1CardId, BacklogSomeday2CardId, BacklogSomeday3CardId,
            BacklogClearCardId, BacklogGymSomedayCardId,
        };
        db.Cards.RemoveRange(db.Cards.Where(c => cardIds.Contains(c.Id)));
        await db.SaveChangesAsync();

        await EnsureBacklogBoardAsync(
            db, BacklogAntiphonProjectId, BacklogAntiphonBoardId, "Backlog contract", "Antiphon", t0,
            Guid.Parse("eeeeeeee-0000-0000-0000-000000000011"));
        await EnsureBacklogBoardAsync(
            db, BacklogGymProjectId, BacklogGymBoardId, "Gym contract", "Gym Stat", t0,
            Guid.Parse("eeeeeeee-0000-0000-0000-000000000021"));

        var antiphonBacklog = await db.BoardColumns
            .Where(c => c.BoardId == BacklogAntiphonBoardId && c.CardStatus == Server.Domain.Enums.CardStatus.Backlog)
            .Select(c => c.Id)
            .SingleAsync();
        var gymBacklog = await db.BoardColumns
            .Where(c => c.BoardId == BacklogGymBoardId && c.CardStatus == Server.Domain.Enums.CardStatus.Backlog)
            .Select(c => c.Id)
            .SingleAsync();

        db.Cards.AddRange(
            BacklogCard(BacklogDoFirstCardId, BacklogAntiphonBoardId, antiphonBacklog,
                "CARD-0094", "Ship the Do-first incident", CardImportance.High, CardUrgency.Now,
                dueAt: null, at: t0.AddDays(-2), token: Guid.Parse("eeeeeeee-0000-0000-0000-000000000301"),
                urgentSince: t0.AddDays(-2)),
            BacklogCard(BacklogScheduleCardId, BacklogAntiphonBoardId, antiphonBacklog,
                "CARD-0095", "Schedule the importance axes follow-up", CardImportance.High, CardUrgency.Normal,
                dueAt: null, at: t0.AddDays(-8), token: Guid.Parse("eeeeeeee-0000-0000-0000-000000000302")),
            BacklogCard(BacklogSomeday1CardId, BacklogAntiphonBoardId, antiphonBacklog,
                "CARD-0096", "Someday: tidy the screenshot README", CardImportance.Normal, CardUrgency.Normal,
                dueAt: null, at: t0.AddDays(-20), token: Guid.Parse("eeeeeeee-0000-0000-0000-000000000303")),
            BacklogCard(BacklogSomeday2CardId, BacklogAntiphonBoardId, antiphonBacklog,
                "CARD-0097", "Someday: a third-board filter", CardImportance.Normal, CardUrgency.Normal,
                dueAt: null, at: t0.AddDays(-30), token: Guid.Parse("eeeeeeee-0000-0000-0000-000000000304")),
            BacklogCard(BacklogSomeday3CardId, BacklogAntiphonBoardId, antiphonBacklog,
                "CARD-0098", "Someday: virtualise a huge box", CardImportance.Normal, CardUrgency.Normal,
                dueAt: null, at: t0.AddDays(-40), token: Guid.Parse("eeeeeeee-0000-0000-0000-000000000305")),
            BacklogCard(BacklogClearCardId, BacklogGymBoardId, gymBacklog,
                "CARD-0007", "Clear the gym due date", CardImportance.Low, CardUrgency.Normal,
                dueAt: t0.AddDays(10), at: t0.AddDays(-5), token: Guid.Parse("eeeeeeee-0000-0000-0000-000000000306")),
            BacklogCard(BacklogGymSomedayCardId, BacklogGymBoardId, gymBacklog,
                "CARD-0008", "Someday: gym labels", CardImportance.Normal, CardUrgency.Normal,
                dueAt: null, at: t0.AddDays(-12), token: Guid.Parse("eeeeeeee-0000-0000-0000-000000000307")));
        await db.SaveChangesAsync();
    }

    private static async Task EnsureBacklogBoardAsync(
        AppDbContext db, Guid projectId, Guid boardId, string projectName, string boardName, DateTime t0, Guid backlogColumnId)
    {
        if (!await db.Projects.AnyAsync(p => p.Id == projectId))
        {
            db.Projects.Add(new Project
            {
                Id = projectId,
                Name = projectName,
                GitRepositoryUrl = $"https://example.test/{boardName.Replace(" ", "-").ToLowerInvariant()}.git",
                LocalRepositoryPath = $@"C:\src\{boardName.Replace(" ", "-").ToLowerInvariant()}",
                BaseBranch = "master",
                CreatedAt = t0,
                UpdatedAt = t0,
            });
        }

        if (await db.Boards.AnyAsync(b => b.Id == boardId))
            return;

        db.Boards.Add(new Board
        {
            Id = boardId,
            ProjectId = projectId,
            Name = boardName,
            CreatedAt = t0,
            UpdatedAt = t0,
        });
        var n = backlogColumnId.ToByteArray();
        Guid Offset(byte delta)
        {
            var copy = (byte[])n.Clone();
            copy[15] = (byte)(n[15] + delta);
            return new Guid(copy);
        }
        var columns = new (Guid Id, string Key, string Name, Server.Domain.Enums.CardStatus Status, bool Active, bool Terminal)[]
        {
            (backlogColumnId, "backlog", "Backlog", Server.Domain.Enums.CardStatus.Backlog, false, false),
            (Offset(1), "in-progress", "In Progress", Server.Domain.Enums.CardStatus.InProgress, true, false),
            (Offset(2), "review", "Review", Server.Domain.Enums.CardStatus.Review, false, false),
            (Offset(3), "needs-decision", "Needs decision", Server.Domain.Enums.CardStatus.NeedsDecision, false, false),
            (Offset(4), "done", "Done", Server.Domain.Enums.CardStatus.Done, false, true),
            (Offset(5), "canceled", "Canceled", Server.Domain.Enums.CardStatus.Canceled, false, true),
        };
        for (var i = 0; i < columns.Length; i++)
        {
            var col = columns[i];
            db.BoardColumns.Add(new BoardColumn
            {
                Id = col.Id,
                BoardId = boardId,
                StateKey = col.Key,
                Name = col.Name,
                ColumnOrder = i,
                CardStatus = col.Status,
                IsActive = col.Active,
                IsTerminal = col.Terminal,
                CreatedAt = t0,
                UpdatedAt = t0,
            });
        }
        await db.SaveChangesAsync();
    }

    private static Card BacklogCard(
        Guid id, Guid boardId, Guid columnId, string identifier, string title,
        CardImportance importance, CardUrgency urgency, DateTime? dueAt, DateTime at, Guid token,
        DateTime? urgentSince = null) =>
        new()
        {
            Id = id,
            BoardId = boardId,
            BoardColumnId = columnId,
            Identifier = identifier,
            Title = title,
            Status = Server.Domain.Enums.CardStatus.Backlog,
            Importance = importance,
            ImportanceProvenance = CardImportanceProvenance.Human,
            Urgency = urgency,
            DueAt = dueAt,
            UrgentSince = urgentSince,
            ConcurrencyToken = token,
            CreatedAt = at,
            UpdatedAt = at,
        };

    private static Card HomeCard(
        Guid id, string identifier, string title, Server.Domain.Enums.CardStatus status,
        IReadOnlyDictionary<Server.Domain.Enums.CardStatus, BoardColumn> columns, DateTime at,
        DateTime? startedAt = null) =>
        new()
        {
            Id = id,
            BoardId = HomeBoardId,
            BoardColumnId = columns[status].Id,
            Identifier = identifier,
            Title = title,
            Status = status,
            Importance = CardImportance.High,
            CreatedAt = at,
            UpdatedAt = at,
            StartedAt = startedAt,
        };

    private static Agent DelegateAgent(
        Guid id, string name, string cwd, Server.Domain.Enums.AgentModelLevel level, DateTime at) =>
        new()
        {
            Id = id,
            Name = name,
            Slug = name,
            WorkingDirectory = cwd,
            Details = "Ephemeral delegate.",
            Status = Server.Domain.Enums.AgentStatus.Running,
            ModelLevel = level,
            AlwaysOn = false,
            RemoteControlEnabled = false,
            CreatedAt = at,
            UpdatedAt = at,
        };

    private static AgentTask Task(
        Guid id, Guid rootId, Guid? parentId, int depth, string title, string cwd, DateTime createdAt,
        Guid agentId, string agentName, Action<AgentTask> configure)
    {
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = rootId,
            ParentTaskId = parentId,
            Depth = depth,
            Title = title,
            Goal = title + ".",
            WorkingDirectory = cwd,
            RepoPath = cwd,
            AgentId = agentId,
            // Snapshotted at dispatch in production; the projection reads THIS, not a join — the
            // ephemeral agent row is deleted when a task settles.
            AgentName = agentName,
            Ephemeral = true,
            CreatedAt = createdAt,
            MaxAttempts = 2,
        };
        configure(task);
        return task;
    }

    private static AgentTaskEvent Event(
        Guid taskId, Server.Domain.Enums.AgentTaskEventType type, string detail, DateTime at,
        Server.Domain.Enums.AgentModelLevel? level) =>
        new() { Id = Guid.NewGuid(), AgentTaskId = taskId, Type = type, Detail = detail, At = at, ModelLevel = level };

    private static TranscriptEntry Entry(
        Guid sessionId, long sequence, string kind, DateTime timestamp, Action<TranscriptEntry> configure)
    {
        var entry = new TranscriptEntry
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Sequence = sequence,
            Kind = kind,
            Uuid = $"line-{sequence:D2}",
            Timestamp = timestamp,
            CreatedAt = timestamp,
        };
        configure(entry);
        return entry;
    }

    private static void Usage(TranscriptEntry e, string apiCallId, int input, int output, int cacheRead, int cacheCreate)
    {
        e.ApiCallId = apiCallId;
        e.InputTokens = input;
        e.OutputTokens = output;
        e.CacheReadTokens = cacheRead;
        e.CacheCreationTokens = cacheCreate;
    }

    // ---- snapshot machinery ----

    /// <summary>
    /// Fleet-global <c>GET /api/home/tasks</c> is otherwise polluted by whatever else SharedApp
    /// has written. Keep the scenario's own ids so the fixture is what Storybook seeds, and
    /// stamp a fixed generatedAt — that clock is not part of the contract.
    /// </summary>
    private static async Task SnapshotHomeTasksAsync(AntiphonAppFixture app, IReadOnlySet<Guid> keepIds)
    {
        var response = await app.HttpClient.GetAsync("/api/home/tasks");
        response.EnsureSuccessStatusCode();
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        node["generatedAt"] = "2026-02-03T09:00:00Z";
        var items = node["items"]!.AsArray();
        var kept = items
            .Where(item => keepIds.Contains(Guid.Parse(item!["id"]!.GetValue<string>())))
            .ToList();
        items.Clear();
        foreach (var item in kept)
            items.Add(item);

        var fixtureName = "home-tasks.json";
        var pretty = PrettyPrint(node.ToJsonString());
        var fixturePath = Path.Combine(FixturesDir(), fixtureName);
        if (!File.Exists(fixturePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fixturePath)!);
            await File.WriteAllTextAsync(fixturePath, pretty);
            Console.WriteLine($"CAPTURED contract fixture {fixtureName}");
            return;
        }

        var existing = await File.ReadAllTextAsync(fixturePath);
        Normalize(existing).ShouldBe(
            Normalize(pretty),
            $"Backend contract for /api/home/tasks drifted from {fixtureName}. If the change is intentional, "
            + "verify the frontend stories against the new shape, delete the fixture, and re-run to re-capture.");
    }

    /// <summary>
    /// CARD-0094 S3. Keep the scenario's own Backlog rows so Storybook seeds a four-cell fixture
    /// rather than the live fleet.
    /// </summary>
    private static async Task SnapshotCardsBacklogAsync(AntiphonAppFixture app, IReadOnlySet<Guid> keepIds)
    {
        var response = await app.HttpClient.GetAsync("/api/cards?status=Backlog");
        response.EnsureSuccessStatusCode();
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var cards = node["cards"]!.AsArray();
        var kept = cards
            .Where(item => keepIds.Contains(Guid.Parse(item!["id"]!.GetValue<string>())))
            .ToList();
        cards.Clear();
        foreach (var item in kept)
            cards.Add(item);
        node["truncated"] = false;

        var fixtureName = "cards-backlog.json";
        var pretty = PrettyPrint(node.ToJsonString());
        var fixturePath = Path.Combine(FixturesDir(), fixtureName);
        if (!File.Exists(fixturePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fixturePath)!);
            await File.WriteAllTextAsync(fixturePath, pretty);
            Console.WriteLine($"CAPTURED contract fixture {fixtureName}");
            return;
        }

        var existing = await File.ReadAllTextAsync(fixturePath);
        Normalize(existing).ShouldBe(
            Normalize(pretty),
            $"Backend contract for /api/cards?status=Backlog drifted from {fixtureName}. If the change is intentional, "
            + "verify the frontend stories against the new shape, delete the fixture, and re-run to re-capture.");
    }

    /// <summary>
    /// The Backlog section names boards from <c>GET /api/boards</c>; keep only the two boards the
    /// cards fixture spans so Storybook can seed <c>boardKeys.all</c> from a contract file.
    /// </summary>
    private static async Task SnapshotBoardsBacklogAsync(AntiphonAppFixture app, IReadOnlySet<Guid> keepIds)
    {
        var response = await app.HttpClient.GetAsync("/api/boards");
        response.EnsureSuccessStatusCode();
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var boards = node.AsArray();
        var kept = boards
            .Where(item => keepIds.Contains(Guid.Parse(item!["id"]!.GetValue<string>())))
            .ToList();
        boards.Clear();
        foreach (var item in kept)
            boards.Add(item);

        var fixtureName = "boards-backlog.json";
        var pretty = PrettyPrint(node.ToJsonString());
        var fixturePath = Path.Combine(FixturesDir(), fixtureName);
        if (!File.Exists(fixturePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fixturePath)!);
            await File.WriteAllTextAsync(fixturePath, pretty);
            Console.WriteLine($"CAPTURED contract fixture {fixtureName}");
            return;
        }

        var existing = await File.ReadAllTextAsync(fixturePath);
        Normalize(existing).ShouldBe(
            Normalize(pretty),
            $"Backend contract for /api/boards (backlog story seed) drifted from {fixtureName}. If the change is intentional, "
            + "verify the frontend stories against the new shape, delete the fixture, and re-run to re-capture.");
    }

    /// <summary>
    /// CARD-0031 S3. Fleet-global <c>GET /api/agent-tasks/pipeline</c> is otherwise polluted by
    /// whatever else SharedApp has written. Keep the scenario's own task/card ids, stamp a fixed
    /// asOf, and rewrite the cap counters from the kept in-flight rows so the fixture is the
    /// contract Storybook seeds rather than the live fleet.
    /// </summary>
    private static async Task SnapshotPipelineAsync(
        AntiphonAppFixture app, IReadOnlySet<Guid> keepTaskIds, IReadOnlySet<Guid> keepCardIds)
    {
        var response = await app.HttpClient.GetAsync("/api/agent-tasks/pipeline");
        response.EnsureSuccessStatusCode();
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var backlog = node["investigateBacklog"]!;
        backlog["total"]!.GetValue<int>().ShouldBe(7);
        backlog["items"]!.AsArray().Count.ShouldBe(5);
        FilterPipelineRows(backlog["items"]!.AsArray(), keepCardIds, idKey: "cardId");
        backlog["items"]!.AsArray().Count.ShouldBe(5);
        node["asOf"] = "2026-02-03T09:00:00Z";

        var keptInFlight = 0;
        foreach (var stage in node["stages"]!.AsArray())
        {
            keptInFlight += FilterPipelineRows(stage!["inFlight"]!.AsArray(), keepTaskIds, idKey: "taskId");
            FilterPipelineRows(stage["queued"]!.AsArray(), keepTaskIds, idKey: "taskId");
            FilterPipelineRows(stage["blocked"]!.AsArray(), keepTaskIds, idKey: "taskId");
            FilterReadyRows(stage["ready"]!.AsArray(), keepCardIds, keepTaskIds);
            var remaining = stage["inFlight"]!.AsArray().Count;
            stage["inFlightCount"] = remaining;
            var recommended = stage["recommendedInFlight"];
            stage["atOrAboveRecommendation"] =
                recommended is JsonValue rec
                && rec.TryGetValue<int>(out var limit)
                && remaining >= limit;
        }

        node["inFlightAgainstCap"] = keptInFlight;

        // Only observation clocks vary. Keep their wire names/types and all projected values.
        foreach (var runner in node["runners"]!.AsArray())
        {
            foreach (var field in new[] { "platformObservedAt", "capacityObservedAt", "codexCliVersionCheckedAtUtc" })
            {
                DateTimeOffset.TryParse(runner![field]!.GetValue<string>(), out _)
                    .ShouldBeTrue($"{field} must remain a timestamp");
                runner[field] = "2026-02-03T09:00:00Z";
            }
        }

        var fixtureName = "pipeline.json";
        var pretty = PrettyPrint(node.ToJsonString());
        await File.WriteAllTextAsync(Path.Combine(app.DiagnosticsDirectory!, "pipeline.actual.json"), pretty);
        var fixturePath = Path.Combine(FixturesDir(), fixtureName);
        if (!File.Exists(fixturePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fixturePath)!);
            await File.WriteAllTextAsync(fixturePath, pretty);
            Console.WriteLine($"CAPTURED contract fixture {fixtureName}");
            return;
        }

        var existing = await File.ReadAllTextAsync(fixturePath);
        Normalize(existing).ShouldBe(
            Normalize(pretty),
            $"Backend contract for /api/agent-tasks/pipeline drifted from {fixtureName}. If the change is intentional, "
            + "verify the frontend stories against the new shape, delete the fixture, and re-run to re-capture.");
    }

    private static int FilterPipelineRows(JsonArray rows, IReadOnlySet<Guid> keepIds, string idKey)
    {
        var kept = rows
            .Where(row => keepIds.Contains(Guid.Parse(row![idKey]!.GetValue<string>())))
            .ToList();
        rows.Clear();
        foreach (var row in kept)
            rows.Add(row);
        return kept.Count;
    }

    private static void FilterReadyRows(
        JsonArray rows, IReadOnlySet<Guid> keepCardIds, IReadOnlySet<Guid> keepTaskIds)
    {
        var kept = rows
            .Where(row =>
            {
                var cardId = Guid.Parse(row!["card"]!["id"]!.GetValue<string>());
                var planId = Guid.Parse(row["sourcePlanTaskId"]!.GetValue<string>());
                return keepCardIds.Contains(cardId) || keepTaskIds.Contains(planId);
            })
            .ToList();
        rows.Clear();
        foreach (var row in kept)
            rows.Add(row);
    }

    private static async Task SnapshotAsync(
        AntiphonAppFixture app, string url, string fixtureName, string? workspace,
        bool scrubTimestamps = true, bool scrubGuids = true)
    {
        var response = await app.HttpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsStringAsync();
        var scrubbed = Scrub(raw, workspace, scrubTimestamps, scrubGuids);

        var fixturePath = Path.Combine(FixturesDir(), fixtureName);
        if (!File.Exists(fixturePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fixturePath)!);
            await File.WriteAllTextAsync(fixturePath, scrubbed);
            Console.WriteLine($"CAPTURED contract fixture {fixtureName}");
            return;
        }

        var existing = await File.ReadAllTextAsync(fixturePath);
        Normalize(existing).ShouldBe(
            Normalize(scrubbed),
            $"Backend contract for {url} drifted from {fixtureName}. If the change is intentional, "
            + "verify the frontend stories against the new shape, delete the fixture, and re-run to re-capture.");
    }

    /// <summary>
    /// Strip run-specific values so snapshots are stable: GUIDs → sequential placeholders (order of
    /// first appearance), timestamps → a fixed instant, the temp workspace root → a token. File
    /// hashes/sizes stay REAL — the scenario content is deterministic, so they are too. A scenario
    /// that fixes its own ids/paths up front opts out of the corresponding pass.
    /// </summary>
    private static string Scrub(
        string json, string? workspace, bool scrubTimestamps = true, bool scrubGuids = true)
    {
        var guidMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var scrubbed = scrubGuids
            ? Regex.Replace(
                json,
                "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
                m =>
                {
                    if (!guidMap.TryGetValue(m.Value, out var placeholder))
                    {
                        placeholder = $"00000000-0000-0000-0000-{guidMap.Count + 1:D12}";
                        guidMap[m.Value] = placeholder;
                    }
                    return placeholder;
                })
            : json;
        if (scrubTimestamps)
            scrubbed = Regex.Replace(
                scrubbed,
                @"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?",
                "2026-01-01T00:00:00Z");
        if (workspace is not null)
        {
            scrubbed = scrubbed
                // Double-encoded first: toolInput is a JSON string CONTAINING JSON, so paths inside
                // it carry twice-escaped backslashes.
                .Replace(JsonEncode(JsonEncode(workspace)), "<workspace>")
                .Replace(JsonEncode(workspace), "<workspace>")
                .Replace(workspace.Replace('\\', '/'), "<workspace>");
        }
        // The agent name embeds a GUID fragment for uniqueness in the shared DB.
        scrubbed = Regex.Replace(scrubbed, "Contract Agent [0-9a-fA-F]+", "Contract Agent");
        return PrettyPrint(scrubbed);
    }

    private static string JsonEncode(string s) =>
        JsonSerializer.Serialize(s)[1..^1]; // escaped form without surrounding quotes

    private static string PrettyPrint(string json) =>
        JsonSerializer.Serialize(
            JsonSerializer.Deserialize<JsonElement>(json),
            new JsonSerializerOptions { WriteIndented = true });

    private static string Normalize(string json) => PrettyPrint(json).ReplaceLineEndings("\n").Trim();

    private static string FixturesDir()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "Antiphon.sln")) || Directory.Exists(Path.Combine(dir, ".git")))
                return Path.Combine(dir, "client", "src", "test", "fixtures", "contract");
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Repo root not found from " + AppContext.BaseDirectory);
    }

    /// <summary>
    /// Joins a seed path the way <see cref="Path.Combine(string, string)"/> does on Windows, on
    /// every host: one backslash between a root without a trailing separator and the relative
    /// name. A seeded tool input then serialises (and double-encodes) the same on Linux as on
    /// the Windows host that captured the fixture, instead of taking the host separator.
    /// </summary>
    private static string WindowsSeedPath(string root, string relative) =>
        root.TrimEnd('\\', '/') + '\\' + relative;

    private static async Task<bool> GitAsync(string dir, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git", WorkingDirectory = dir,
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return false;
            await p.WaitForExitAsync();
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
