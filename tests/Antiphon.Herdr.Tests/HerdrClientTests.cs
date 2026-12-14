using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

public class HerdrClientTests
{
    [Test]
    public async Task Ping_uses_one_ndjson_request_and_validates_the_protocol()
    {
        await using var pipeName = new FakeHerdrEndpoint();
        var server = ServeOnceAsync(pipeName, async (request, writer, ct) =>
        {
            request.GetProperty("method").GetString().ShouldBe("ping");
            request.GetProperty("params").ValueKind.ShouldBe(JsonValueKind.Object);
            await WriteLineAsync(writer,
                $"{{\"id\":\"{request.GetProperty("id").GetString()}\",\"result\":{{\"type\":\"pong\",\"version\":\"0.8.2\",\"protocol\":20}}}}",
                ct);
        });

        var client = ClientFor(pipeName);
        var info = await client.ConnectAndValidateAsync(CancellationToken.None);

        using var owner = System.Diagnostics.Process.GetCurrentProcess();
        info.ShouldBe(new HerdrServerInfo("0.8.2", 20, $"{owner.Id}:{owner.StartTime.ToUniversalTime().Ticks}"));
        await server;
    }

    [Test]
    public async Task Request_returns_the_result_and_surfaces_a_herdr_error()
    {
        await using var pipeName = new FakeHerdrEndpoint();
        var server = ServeOnceAsync(pipeName, async (request, writer, ct) =>
        {
            request.GetProperty("method").GetString().ShouldBe("pane.send_text");
            request.GetProperty("params").GetProperty("text").GetString().ShouldBe("hello\nworld");
            await WriteLineAsync(writer,
                $"{{\"id\":\"{request.GetProperty("id").GetString()}\",\"result\":{{\"type\":\"ok\"}}}}", ct);
        });

        var result = await ClientFor(pipeName).SendRequestAsync(
            "pane.send_text", new { pane_id = "w1:p1", text = "hello\nworld" }, CancellationToken.None);

        result.GetProperty("type").GetString().ShouldBe("ok");
        await server;
    }

    [Test]
    public async Task A_protocol_below_the_minimum_is_a_loud_failure()
    {
        await using var pipeName = new FakeHerdrEndpoint();
        var server = ServeOnceAsync(pipeName, (request, writer, ct) => WritePongAsync(writer, request, "0.8.0", 19, ct));

        var ex = await Should.ThrowAsync<HerdrProtocolMismatchException>(
            () => ClientFor(pipeName).ConnectAndValidateAsync(CancellationToken.None));
        ex.Message.ShouldContain("requires protocol 20 or newer, but Herdr 0.8.0 reports 19");
        await server;
    }

    [Test]
    public async Task Protocols_20_to_22_are_verified_and_a_newer_one_is_tried_with_warnings_unless_the_flag_is_false()
    {
        // GitHub #263: 20 (herdr 0.8.2) to 22 (every 0.9.x) is the verified range; nothing is logged for it.
        var logs = new List<string>();
        foreach (var profile in new[] { FakeHerdrProfile.V082, FakeHerdrProfile.V095 })
        {
            await using var verified = new FakeHerdrServer { Profile = profile };
            verified.Start();
            await verified.WaitUntilListeningAsync();
            var info = await ClientFor(verified.EndpointPath, logs: logs).ConnectAndValidateAsync(CancellationToken.None);
            (info.Protocol, info.Unverified).ShouldBe((profile.Protocol, false));
        }

        logs.ShouldBeEmpty("a verified protocol logs nothing");
        HerdrProtocols.IsVerified(21).ShouldBeTrue("21 never shipped, but it is inside the range");

        // A newer protocol: tried with a warning on every connect while AllowUnverifiedProtocol is true (the default).
        await using var newer = new FakeHerdrServer { Profile = Newer };
        newer.Start();
        await newer.WaitUntilListeningAsync();
        var tried = ClientFor(newer.EndpointPath, logs: logs);
        var newerInfo = await tried.ConnectAndValidateAsync(CancellationToken.None);
        await tried.ConnectAndValidateAsync(CancellationToken.None);
        (newerInfo.Version, newerInfo.Protocol, newerInfo.Unverified).ShouldBe(("0.10.0", 23, true));
        logs.Count.ShouldBe(2);
        logs.ShouldAllBe(l => l.StartsWith("[Warning] Herdr 0.10.0 reports protocol 23, outside the range the herdr contract suite has passed against (20-22)")
            && l.Contains("AllowUnverifiedProtocol is true"));

        // False refuses it, and the refusal names the flag.
        var message = (await Should.ThrowAsync<HerdrProtocolMismatchException>(
            () => ClientFor(newer.EndpointPath, allowUnverified: false).ConnectAndValidateAsync(CancellationToken.None))).Message;
        message.ShouldContain("Herdr 0.10.0 reports protocol 23, outside the range this runner is verified against (20-22)");
        message.ShouldContain("set SessionRunner:Herdr:AllowUnverifiedProtocol to true to try it, with warnings");
    }

    [Test]
    public async Task The_unverified_protocol_flag_is_read_live_on_every_connect()
    {
        await using var newer = new FakeHerdrServer { Profile = Newer };
        newer.Start();
        await newer.WaitUntilListeningAsync();
        var monitor = new LiveSettings(Settings(newer.EndpointPath, allowUnverified: true));
        var client = new HerdrClient(monitor);

        (await client.ConnectAndValidateAsync(CancellationToken.None)).Unverified.ShouldBeTrue();
        monitor.CurrentValue = Settings(newer.EndpointPath, allowUnverified: false);
        await Should.ThrowAsync<HerdrProtocolMismatchException>(() => client.ConnectAndValidateAsync(CancellationToken.None));
        monitor.CurrentValue = Settings(newer.EndpointPath, allowUnverified: true);
        (await client.ConnectAndValidateAsync(CancellationToken.None)).Protocol.ShouldBe(23, "no restart: the next connect reads the new value");
    }

    [Test]
    public async Task An_older_protocol_names_the_floor_to_lower_and_is_then_tried_with_warnings()
    {
        await using var old = new FakeHerdrEndpoint();
        var server = ServeOnceAsync(old, (request, writer, ct) => WritePongAsync(writer, request, "0.8.0", 19, ct));
        (await Should.ThrowAsync<HerdrProtocolMismatchException>(() => ClientFor(old).ConnectAndValidateAsync(CancellationToken.None)))
            .Message.ShouldContain("lower SessionRunner:Herdr:MinProtocol to 19 to try it (with warnings while SessionRunner:Herdr:AllowUnverifiedProtocol is true)");
        await server;

        await using var lowered = new FakeHerdrEndpoint();
        server = ServeOnceAsync(lowered, (request, writer, ct) => WritePongAsync(writer, request, "0.8.0", 19, ct));
        var client = ClientFor(lowered.Path);
        client.Settings.MinProtocol = 19;
        (await client.ConnectAndValidateAsync(CancellationToken.None)).Unverified.ShouldBeTrue();
        await server;
    }

    [Test]
    public async Task A_short_process_list_from_an_unverified_herdr_the_census_cannot_check_is_logged_once_per_pane()
    {
        await using var fake = new FakeHerdrServer { Profile = Newer };
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var logs = new List<string>();
        var client = ClientFor(fake.EndpointPath, logs: logs);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.ConnectAndValidateAsync(cts.Token);
        var workspace = await client.WorkspaceCreateAsync(Path.GetTempPath(), env: null, "issue263-warn", cts.Token);
        var shellOnly = await client.TabCreateAsync(workspace.WorkspaceId, Path.GetTempPath(), env: null, "shell-only", cts.Token);
        var listed = await client.TabCreateAsync(workspace.WorkspaceId, Path.GetTempPath(), env: null, "two-listed", cts.Token);
        // The fake's shell pids are not children of the herdr process (this test), so the census cannot vouch for them.
        fake.SetPaneProcessInfo(shellOnly.InitialPaneId, 4242, (4242, "pwsh.exe"));
        fake.SetPaneProcessInfo(listed.InitialPaneId, 5252, (5252, "pwsh.exe"), (5253, "dotnet.exe"));
        logs.Clear();

        await client.PaneProcessInfoAsync(shellOnly.InitialPaneId, cts.Token);
        await client.PaneProcessInfoAsync(shellOnly.InitialPaneId, cts.Token);
        await client.PaneProcessInfoAsync(listed.InitialPaneId, cts.Token);

        var warning = logs.ShouldHaveSingleItem("once per pane, and none for a list of two");
        warning.ShouldStartWith("[Warning] Herdr 0.10.0 (unverified protocol 23) lists 1 foreground process(es) for pane " + shellOnly.InitialPaneId);
        warning.ShouldContain("may judge a busy pane idle");

        await using var verified = new FakeHerdrServer { Profile = FakeHerdrProfile.V095 };
        verified.Start();
        await verified.WaitUntilListeningAsync();
        var verifiedLogs = new List<string>();
        var onVerified = ClientFor(verified.EndpointPath, logs: verifiedLogs);
        await onVerified.ConnectAndValidateAsync(cts.Token);
        var pane = (await onVerified.WorkspaceCreateAsync(Path.GetTempPath(), env: null, "issue263-verified", cts.Token)).RootPane.PaneId;
        verified.SetPaneProcessInfo(pane, 4242, (4242, "pwsh.exe"));
        await onVerified.PaneProcessInfoAsync(pane, cts.Token);
        verifiedLogs.ShouldBeEmpty("a verified protocol is not warned about");
    }

    [Test]
    public async Task Herdr_09_is_verified_and_its_ping_capabilities_are_kept()
    {
        await using var fake = new FakeHerdrServer { Profile = FakeHerdrProfile.V095 };
        fake.Start();
        await fake.WaitUntilListeningAsync();

        var info = await ClientFor(fake.EndpointPath, allowUnverified: false).ConnectAndValidateAsync(CancellationToken.None);

        (info.Version, info.Protocol, info.Unverified).ShouldBe(("0.9.5", 22, false));
        info.Capabilities.ShouldBe(new HerdrServerCapabilities(LiveHandoff: true, DetachedServerDaemon: true, EndpointProtocolGeneration: 1,
            SurfaceInterest: true, HealthCheck: true, SshAgentRegistration: true));
    }

    [Test]
    public async Task Herdr_09_subscriptions_start_live_run_the_snapshot_hook_after_the_ack_and_end_on_events_lost()
    {
        await using var fake = new FakeHerdrServer { Profile = FakeHerdrProfile.V095 };
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var client = ClientFor(fake.EndpointPath);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workspace = await client.WorkspaceCreateAsync(Path.GetTempPath(), env: null, "issue250", cts.Token);
        var before = await client.TabCreateAsync(workspace.WorkspaceId, Path.GetTempPath(), env: null, "closed-before", cts.Token);
        var during = await client.TabCreateAsync(workspace.WorkspaceId, Path.GetTempPath(), env: null, "closed-during", cts.Token);
        await client.PaneCloseAsync(before.InitialPaneId, cts.Token);

        var events = new List<HerdrEvent>();
        var hookRan = false;
        var lost = await Should.ThrowAsync<HerdrApiException>(async () =>
        {
            await foreach (var item in client.SubscribeEventsAsync([new HerdrSubscription(HerdrEventTypes.PaneClosedSubscribe)], cts.Token,
                               async ct =>
                               {
                                   // The snapshot hook runs once herdr acknowledged: a change made here arrives as a live event.
                                   hookRan = true;
                                   await client.PaneCloseAsync(during.InitialPaneId, ct);
                               }))
            {
                events.Add(item);
                fake.EndSubscriptionWithEventsLost();
            }
        });

        hookRan.ShouldBeTrue();
        lost.Code.ShouldBe("events_lost");
        events.ShouldHaveSingleItem().Data.GetProperty("pane_id").GetString().ShouldBe(during.InitialPaneId,
            "herdr 0.9 does not replay the pane closed before the subscription");
    }

    [Test]
    public async Task Missing_pipe_is_a_loud_backend_unavailable_failure()
    {
        var client = new HerdrClient(new HerdrSettings
        {
            Enabled = true,
            Session = $"missing-{Guid.NewGuid():N}",
            ConnectTimeoutMs = 50
        });

        var error = await Should.ThrowAsync<HerdrBackendUnavailableException>(
            () => client.ConnectAndValidateAsync(CancellationToken.None));

        error.Message.ShouldContain("Herdr is unavailable");
    }

    [Test]
    public async Task Optional_backend_defaults_off_and_never_silently_falls_back()
    {
        var error = await Should.ThrowAsync<HerdrBackendUnavailableException>(
            () => new HerdrClient(new HerdrSettings()).ConnectAndValidateAsync(CancellationToken.None));

        error.Message.ShouldContain("disabled");
    }

    [Test]
    public async Task Event_subscription_consumes_the_acknowledgement_then_yields_push_events()
    {
        await using var pipeName = new FakeHerdrEndpoint();
        var server = ServePingThenSubscriptionAsync(pipeName);
        var client = ClientFor(pipeName);
        var events = new List<HerdrEvent>();

        // The fake deliberately closes after two frames. A production disconnect is loud (the
        // unavailable exception below), while this still proves the initial ack is not mistaken
        // for an event and both NDJSON push frames are parsed before the close.
        await Should.ThrowAsync<HerdrBackendUnavailableException>(async () =>
        {
            await foreach (var item in client.SubscribeEventsAsync(
                               [new HerdrSubscription("pane.agent_status_changed")],
                               CancellationToken.None))
            {
                events.Add(item);
            }
        });

        events.Count.ShouldBe(2);
        events[0].Name.ShouldBe("pane.agent_status_changed");
        events[0].Data.GetProperty("agent_status").GetString().ShouldBe("working");
        events[1].Data.GetProperty("agent_status").GetString().ShouldBe("idle");
        await server;
    }

    [Test]
    public async Task Typed_wrappers_round_trip_workspace_tab_pane_and_agent_against_fake_state()
    {
        await using var fake = new FakeHerdrServer();
        fake.Start();
        var client = ClientFor(fake.EndpointPath);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await fake.WaitUntilListeningAsync(cts.Token);
        var empty = await client.WorkspaceListAsync(cts.Token);
        empty.ShouldBeEmpty();

        await fake.WaitUntilListeningAsync(cts.Token);
        var createEnv = new Dictionary<string, string> { ["ANTIPHON_LAUNCH_SECRET"] = "tok-ws" };
        var created = await client.WorkspaceCreateAsync(@"C:\src\Antiphon", createEnv, "probe-ws", cts.Token);
        // P1: workspace.create returns workspace, tab, and root_pane
        created.WorkspaceId.ShouldBe("w1");
        created.Workspace.Label.ShouldBe("probe-ws");
        created.Tab.TabId.ShouldBe("w1:t1");
        created.RootPane.PaneId.ShouldBe("w1:p1");
        created.RootPane.Cwd.ShouldBe(@"C:\src\Antiphon");
        fake.Workspaces[0].Tabs[0].Panes[0].Env!["ANTIPHON_LAUNCH_SECRET"].ShouldBe("tok-ws");
        var createReq = fake.Requests.Last(r => r.GetProperty("method").GetString() == "workspace.create");
        createReq.GetProperty("params").GetProperty("cwd").GetString().ShouldBe(@"C:\src\Antiphon");
        createReq.GetProperty("params").GetProperty("env").GetProperty("ANTIPHON_LAUNCH_SECRET")
            .GetString().ShouldBe("tok-ws");

        await fake.WaitUntilListeningAsync(cts.Token);
        await client.TabRenameAsync(created.Tab.TabId, "Agent-A", cts.Token);
        fake.Workspaces[0].Tabs[0].Label.ShouldBe("Agent-A");
        var tabRename = fake.Requests.Last(r => r.GetProperty("method").GetString() == "tab.rename");
        tabRename.GetProperty("params").GetProperty("tab_id").GetString().ShouldBe(created.Tab.TabId);
        tabRename.GetProperty("params").GetProperty("label").GetString().ShouldBe("Agent-A");

        await fake.WaitUntilListeningAsync(cts.Token);
        await client.WorkspaceReportMetadataAsync(
            created.WorkspaceId,
            new Dictionary<string, string?> { ["antiphon-ws"] = "project:test" },
            cts.Token);
        // P5: omit ttl — fake accepts tokens without ttl_ms
        fake.Workspaces[0].Tokens["antiphon-ws"].ShouldBe("project:test");
        var reportReq = fake.Requests.Last(r => r.GetProperty("method").GetString() == "workspace.report_metadata");
        reportReq.GetProperty("params").GetProperty("source").GetString().ShouldBe(HerdrSources.Antiphon);
        reportReq.GetProperty("params").TryGetProperty("ttl_ms", out _).ShouldBeFalse();

        await fake.WaitUntilListeningAsync(cts.Token);
        var listed = await client.WorkspaceListAsync(cts.Token);
        listed.Count.ShouldBe(1);
        listed[0].WorkspaceId.ShouldBe("w1");
        listed[0].Tokens!["antiphon-ws"].ShouldBe("project:test");

        await fake.WaitUntilListeningAsync(cts.Token);
        var tab = await client.TabCreateAsync(
            created.WorkspaceId,
            @"C:\src\worktree",
            new Dictionary<string, string> { ["ANTIPHON_TASK_TOKEN"] = "tok-1" },
            "Agent-A",
            cts.Token);
        // P2: tab.create returns root_pane.pane_id as initial pane
        tab.InitialPaneId.ShouldBe("w1:p2"); // p1 was workspace root; p2 is tab root
        tab.TabId.ShouldNotBeNullOrWhiteSpace();
        tab.RootPane.Cwd.ShouldBe(@"C:\src\worktree");

        await fake.WaitUntilListeningAsync(cts.Token);
        await client.PaneRenameAsync(tab.InitialPaneId, "Agent-A", cts.Token);

        await fake.WaitUntilListeningAsync(cts.Token);
        await client.PaneReportMetadataAsync(
            tab.InitialPaneId,
            new Dictionary<string, string?> { ["antiphon-session"] = Guid.NewGuid().ToString("N") },
            "Agent-A",
            cts.Token);
        var paneMeta = fake.Requests.Last(r => r.GetProperty("method").GetString() == "pane.report_metadata");
        paneMeta.GetProperty("params").GetProperty("source").GetString().ShouldBe(HerdrSources.Antiphon);

        await fake.WaitUntilListeningAsync(cts.Token);
        var split = await client.PaneSplitAsync(
            tab.InitialPaneId, "right", 0.5, @"C:\src\worktree-2",
            new Dictionary<string, string> { ["ANTIPHON_TASK_TOKEN"] = "tok-2" },
            cts.Token);
        split.PaneId.ShouldNotBe(tab.InitialPaneId);
        split.TabId.ShouldBe(tab.TabId);

        await fake.WaitUntilListeningAsync(cts.Token);
        var panes = await client.PaneListAsync(created.WorkspaceId, cts.Token);
        panes.Count.ShouldBeGreaterThanOrEqualTo(2);

        await fake.WaitUntilListeningAsync(cts.Token);
        var got = await client.PaneGetAsync(tab.InitialPaneId, cts.Token);
        got.PaneId.ShouldBe(tab.InitialPaneId);
        got.Label.ShouldBe("Agent-A");

        await fake.WaitUntilListeningAsync(cts.Token);
        var agent = await client.AgentStartAsync(
            "Agent-A", HerdrAgentKinds.Claude, tab.InitialPaneId,
            ["--dangerously-skip-permissions"], 30_000, cts.Token);
        // P4: kind = "claude"; P6: env on tab.create inherits to pane (surfaced via fake screen text)
        agent.PaneId.ShouldBe(tab.InitialPaneId);
        agent.Agent.ShouldBe(HerdrAgentKinds.Claude);
        var startReq = fake.Requests.Last(r => r.GetProperty("method").GetString() == "agent.start");
        startReq.GetProperty("params").GetProperty("kind").GetString().ShouldBe("claude");

        await fake.WaitUntilListeningAsync(cts.Token);
        var read = await client.PaneReadAsync(tab.InitialPaneId, "visible", stripAnsi: true, lines: 50, cts.Token);
        read.Text.ShouldContain("ANTIPHON_TASK_TOKEN=tok-1");
        read.Truncated.ShouldBeFalse();

        await fake.WaitUntilListeningAsync(cts.Token);
        var proc = await client.PaneProcessInfoAsync(tab.InitialPaneId, cts.Token);
        proc.ShellPid.ShouldBe(4242);
        proc.ForegroundProcesses.ShouldNotBeNull();
        proc.ForegroundProcesses![0].Name.ShouldBe("claude.exe");

        await fake.WaitUntilListeningAsync(cts.Token);
        await client.PaneReportAgentSessionAsync(
            tab.InitialPaneId, HerdrAgentKinds.Claude, "sess-1", null, cts.Token);
        var sessReq = fake.Requests.Last(r => r.GetProperty("method").GetString() == "pane.report_agent_session");
        sessReq.GetProperty("params").GetProperty("source").GetString().ShouldBe(HerdrSources.Antiphon);

        await fake.WaitUntilListeningAsync(cts.Token);
        await client.PaneSendTextAsync(tab.InitialPaneId, "hello", cts.Token);
        await fake.WaitUntilListeningAsync(cts.Token);
        await client.PaneSendKeysAsync(tab.InitialPaneId, ["enter"], cts.Token);

        await fake.WaitUntilListeningAsync(cts.Token);
        await client.PaneCloseAsync(split.PaneId, cts.Token);

        // P3: closing the last pane of a tab auto-removes the tab — TabCloseAsync is then a no-op path
        // for callers; here close the initial pane and assert the tab is gone from state.
        await fake.WaitUntilListeningAsync(cts.Token);
        var tabIdBefore = tab.TabId;
        await client.PaneCloseAsync(tab.InitialPaneId, cts.Token);
        fake.Workspaces[0].Tabs.Any(t => t.TabId == tabIdBefore).ShouldBeFalse();
    }

    [Test]
    public async Task Report_methods_stamp_source_antiphon_and_tab_close_acks()
    {
        await using var fake = new FakeHerdrServer();
        fake.Start();
        var client = ClientFor(fake.EndpointPath);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await fake.WaitUntilListeningAsync(cts.Token);
        var ws = await client.WorkspaceCreateAsync(null, "close-probe", cts.Token);
        await fake.WaitUntilListeningAsync(cts.Token);
        var tab = await client.TabCreateAsync(ws.WorkspaceId, null, null, "t", cts.Token);

        await fake.WaitUntilListeningAsync(cts.Token);
        await client.TabCloseAsync(tab.TabId, cts.Token);
        fake.Workspaces[0].Tabs.Any(t => t.TabId == tab.TabId).ShouldBeFalse();
    }

    [Test]
    public async Task Workspace_create_without_tab_and_root_pane_is_a_protocol_failure()
    {
        await using var pipeName = new FakeHerdrEndpoint();
        var server = ServeOnceAsync(pipeName, async (request, writer, ct) =>
        {
            request.GetProperty("method").GetString().ShouldBe("workspace.create");
            await WriteLineAsync(writer,
                $"{{\"id\":\"{request.GetProperty("id").GetString()}\",\"result\":{{\"workspace\":{{\"workspace_id\":\"w1\",\"label\":\"x\",\"number\":1,\"active_tab_id\":\"\",\"pane_count\":0,\"tab_count\":0}}}}}}",
                ct);
        });

        var error = await Should.ThrowAsync<HerdrProtocolException>(
            () => ClientFor(pipeName).WorkspaceCreateAsync(@"C:\src", null, "x", CancellationToken.None));
        error.Message.ShouldContain("tab and root_pane");
        await server;
    }

    [Test]
    public async Task Agent_rename_sends_target_and_allows_null_name()
    {
        JsonElement? captured = null;
        await using var pipeName = new FakeHerdrEndpoint();
        var server = ServeOnceAsync(pipeName, async (request, writer, ct) =>
        {
            request.GetProperty("method").GetString().ShouldBe("agent.rename");
            captured = request.GetProperty("params").Clone();
            await WriteLineAsync(writer,
                $"{{\"id\":\"{request.GetProperty("id").GetString()}\",\"result\":{{\"type\":\"ok\"}}}}", ct);
        });

        await ClientFor(pipeName).AgentRenameAsync("w1:p1", name: null, CancellationToken.None);
        await server;

        captured.ShouldNotBeNull();
        captured.Value.GetProperty("target").GetString().ShouldBe("w1:p1");
        captured.Value.GetProperty("name").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Test]
    public async Task Agent_list_deserialises_nameless_K5_agents()
    {
        await using var pipeName = new FakeHerdrEndpoint();
        var server = ServeOnceAsync(pipeName, async (request, writer, ct) =>
        {
            request.GetProperty("method").GetString().ShouldBe("agent.list");
            await WriteLineAsync(writer,
                $"{{\"id\":\"{request.GetProperty("id").GetString()}\",\"result\":{{\"type\":\"agent_list\",\"agents\":[{{\"pane_id\":\"w2:p9\",\"tab_id\":\"w2:t4\",\"workspace_id\":\"w2\",\"agent\":\"codex\",\"agent_status\":\"idle\"}}]}}}}",
                ct);
        });

        var agents = await ClientFor(pipeName).AgentListAsync(CancellationToken.None);
        await server;

        agents.ShouldHaveSingleItem();
        agents[0].PaneId.ShouldBe("w2:p9");
        agents[0].Agent.ShouldBe("codex");
        agents[0].Name.ShouldBeNull();
    }

    [Test]
    public void HerdrSubscription_serializes_pane_id_and_omits_it_when_null()
    {
        var withPane = new HerdrSubscription(HerdrEventTypes.PaneAgentStatusChangedSubscribe, "w1:p1");
        var json = JsonSerializer.Serialize(withPane, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using (var doc = JsonDocument.Parse(json))
        {
            doc.RootElement.GetProperty("type").GetString().ShouldBe("pane.agent_status_changed");
            doc.RootElement.GetProperty("pane_id").GetString().ShouldBe("w1:p1");
        }

        var typeOnly = new HerdrSubscription(HerdrEventTypes.PaneClosedSubscribe);
        var typeOnlyJson = JsonSerializer.Serialize(typeOnly, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using (var doc = JsonDocument.Parse(typeOnlyJson))
        {
            doc.RootElement.GetProperty("type").GetString().ShouldBe("pane.closed");
            doc.RootElement.TryGetProperty("pane_id", out _).ShouldBeFalse();
        }
    }

    [Test]
    public async Task Subscribe_ack_accepts_suffixed_error_id_and_surfaces_pane_not_found()
    {
        // CARD-0162 E2: herdr returns error id "<requestId>:sub:1:probe" — must be HerdrApiException,
        // not HerdrProtocolException("mismatched request id").
        await using var pipeName = new FakeHerdrEndpoint();
        var server = ServePingThenSubscribeErrorAsync(pipeName);
        var client = ClientFor(pipeName);

        Exception? observed = null;
        try
        {
            await foreach (var _ in client.SubscribeEventsAsync(
                               [new HerdrSubscription(HerdrEventTypes.PaneAgentStatusChangedSubscribe, "w9:p9")],
                               CancellationToken.None))
            {
            }
        }
        catch (Exception ex) { observed = ex; }

        await server;
        var error = observed.ShouldBeOfType<HerdrApiException>(observed?.ToString());
        error.Code.ShouldBe("pane_not_found");
    }

    [Test]
    public async Task Normal_request_still_requires_strict_id_equality()
    {
        await using var pipeName = new FakeHerdrEndpoint();
        var server = ServeOnceAsync(pipeName, async (request, writer, ct) =>
        {
            // Deliberately wrong id — strict path must still reject.
            await WriteLineAsync(writer,
                "{\"id\":\"not-the-request-id\",\"result\":{\"type\":\"ok\"}}", ct);
        });

        await Should.ThrowAsync<HerdrProtocolException>(
            () => ClientFor(pipeName).SendRequestAsync("pane.send_text", new { pane_id = "w1:p1", text = "x" },
                CancellationToken.None));
        await server;
    }

    [Test]
    public async Task Fake_replays_historical_pane_closed_to_every_new_subscriber()
    {
        await using var fake = new FakeHerdrServer();
        fake.AddReplayPaneClosed("w2:p3", "w2");
        fake.Start();
        var client = ClientFor(fake.EndpointPath);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await fake.WaitUntilListeningAsync(cts.Token);
        // ping validation connection
        _ = await client.ConnectAndValidateAsync(cts.Token);

        await fake.WaitUntilListeningAsync(cts.Token);
        using var subCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        subCts.CancelAfter(TimeSpan.FromSeconds(3));
        var events = new List<HerdrEvent>();
        try
        {
            await foreach (var item in client.SubscribeEventsAsync(
                               [new HerdrSubscription(HerdrEventTypes.PaneClosedSubscribe)],
                               subCts.Token))
            {
                events.Add(item);
                if (events.Count >= 1)
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // expected if we break via cancel after first event
        }

        events.Count.ShouldBeGreaterThanOrEqualTo(1);
        events[0].Name.ShouldBe(HerdrEventTypes.PaneClosedWire);
        var data = JsonSerializer.Deserialize<HerdrPaneClosedEventData>(events[0].Data.GetRawText())!;
        data.PaneId.ShouldBe("w2:p3");
        data.WorkspaceId.ShouldBe("w2");
        fake.SubscriptionRecords.Count.ShouldBeGreaterThanOrEqualTo(1);
    }

    private static async Task ServePingThenSubscribeErrorAsync(FakeHerdrEndpoint pipeName)
    {
        await ServeSequenceAsync(pipeName, async (request, writer, ct) =>
        {
            request.GetProperty("method").GetString().ShouldBe("ping");
            await WriteLineAsync(writer,
                $"{{\"id\":\"{request.GetProperty("id").GetString()}\",\"result\":{{\"type\":\"pong\",\"version\":\"0.8.2\",\"protocol\":20}}}}",
                ct);
        }, async (request, writer, ct) =>
        {
            request.GetProperty("method").GetString().ShouldBe("events.subscribe");
            var id = request.GetProperty("id").GetString();
            // Measured E2 wire shape: error id is the request id SUFFIXED.
            await WriteLineAsync(writer,
                $"{{\"id\":\"{id}:sub:1:probe\",\"error\":{{\"code\":\"pane_not_found\",\"message\":\"pane 'w9:p9' not found\"}}}}",
                ct);
        });
    }

    [Test]
    public async Task Tab_list_round_trips_labels_counts_and_scopes_by_workspace()
    {
        await using var fake = new FakeHerdrServer();
        fake.Start();
        var w1 = fake.SeedWorkspace("w1", "one");
        var w2 = fake.SeedWorkspace("w2", "two");
        fake.SeedTab(w1.WorkspaceId, "Orch");
        fake.SeedTab(w2.WorkspaceId, "Other");
        var client = ClientFor(fake.EndpointPath);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await fake.WaitUntilListeningAsync(cts.Token);
        _ = await client.ConnectAndValidateAsync(cts.Token);
        await fake.WaitUntilListeningAsync(cts.Token);
        var tabs = await client.TabListAsync(w1.WorkspaceId, cts.Token);
        tabs.ShouldAllBe(t => t.WorkspaceId == w1.WorkspaceId);
        tabs.ShouldContain(t => t.Label == "Orch");
        tabs.ShouldNotContain(t => t.Label == "Other");
        var listReq = fake.Requests.Last(r => r.GetProperty("method").GetString() == "tab.list");
        listReq.GetProperty("params").GetProperty("workspace_id").GetString().ShouldBe(w1.WorkspaceId);

        await fake.WaitUntilListeningAsync(cts.Token);
        var unknown = await Should.ThrowAsync<HerdrApiException>(() =>
            client.TabListAsync("missing", cts.Token));
        unknown.Code.ShouldBe("not_found");
    }

    private static HerdrClient ClientFor(FakeHerdrEndpoint endpoint) => ClientFor(endpoint.Path);

    /// <summary>A herdr newer than the verified range (GitHub #263).</summary>
    private static readonly FakeHerdrProfile Newer = FakeHerdrProfile.V095 with { Version = "0.10.0", Protocol = 23 };

    private static HerdrSettings Settings(string endpointPath, bool allowUnverified = true) => new()
    {
        Enabled = true,
        ConnectTimeoutMs = 2_000,
        SocketPath = endpointPath,
        AllowUnverifiedProtocol = allowUnverified,
    };

    private static HerdrClient ClientFor(string endpointPath, bool allowUnverified = true, List<string>? logs = null) =>
        new(Microsoft.Extensions.Options.Options.Create(Settings(endpointPath, allowUnverified)),
            logs is null ? null : new Antiphon.SessionRunner.Tests.ListLogger<HerdrClient>(logs));

    private sealed class LiveSettings(HerdrSettings value) : Microsoft.Extensions.Options.IOptionsMonitor<HerdrSettings>
    {
        public HerdrSettings CurrentValue { get; set; } = value;

        public HerdrSettings Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<HerdrSettings, string?> listener) => null;
    }

    private static async Task ServeOnceAsync(
        FakeHerdrEndpoint endpoint,
        Func<JsonElement, StreamWriter, CancellationToken, Task> handler)
    {
        await using var listener = new FakeHerdrTransport(endpoint);
        listener.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = await listener.AcceptAsync(cts.Token, () => { });
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var line = await reader.ReadLineAsync(cts.Token);
        line.ShouldNotBeNull();
        using var request = JsonDocument.Parse(line!);
        await handler(request.RootElement, writer, cts.Token);
    }

    private static async Task ServePingThenSubscriptionAsync(FakeHerdrEndpoint pipeName)
    {
        await ServeSequenceAsync(pipeName, async (request, writer, ct) =>
        {
            request.GetProperty("method").GetString().ShouldBe("ping");
            await WriteLineAsync(writer,
                $"{{\"id\":\"{request.GetProperty("id").GetString()}\",\"result\":{{\"type\":\"pong\",\"version\":\"0.8.2\",\"protocol\":20}}}}",
                ct);
        }, async (request, writer, ct) =>
        {
            request.GetProperty("method").GetString().ShouldBe("events.subscribe");
            request.GetProperty("params").GetProperty("subscriptions")[0].GetProperty("type").GetString()
                .ShouldBe("pane.agent_status_changed");
            var id = request.GetProperty("id").GetString();
            await WriteLineAsync(writer, $"{{\"id\":\"{id}\",\"result\":{{\"type\":\"events_subscribed\"}}}}", ct);
            await WriteLineAsync(writer,
                "{\"event\":\"pane.agent_status_changed\",\"data\":{\"pane_id\":\"w1:p1\",\"workspace_id\":\"w1\",\"agent_status\":\"working\"}}",
                ct);
            await WriteLineAsync(writer,
                "{\"event\":\"pane.agent_status_changed\",\"data\":{\"pane_id\":\"w1:p1\",\"workspace_id\":\"w1\",\"agent_status\":\"idle\"}}",
                ct);
        });
    }

    private static async Task ServeSequenceAsync(FakeHerdrEndpoint endpoint,
        params Func<JsonElement, StreamWriter, CancellationToken, Task>[] handlers)
    {
        await using var listener = new FakeHerdrTransport(endpoint);
        listener.Bind();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var handler in handlers)
        {
            await using var stream = await listener.AcceptAsync(cts.Token, () => { });
            using var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            var line = await reader.ReadLineAsync(cts.Token);
            line.ShouldNotBeNull();
            using var request = JsonDocument.Parse(line!);
            await handler(request.RootElement, writer, cts.Token);
        }
    }

    private static Task WriteLineAsync(StreamWriter writer, string text, CancellationToken ct) =>
        writer.WriteLineAsync(text.AsMemory(), ct);

    private static Task WritePongAsync(StreamWriter writer, JsonElement request, string version, int protocol, CancellationToken ct) =>
        WriteLineAsync(writer,
            $"{{\"id\":\"{request.GetProperty("id").GetString()}\",\"result\":{{\"type\":\"pong\",\"version\":\"{version}\",\"protocol\":{protocol}}}}}",
            ct);
}
