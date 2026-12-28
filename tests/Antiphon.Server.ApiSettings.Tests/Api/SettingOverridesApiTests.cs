using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Configuration;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

/// <summary>
/// GitHub #264: an operator sets, reads and clears a database override through the API; the server applies it at once
/// (configuration and options monitors), the catalog shows its source and that the key needs a restart, and the history
/// keeps who, when and why. The test host shares its database with the assembly, so the test only touches keys under
/// <see cref="Section"/>, which nothing else reads, and clears them.
/// </summary>
[NotInParallel]
[ClassDataSource<SettingOverridesApiTests.Factory>(Shared = SharedType.PerClass)]
[Category("Integration")]
public sealed class SettingOverridesApiTests(SettingOverridesApiTests.Factory factory)
{
    private const string Section = "SettingsOverride264";
    private const string Mode = Section + ":Mode";

    [Test]
    public async Task An_operator_sets_and_clears_an_override_and_the_server_applies_it_at_once()
    {
        using var client = factory.CreateClient();
        var monitor = factory.Services.GetRequiredService<IOptionsMonitor<Probe>>();
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        monitor.CurrentValue.Mode.ShouldBe("");

        var set = await client.PutAsJsonAsync("/api/settings/overrides", new { key = Mode, value = "fast", reason = "trial" });
        set.StatusCode.ShouldBe(HttpStatusCode.OK, await set.Content.ReadAsStringAsync());
        var entry = await Json(set);
        (Text(entry, "value"), Text(entry, "source"), entry.GetProperty("live").GetBoolean(), entry.GetProperty("pendingRestart").GetBoolean())
            .ShouldBe(("fast", "database", false, true), entry.ToString());
        Text(entry.GetProperty("override"), "reason").ShouldBe("trial");
        Text(entry.GetProperty("override"), "updatedBy").ShouldNotBeNullOrWhiteSpace();
        configuration[Mode].ShouldBe("fast");
        monitor.CurrentValue.Mode.ShouldBe("fast", "the reload token reached the options monitor");

        var catalog = await Json(await client.GetAsync("/api/settings/catalog"));
        catalog.GetProperty("overridesEnabled").GetBoolean().ShouldBeTrue();
        catalog.GetProperty("error").ValueKind.ShouldBe(JsonValueKind.Null);
        var entries = catalog.GetProperty("entries").EnumerateArray().ToList();
        Text(entries.Single(e => Text(e, "key") == Mode), "source").ShouldBe("database");
        var connection = entries.Single(e => Text(e, "key") == "ConnectionStrings:DefaultConnection");
        (connection.GetProperty("secret").GetBoolean(), connection.GetProperty("value").ValueKind).ShouldBe((true, JsonValueKind.Null));
        entries.ShouldNotContain(e => Text(e, "key") == "PATH", "the process environment's own variables are not settings");
        // CARD-2497: a key of a bound section that no source sets shows its code default.
        var lease = entries.Single(e => Text(e, "key") == "Review:Executor:LeaseSeconds");
        (Text(lease, "value"), Text(lease, "runningValue"), Text(lease, "source")).ShouldBe(("300", "300", "default"), lease.ToString());

        var cleared = await client.DeleteAsync($"/api/settings/overrides?key={Uri.EscapeDataString(Mode)}&reason=done");
        cleared.StatusCode.ShouldBe(HttpStatusCode.OK, await cleared.Content.ReadAsStringAsync());
        var after = await Json(cleared);
        (Text(after, "value"), Text(after, "source"), after.GetProperty("override").ValueKind)
            .ShouldBe(("", "default", JsonValueKind.Null), after.ToString() + " (CARD-2497: a cleared bound key shows its code default)");
        configuration[Mode].ShouldBeNull();
        monitor.CurrentValue.Mode.ShouldBe("");
        (await client.DeleteAsync($"/api/settings/overrides?key={Uri.EscapeDataString(Mode)}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var history = (await Json(await client.GetAsync($"/api/settings/overrides/history?key={Uri.EscapeDataString(Mode)}")))
            .EnumerateArray().ToList();
        history.Take(2).Select(r => (r.GetProperty("cleared").GetBoolean(), Text(r, "reason"))).ShouldBe([(true, "done"), (false, "trial")]);
        (history[0].GetProperty("revision").GetInt32() - history[1].GetProperty("revision").GetInt32()).ShouldBe(1, "newest first");
        Text(history[1], "value").ShouldBe("fast");
    }

    [Test]
    public async Task A_secret_a_misspelled_key_and_a_value_of_the_wrong_kind_are_refused()
    {
        using var client = factory.CreateClient();

        var secret = await client.PutAsJsonAsync("/api/settings/overrides", new { key = Section + ":ApiToken", value = "x" });
        secret.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await secret.Content.ReadAsStringAsync()).ShouldContain("secrets are never stored in the database");

        var kind = await client.PutAsJsonAsync("/api/settings/overrides", new { key = Section + ":Enabled", value = "maybe" });
        kind.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await kind.Content.ReadAsStringAsync()).ShouldContain("is a flag (now true)");

        var spelling = await client.PutAsJsonAsync("/api/settings/overrides", new { key = Section.ToLowerInvariant() + ":enabled", value = "false" });
        spelling.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await spelling.Content.ReadAsStringAsync()).ShouldContain($"Configuration spells this key {Section}:Enabled");

        var history = await Json(await client.GetAsync($"/api/settings/overrides/history?key={Uri.EscapeDataString(Section + ":ApiToken")}"));
        history.GetArrayLength().ShouldBe(0, "nothing was stored");
    }

    /// <summary>
    /// Slice 2: a value the setting's own options validation rejects is refused before it is stored, naming the failure; the running
    /// server never sees it.
    /// </summary>
    [Test]
    public async Task A_value_the_settings_own_validation_rejects_is_refused_before_it_is_stored()
    {
        using var client = factory.CreateClient();
        var monitor = factory.Services.GetRequiredService<IOptionsMonitor<Probe>>();

        var refused = await client.PutAsJsonAsync("/api/settings/overrides", new { key = Mode, value = "broken" });
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var text = Text(await Json(refused), "detail")!;
        text.ShouldContain($"{Mode}=broken fails the settings' own validation");
        text.ShouldContain("Probe: Mode cannot be broken.");
        factory.Services.GetRequiredService<IConfiguration>()[Mode].ShouldBeNull();
        monitor.CurrentValue.Mode.ShouldBe("");
        var history = (await Json(await client.GetAsync($"/api/settings/overrides/history?key={Uri.EscapeDataString(Mode)}"))).EnumerateArray();
        history.ShouldNotContain(r => Text(r, "value") == "broken");
    }

    /// <summary>
    /// Slices 4 and 5: the server serves the live sections' <c>IOptions&lt;T&gt;.Value</c> from the options monitor, so a reader that reads
    /// <c>.Value</c> per use sees an override at once: the review policy, schedules and the review engine's knobs.
    /// </summary>
    [Test]
    public void C264_the_review_policy_schedules_and_the_review_engine_knobs_are_served_live()
    {
        void Live<T>() where T : class =>
            factory.Services.GetRequiredService<IOptions<T>>().ShouldBeOfType<LiveOptions<T>>(typeof(T).Name);

        Live<ReviewPolicySettings>();
        Live<ScheduleSettings>();
        Live<ReviewAgentSettings>();
        Live<ReviewReviewerSettings>();
        Live<ReviewContextSelectionSettings>();
        Live<ReviewContextPlanSettings>();
        Live<ReviewDecisionSettings>();
        Live<ReviewCompletionSettings>();
        Live<ReviewModelCacheSettings>();
        Live<ReviewIntakeSettings>();
    }

    /// <summary>
    /// CARD-2494: Review:Files and Review:Artifacts are served live, and the file classifier the review steps resolve is the one built
    /// from the current Review:Files.
    /// </summary>
    [Test]
    public void C2494_review_files_and_review_artifacts_are_served_live_and_the_classifier_follows_them()
    {
        factory.Services.GetRequiredService<IOptions<ReviewFileSettings>>().ShouldBeOfType<LiveOptions<ReviewFileSettings>>();
        factory.Services.GetRequiredService<IOptions<ReviewArtifactSettings>>().ShouldBeOfType<LiveOptions<ReviewArtifactSettings>>();
        var source = factory.Services.GetRequiredService<Antiphon.Server.Application.Review.ReviewFileClassifierSource>();
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<Antiphon.Server.Application.Review.ReviewFileClassifier>().ShouldBeSameAs(source.Current,
            "the review steps resolve the classifier through the live source");
    }

    /// <summary>CARD-2493: the review background services' sections are served live; the trigger rule defaults are not.</summary>
    [Test]
    public void C2493_the_review_executor_polling_triggers_and_trace_export_are_served_live()
    {
        void Live<T>() where T : class =>
            factory.Services.GetRequiredService<IOptions<T>>().ShouldBeOfType<LiveOptions<T>>(typeof(T).Name);

        Live<ReviewExecutorSettings>();
        Live<ReviewPollingSettings>();
        Live<ReviewTriggerSettings>();
        Live<ReviewTraceOtlpSettings>();
    }

    /// <summary>
    /// CARD-2495: the orchestration sections whose readers take <c>.Value</c> per use are served live; StaleWorkingTranscript, whose
    /// recovery singleton copies its settings at construction, is not.
    /// </summary>
    [Test]
    public void C2495_the_orchestration_sections_read_per_use_are_served_live()
    {
        void Live<T>() where T : class =>
            factory.Services.GetRequiredService<IOptions<T>>().ShouldBeOfType<LiveOptions<T>>(typeof(T).Name);

        Live<BlockedTaskParkingOptions>();
        Live<WorkspaceAdmissionSettings>();
        Live<AttentionSettings>();
        Live<ExpectationWatchdogSettings>();
        Live<WatchdogSettings>();
        Live<LandingSettings>();
        factory.Services.GetRequiredService<IOptions<StaleWorkingTranscriptSettings>>()
            .ShouldNotBeOfType<LiveOptions<StaleWorkingTranscriptSettings>>("the stale Working recovery copies its settings once");
    }

    /// <summary>
    /// CARD-2495 slice 2: Delegation and Supervision are served live, and ExpectationWatchdog:Timing is resolved per scope from the
    /// live ExpectationWatchdog options (Review 841e5401 A-1: the job and status read it live, so a singleton copy left the watchdog,
    /// nudge, response and operator services on the startup value).
    /// </summary>
    [Test]
    public void C2495_delegation_and_supervision_are_served_live_and_expectation_timing_is_resolved_per_scope()
    {
        factory.Services.GetRequiredService<IOptions<DelegationSettings>>().ShouldBeOfType<LiveOptions<DelegationSettings>>();
        factory.Services.GetRequiredService<IOptions<SupervisionSettings>>().ShouldBeOfType<LiveOptions<SupervisionSettings>>();
        var timing = factory.Collection.ShouldNotBeNull().Where(d => d.ServiceType == typeof(ExpectationTimingSettings)).ToList();
        timing.ShouldHaveSingleItem().Lifetime.ShouldBe(ServiceLifetime.Scoped, "the timing is taken from the live options per scope");
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ExpectationTimingSettings>()
            .ShouldBeSameAs(factory.Services.GetRequiredService<IOptions<ExpectationWatchdogSettings>>().Value.Timing);
    }

    /// <summary>
    /// CARD-2495 slice 2: a long-lived reader of a live section must keep the options and read <c>.Value</c> per use. Every server type
    /// whose constructor takes <c>IOptions&lt;DelegationSettings&gt;</c> or <c>IOptions&lt;SupervisionSettings&gt;</c> and that is not
    /// registered only as scoped or transient (a singleton, a hosted service, or a type built by hand such as the session adapters) keeps
    /// that <c>IOptions</c> in a field and holds no copy of the settings or of one of their sub-sections. The exemptions are restart keys.
    /// <para>Review 3924a055 D-1: a value DERIVED from the settings and cached beside the options is the same stale copy (the
    /// <c>PtyDeliveryProfile</c> ceilings were built once from <c>.Value</c> and never rebuilt on UnixPty). So the guard also flags
    /// a field whose type is a value one of the sections computes (the settings-namespace return type of a public member, such as
    /// <c>CeilingsFor</c>'s <c>PtyDeliveryCeilings</c>; enums excepted), and a readonly <c>int</c>, <c>long</c>, <c>double</c>, <c>bool</c> or <c>TimeSpan</c> field, each unless named below with its reason.
    /// Limit: a mutable scalar field, a string, or a value wrapped in another type (a timer period, a channel capacity, a closure) is
    /// not detected; docs/settings-overrides.md says so.</para>
    /// </summary>
    [Test]
    public void C2495_no_long_lived_reader_keeps_a_copy_of_the_delegation_or_supervision_settings()
    {
        var exempt = new Dictionary<Type, string>
        {
            [typeof(Antiphon.Server.Application.Services.OutputDistillationQueue)] =
                "Delegation:OutputDistillerQueueCapacity is a restart key: the channel is built once",
        };
        // Readonly scalar fields of a checked type that are not copied from these settings (Type.FullName + "." + field name).
        var scalarExempt = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [typeof(Antiphon.Server.Application.Services.PtyDeliveryProfile).FullName + "._localForwardsMarkers"] =
                "from this process's pty backend and Windows build (PtyBackendPolicy), not from the settings",
            [typeof(Antiphon.Server.Application.Services.WorkspaceSlotReleaseHostedService).FullName + "._direct"] =
                "whether the container registers IDirectWorkspaceSlotClient (AntiphonComposition, unconditional), a fixed role of the "
                + "instance; Delegation:WorkspaceSlotsEnabled is read per pass",
            [typeof(Antiphon.Server.Application.Services.AgentTaskReplyService).FullName + ".<InterruptLimit>k__BackingField"] =
                "a fixed ten seconds that only a test sets shorter (CARD-2824), not from the settings",
        };
        // The collection is captured when the host is built; a method-scoped run (a Mutation PC) reaches here first.
        factory.Services.ShouldNotBeNull();
        var collection = factory.Collection.ShouldNotBeNull();
        Type? Implementation(ServiceDescriptor d) => Antiphon.Server.Composition.ReviewOnlyComposition.ImplementationTypeOf(d);
        bool ScopedOnly(Type type)
        {
            var lifetimes = collection.Where(d => Implementation(d) == type || d.ServiceType == type).Select(d => d.Lifetime).Distinct().ToList();
            return lifetimes.Count > 0 && !lifetimes.Contains(ServiceLifetime.Singleton);
        }

        var sections = new[] { typeof(DelegationSettings), typeof(SupervisionSettings) };
        var copies = sections
            .Concat(sections.SelectMany(s => s.GetProperties()).Select(p => p.PropertyType)
                .Where(t => t.IsClass && t != typeof(string) && t.Namespace == typeof(DelegationSettings).Namespace))
            .ToHashSet();
        copies.ShouldContain(typeof(DeliveryVerificationSettings));
        copies.ShouldContain(typeof(StallDetectionSettings));

        // A value the sections compute (the return type of one of their own methods or properties, such as CeilingsFor's
        // PtyDeliveryCeilings) held in a field is a copy taken at one moment. Scalars and strings are covered below or not at all.
        var settingsNamespace = typeof(DelegationSettings).Namespace;
        var derived = sections
            .SelectMany(s => s.GetMethods(BindingFlags.Instance | BindingFlags.Public).Select(m => m.ReturnType))
            .Select(t => Nullable.GetUnderlyingType(t) ?? t)
            .Where(t => t is { IsEnum: false, IsInterface: false } && t.Namespace == settingsNamespace && !copies.Contains(t))
            .ToHashSet();
        bool DerivedSettingsType(Type t) => derived.Contains(Nullable.GetUnderlyingType(t) ?? t);
        DerivedSettingsType(typeof(PtyDeliveryCeilings)).ShouldBeTrue("DelegationSettings.CeilingsFor returns the ceilings");
        var scalars = new HashSet<Type> { typeof(int), typeof(long), typeof(double), typeof(bool), typeof(TimeSpan) };

        var checkedTypes = new List<string>();
        var offenders = new List<string>();
        // The settings live in Antiphon.Server.Core; their readers in the server and its other Antiphon.Server.* assemblies.
        var assemblies = new[]
            {
                typeof(DelegationSettings).Assembly, typeof(Antiphon.Server.Application.Services.AgentTaskReplyService).Assembly,
                typeof(Antiphon.Server.Infrastructure.Supervision.AgentSupervisorHostedService).Assembly,
                typeof(Antiphon.Server.Infrastructure.Agents.SessionRunner.RunnerClaudeAdapter).Assembly,
            }
            .Concat(AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name?.StartsWith("Antiphon.Server", StringComparison.Ordinal) == true))
            .Distinct()
            .ToList();
        static IEnumerable<Type> TypesOf(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { return ex.Types.OfType<Type>(); }
        }

        foreach (var type in assemblies.SelectMany(TypesOf).Where(t => t is { IsClass: true, IsAbstract: false }))
        {
            var taken = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .SelectMany(c => c.GetParameters()).Select(p => p.ParameterType)
                .Where(t => sections.Any(s => t == typeof(IOptions<>).MakeGenericType(s))).Distinct().ToList();
            if (taken.Count == 0 || ScopedOnly(type) || exempt.ContainsKey(type))
                continue;

            checkedTypes.Add(type.Name);
            var fields = new List<FieldInfo>();
            for (var t = type; t is not null && t.Assembly == type.Assembly; t = t.BaseType)
                fields.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
            foreach (var options in taken)
            {
                var monitor = typeof(IOptionsMonitor<>).MakeGenericType(options.GetGenericArguments()[0]);
                if (!fields.Any(f => f.FieldType == options || f.FieldType == monitor))
                    offenders.Add($"{type.FullName} takes {options.GetGenericArguments()[0].Name} options but keeps no IOptions/IOptionsMonitor of it");
            }
            foreach (var field in fields.Where(f => copies.Contains(f.FieldType)))
                offenders.Add($"{type.FullName}.{field.Name} keeps a {field.FieldType.Name} copy");
            foreach (var field in fields.Where(f => !copies.Contains(f.FieldType) && DerivedSettingsType(f.FieldType)))
                offenders.Add($"{type.FullName}.{field.Name} keeps a {field.FieldType.Name} derived from the settings; build it per read");
            foreach (var field in fields.Where(f => f.IsInitOnly && scalars.Contains(f.FieldType)
                && !scalarExempt.ContainsKey($"{f.DeclaringType!.FullName}.{f.Name}")))
                offenders.Add($"{type.FullName}.{field.Name} keeps a readonly {field.FieldType.Name}; read the settings per use or name it in scalarExempt with its reason");
        }

        foreach (var (name, reason) in scalarExempt)
            reason.ShouldNotBeNullOrWhiteSpace($"{name} needs a reason");

        checkedTypes.ShouldContain(nameof(Antiphon.Server.Application.Services.AgentTaskReplyService));
        checkedTypes.ShouldContain(nameof(Antiphon.Server.Infrastructure.Supervision.AgentSupervisorHostedService));
        checkedTypes.ShouldContain(nameof(Antiphon.Server.Infrastructure.Agents.SessionRunner.RunnerClaudeAdapter));
        checkedTypes.ShouldContain(nameof(Antiphon.Server.Application.Services.PtyDeliveryProfile));
        offenders.ShouldBeEmpty(string.Join(Environment.NewLine, offenders));
    }

    /// <summary>
    /// CARD-2496: the sections registered with <c>AddLiveOptions</c> and <see cref="SettingKeys.LiveSections"/> cannot drift apart. A
    /// section served live but not listed would show "needs a restart" in the catalog while it applies at once; a listed section that is
    /// served from the plain options cache would claim to apply at once while its readers keep the startup value. Listed sections whose
    /// readers take <c>IOptionsMonitor&lt;T&gt;</c> directly, never through <c>LiveOptions</c>, are named here with that reason.
    /// </summary>
    [Test]
    public void C2496_every_live_options_registration_is_a_listed_live_section_and_every_listed_section_is_served_live()
    {
        var monitorRead = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Resilience"] = "the resilience pipelines read IOptionsMonitor<T> per call",
            ["Review:Credentials"] = "ReviewCredentialKeys, ReviewCredentialResolver and the services read IOptionsMonitor<ReviewCredentialSettings>",
            ["Review:CommandNodesEnabled"] = "the command step and runner read IOptionsMonitor<ReviewSettings>",
            ["Review:CommandIsolation"] = "the command step and runner read IOptionsMonitor<ReviewSettings>",
            ["Review:CommandTimeoutSeconds"] = "the command step and runner read IOptionsMonitor<ReviewSettings>",
        };
        foreach (var (exempt, reason) in monitorRead)
            SettingKeys.LiveSections.ShouldContain(exempt, $"{exempt} has a monitor-read exemption ({reason}) but is missing from SettingKeys.LiveSections");

        factory.Services.ShouldNotBeNull();
        var registered =factory.Collection.ShouldNotBeNull().Select(d => d.ServiceType)
            .Where(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(LiveOptions<>))
            .Select(t => t.GetGenericArguments()[0])
            .Distinct()
            .ToList();
        registered.ShouldNotBeEmpty("the server registers live options sections");

        var sections = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var type in registered)
        {
            var section = type.GetField("SectionName", BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue() as string;
            section.ShouldNotBeNullOrWhiteSpace($"{type.Name} is registered with AddLiveOptions but declares no SectionName const");
            sections[section] = type;
            SettingKeys.LiveSections.ShouldContain(section,
                $"{type.Name} is registered with AddLiveOptions, but its section {section} is missing from SettingKeys.LiveSections");
        }

        foreach (var listed in SettingKeys.LiveSections)
        {
            if (monitorRead.TryGetValue(listed, out var reason))
            {
                sections.ShouldNotContainKey(listed, $"{listed} is registered with AddLiveOptions now; drop its monitor-read exemption ({reason})");
                continue;
            }

            sections.ShouldContainKey(listed,
                $"SettingKeys.LiveSections lists {listed}, but no options type with that SectionName is registered with AddLiveOptions");
        }
    }

    /// <summary>
    /// Slice 3: a runner-scope override is stored for that runner and listed by GET /api/settings/runners, checked against the runner rules
    /// (a secret, or a key that would cut the runner off, is refused), and cleared by scope. The runner id is one no test connects, so
    /// nothing is pushed anywhere.
    /// </summary>
    [Test]
    public async Task An_operator_sets_and_clears_a_runner_override_checked_against_the_runner_rules()
    {
        using var client = factory.CreateClient();
        const string scope = "runner:settings264-test";
        const string key = "SessionRunner:Herdr:AllowUnverifiedProtocol";

        var set = await client.PutAsJsonAsync("/api/settings/overrides", new { key, value = "false", reason = "pin herdr", scope });
        set.StatusCode.ShouldBe(HttpStatusCode.OK, await set.Content.ReadAsStringAsync());
        var mine = (await Json(set)).GetProperty("overrides").EnumerateArray().Single(o => Text(o, "scope") == scope);
        (Text(mine, "key"), Text(mine, "value"), Text(mine, "reason")).ShouldBe((key, "false", "pin herdr"));
        var view = await Json(await client.GetAsync("/api/settings/runners"));
        view.GetProperty("overrides").EnumerateArray().ShouldContain(o => Text(o, "scope") == scope && Text(o, "key") == key);
        view.GetProperty("runners").EnumerateArray().ShouldNotContain(r => Text(r, "runnerId") == "settings264-test", "no such runner is connected");

        foreach (var (refusedKey, why) in new[] { ("PhoneHome:ServerUrl", "cut the runner off"), ("Grok:ApiKey", "secret") })
        {
            var refused = await client.PutAsJsonAsync("/api/settings/overrides", new { key = refusedKey, value = "x", scope });
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await refused.Content.ReadAsStringAsync()).ShouldContain(why);
        }

        var badScope = await client.PutAsJsonAsync("/api/settings/overrides", new { key, value = "false", scope = "runner:" });
        badScope.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await badScope.Content.ReadAsStringAsync()).ShouldContain("Unknown scope");

        var history = (await Json(await client.GetAsync(
            $"/api/settings/overrides/history?key={Uri.EscapeDataString(key)}&scope={Uri.EscapeDataString(scope)}"))).EnumerateArray().ToList();
        (Text(history[0], "value"), Text(history[0], "reason")).ShouldBe(("false", "pin herdr"));

        var url = $"/api/settings/overrides?key={Uri.EscapeDataString(key)}&scope={Uri.EscapeDataString(scope)}&reason=done";
        var cleared = await client.DeleteAsync(url);
        cleared.StatusCode.ShouldBe(HttpStatusCode.OK, await cleared.Content.ReadAsStringAsync());
        (await Json(cleared)).GetProperty("overrides").EnumerateArray().ShouldNotContain(o => Text(o, "scope") == scope);
        (await client.DeleteAsync(url)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// CARD-2543: a row of a list setting whose rows need several fields cannot be written one key at a time (each single-key write
    /// leaves the row incomplete and fails the settings' own validation). A batch write (<c>overrides</c>) is validated once with every
    /// key applied and stored in one transaction; clearing a whole row is a batch of clears; clearing one field of a row is refused.
    /// </summary>
    [Test]
    public async Task C2543_a_list_row_with_several_required_fields_is_written_and_cleared_as_one_batch()
    {
        using var client = factory.CreateClient();
        var monitor = factory.Services.GetRequiredService<IOptionsMonitor<Probe>>();
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        const string name = Section + ":Rows:0:Name";
        const string query = Section + ":Rows:0:Query";

        var single = await client.PutAsJsonAsync("/api/settings/overrides", new { key = name, value = "Hide bots" });
        single.StatusCode.ShouldBe(HttpStatusCode.BadRequest, "one field of a new row alone fails the row's validation");
        Text(await Json(single), "detail")!.ShouldContain("Probe: Every row needs a Name and a Query.");

        var set = await client.PutAsJsonAsync("/api/settings/overrides", new
        {
            overrides = new[] { new { key = name, value = (string?)"Hide bots" }, new { key = query, value = (string?)"-author:*[bot]" } },
            reason = "row",
        });
        set.StatusCode.ShouldBe(HttpStatusCode.OK, await set.Content.ReadAsStringAsync());
        var entries = (await Json(set)).EnumerateArray().ToList();
        entries.Select(e => (Text(e, "key"), Text(e, "value"), Text(e, "source")))
            .ShouldBe([(name, "Hide bots", "database"), (query, "-author:*[bot]", "database")]);
        (configuration[name], configuration[query]).ShouldBe(("Hide bots", "-author:*[bot]"));
        monitor.CurrentValue.Rows.Select(r => (r.Name, r.Query)).ShouldBe([("Hide bots", "-author:*[bot]")]);
        foreach (var key in new[] { name, query })
        {
            var history = (await Json(await client.GetAsync($"/api/settings/overrides/history?key={Uri.EscapeDataString(key)}"))).EnumerateArray();
            Text(history.First(), "reason").ShouldBe("row");
        }

        var partial = await client.PutAsJsonAsync("/api/settings/overrides", new { overrides = new[] { new { key = query, value = (string?)null } } });
        partial.StatusCode.ShouldBe(HttpStatusCode.BadRequest, "clearing one field of a row leaves an invalid row");
        Text(await Json(partial), "detail")!.ShouldContain("Probe: Every row needs a Name and a Query.");
        configuration[query].ShouldBe("-author:*[bot]");

        // A batch is all or nothing: a refused key (here a misspelled one) stores none of the others.
        var mixed = await client.PutAsJsonAsync("/api/settings/overrides", new
        {
            overrides = new[] { new { key = Mode, value = (string?)"fast" }, new { key = Section.ToLowerInvariant() + ":enabled", value = (string?)"false" } },
        });
        mixed.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        Text(await Json(mixed), "detail")!.ShouldContain($"Configuration spells this key {Section}:Enabled");
        configuration[Mode].ShouldBeNull();

        foreach (var (body, why) in new (object Body, string Why)[]
                 {
                     (new { overrides = Array.Empty<object>() }, "at least one"),
                     (new { overrides = new[] { new { key = name, value = (string?)"a" }, new { key = name.ToLowerInvariant(), value = (string?)"b" } } }, "more than once"),
                     (new { key = name, value = "a", overrides = new[] { new { key = query, value = (string?)"b" } } }, "either"),
                     (new { overrides = new[] { new { key = "", value = (string?)"b" } } }, "configuration key"),
                     (new { overrides = new object?[] { null } }, "item 1 is null"),
                 })
        {
            var refused = await client.PutAsJsonAsync("/api/settings/overrides", body);
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, why);
            Text(await Json(refused), "detail")!.ShouldContain(why);
        }

        var cleared = await client.PutAsJsonAsync("/api/settings/overrides", new
        {
            overrides = new[] { new { key = name, value = (string?)null }, new { key = query, value = (string?)null } },
            reason = "drop row",
        });
        cleared.StatusCode.ShouldBe(HttpStatusCode.OK, await cleared.Content.ReadAsStringAsync());
        (await Json(cleared)).EnumerateArray().Select(e => e.GetProperty("override").ValueKind).ShouldBe([JsonValueKind.Null, JsonValueKind.Null]);
        (configuration[name], configuration[query]).ShouldBe((null, null));
        monitor.CurrentValue.Rows.ShouldBeEmpty();
        var dropped = (await Json(await client.GetAsync($"/api/settings/overrides/history?key={Uri.EscapeDataString(query)}"))).EnumerateArray().First();
        (dropped.GetProperty("cleared").GetBoolean(), Text(dropped, "reason")).ShouldBe((true, "drop row"));

        var nothing = await client.PutAsJsonAsync("/api/settings/overrides", new { overrides = new[] { new { key = name, value = (string?)null } } });
        nothing.StatusCode.ShouldBe(HttpStatusCode.NotFound, "a batch that changes nothing has nothing to clear");
    }

    /// <summary>CARD-2543: a runner-scope batch is checked key by key against the runner rules and stores nothing when one is refused.</summary>
    [Test]
    public async Task C2543_a_runner_batch_with_a_refused_key_stores_nothing()
    {
        using var client = factory.CreateClient();
        const string scope = "runner:settings2543-test";
        const string key = "SessionRunner:Herdr:AllowUnverifiedProtocol";

        var refused = await client.PutAsJsonAsync("/api/settings/overrides", new
        {
            scope,
            overrides = new[] { new { key, value = (string?)"false" }, new { key = "PhoneHome:ServerUrl", value = (string?)"x" } },
        });
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).ShouldContain("cut the runner off");
        (await Json(await client.GetAsync("/api/settings/runners"))).GetProperty("overrides").EnumerateArray()
            .ShouldNotContain(o => Text(o, "scope") == scope);

        var set = await client.PutAsJsonAsync("/api/settings/overrides", new
        {
            scope, reason = "pair",
            overrides = new[] { new { key, value = (string?)"false" }, new { key = "SessionRunner:Herdr:MinProtocol", value = (string?)"1" } },
        });
        set.StatusCode.ShouldBe(HttpStatusCode.OK, await set.Content.ReadAsStringAsync());
        (await Json(set)).GetProperty("overrides").EnumerateArray().Where(o => Text(o, "scope") == scope).Select(o => Text(o, "key"))
            .Order(StringComparer.Ordinal).ShouldBe(["SessionRunner:Herdr:AllowUnverifiedProtocol", "SessionRunner:Herdr:MinProtocol"]);

        var cleared = await client.PutAsJsonAsync("/api/settings/overrides", new
        {
            scope,
            overrides = new[] { new { key, value = (string?)null }, new { key = "SessionRunner:Herdr:MinProtocol", value = (string?)null } },
        });
        cleared.StatusCode.ShouldBe(HttpStatusCode.OK, await cleared.Content.ReadAsStringAsync());
        (await Json(cleared)).GetProperty("overrides").EnumerateArray().ShouldNotContain(o => Text(o, "scope") == scope);
    }

    /// <summary>
    /// CARD-2543 (Review a36f95a7 D-1): the batch is all or nothing in storage, not only in validation. A concurrent writer has just
    /// committed Mode's next revision, so the batch's own revision of Mode collides on the (override, revision) key; the batch's other
    /// key, a new one written before Mode, must not be stored either. Saving the batch key by key would store it.
    /// </summary>
    [Test]
    public async Task C2543_a_batch_colliding_with_a_concurrent_write_stores_none_of_its_keys()
    {
        using var client = factory.CreateClient();
        const string enabled = Section + ":Enabled";
        var set = await client.PutAsJsonAsync("/api/settings/overrides", new { key = Mode, value = "fast", reason = "before" });
        set.StatusCode.ShouldBe(HttpStatusCode.OK, await set.Content.ReadAsStringAsync());

        SettingOverride mode;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.SettingOverrides.AsNoTracking().AnyAsync(o => o.Scope == SettingOverride.ServerScope && o.Key == enabled))
                .ShouldBeFalse("the batch's new key has no row before the batch");
            mode = await db.SettingOverrides.AsNoTracking().SingleAsync(o => o.Scope == SettingOverride.ServerScope && o.Key == Mode);
            db.SettingOverrideRevisions.Add(new SettingOverrideRevision
            {
                OverrideId = mode.Id, Revision = mode.Revision + 1, Value = "concurrent", UpdatedBy = "concurrent-writer",
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        try
        {
            var batch = await client.PutAsJsonAsync("/api/settings/overrides", new
            {
                overrides = new[] { new { key = enabled, value = (string?)"false" }, new { key = Mode, value = (string?)"slow" } },
                reason = "collides",
            });
            batch.IsSuccessStatusCode.ShouldBeFalse(await batch.Content.ReadAsStringAsync());

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.SettingOverrides.AsNoTracking().AnyAsync(o => o.Scope == SettingOverride.ServerScope && o.Key == enabled))
                .ShouldBeFalse("a failed batch stores none of its keys");
            var after = await db.SettingOverrides.AsNoTracking().SingleAsync(o => o.Id == mode.Id);
            (after.Value, after.Revision, after.Deleted).ShouldBe(("fast", mode.Revision, false));
            (await db.SettingOverrideRevisions.AsNoTracking().CountAsync(r => r.OverrideId == mode.Id && r.Revision > mode.Revision))
                .ShouldBe(1, "only the concurrent writer's revision follows Mode's");
            factory.Services.GetRequiredService<IConfiguration>()[enabled].ShouldBe("true");
        }
        finally
        {
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.SettingOverrideRevisions.Where(r => r.OverrideId == mode.Id && r.Revision > mode.Revision).ExecuteDeleteAsync();
                var stray = await db.SettingOverrides.Where(o => o.Scope == SettingOverride.ServerScope && o.Key == enabled).Select(o => o.Id).ToListAsync();
                await db.SettingOverrideRevisions.Where(r => stray.Contains(r.OverrideId)).ExecuteDeleteAsync();
                await db.SettingOverrides.Where(o => stray.Contains(o.Id)).ExecuteDeleteAsync();
            }

            (await client.DeleteAsync($"/api/settings/overrides?key={Uri.EscapeDataString(Mode)}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    /// <summary>
    /// CARD-2543 (Review a36f95a7 D-1): a batch takes at most <see cref="SettingOverrideEndpoints.MaxBatchSize"/> keys. A batch of
    /// exactly that many clears of keys with no override passes the size check and has nothing to clear (404); one more is refused (400).
    /// </summary>
    [Test]
    public async Task C2543_a_batch_of_more_than_100_keys_is_refused()
    {
        using var client = factory.CreateClient();
        object Clears(int count) => new
        {
            overrides = Enumerable.Range(0, count).Select(i => new { key = $"{Section}:Bulk:{i}", value = (string?)null }).ToArray(),
        };

        SettingOverrideEndpoints.MaxBatchSize.ShouldBe(100);
        var full = await client.PutAsJsonAsync("/api/settings/overrides", Clears(100));
        full.StatusCode.ShouldBe(HttpStatusCode.NotFound, await full.Content.ReadAsStringAsync());

        var over = await client.PutAsJsonAsync("/api/settings/overrides", Clears(101));
        over.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        Text(await Json(over), "detail")!.ShouldContain("at most 100 overrides");
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public sealed class Probe
    {
        public string Mode { get; set; } = "";

        /// <summary>CARD-2543: a list of rows with two required fields.</summary>
        public List<ProbeRow> Rows { get; set; } = [];
    }

    public sealed class ProbeRow
    {
        public string? Name { get; set; }

        public string? Query { get; set; }
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        /// <summary>CARD-2496: the server's service collection, read after the host is built.</summary>
        public IServiceCollection? Collection { get; private set; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services => Collection = services);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [Section + ":Enabled"] = "true",
            }));
            builder.ConfigureServices((context, services) => services.AddOptions<Probe>().Bind(context.Configuration.GetSection(Section))
                .Validate(probe => probe.Mode != "broken", "Mode cannot be broken.")
                .Validate(probe => probe.Rows.All(r => !string.IsNullOrEmpty(r.Name) && !string.IsNullOrEmpty(r.Query)),
                    "Every row needs a Name and a Query."));
        }
    }
}
