namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #235: the team home (<c>TeamHome</c> section; docs/features/017-team-home/design.md): who counts as an operator,
/// GitHub team sync and Web Push.
/// </summary>
public sealed class TeamHomeSettings
{
    public const string Section = "TeamHome";

    /// <summary>Logins that see the Fleet group (Attention) in Needs me, besides users flagged as operators. The seeded admin always does.</summary>
    public List<string> Operators { get; set; } = [];

    public TeamSyncSettings TeamSync { get; set; } = new();

    public WebPushSettings Push { get; set; } = new();

    public FlowSettings Flows { get; set; } = new();

    public ScreensSettings Screens { get; set; } = new();

    /// <summary>GitHub #239: environments, deployments, promotions, test runs and health watches after merge.</summary>
    public AfterMergeSettings AfterMerge { get; set; } = new();
}

/// <summary>GitHub #239 (team home phase 5): what happens after merge, per repo, from the flows' environment stages.</summary>
public sealed class AfterMergeSettings
{
    /// <summary>Off: no environment sync, no polling, no health watches, no promotion or rollback items; the report endpoints refuse.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the sweep runs (ship merged changes, work out reaches, open promotions, run queued Antiphon deploys).</summary>
    public int SweepSeconds { get; set; } = 60;

    /// <summary>How often environments are re-read from the flows at each repo's default branch.</summary>
    public int EnvironmentSyncMinutes { get; set; } = 10;

    /// <summary>How often a CI environment with <c>source: github</c> lists its GitHub deployments.</summary>
    public int GitHubPollSeconds { get; set; } = 300;

    /// <summary>How often a watched deployment's health URL is probed.</summary>
    public int HealthProbeSeconds { get; set; } = 60;

    /// <summary>Failed probes in a row that make a regression (and propose a rollback).</summary>
    public int FailuresToRegress { get; set; } = 3;

    /// <summary>An Antiphon deployer's command is stopped after this long and the deployment fails.</summary>
    public int DeployTimeoutMinutes { get; set; } = 60;

    /// <summary>Merged changes this recent are tracked into environments.</summary>
    public int LookbackDays { get; set; } = 30;

    /// <summary>"Reached production" and "a check failed on my change" items show this long unless dismissed.</summary>
    public int NoticeDays { get; set; } = 7;

    /// <summary>
    /// The secret GitHub signs <c>deployment_status</c> webhooks with (<c>X-Hub-Signature-256</c>) for
    /// <c>POST /api/deployments/github</c>. Empty: that endpoint answers 404.
    /// </summary>
    public string? WebhookSecret { get; set; }
}

/// <summary>
/// GitHub #238: screens (<c>TeamHome:Screens</c>; docs/features/017-team-home/design.md D7). A repo opts in with
/// <c>.antiphon/screens.yaml</c>, read at the PR head; its command builds Storybook at the base and the head in a checkout of the repo
/// (a project's local checkout), screenshots the stories the change affects and diffs them. Runs one at a time and never blocks.
/// </summary>
public sealed class ScreensSettings
{
    /// <summary>Queue screens runs for open PRs whose repo has <c>.antiphon/screens.yaml</c>. Off: no runs, no Screens items.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Where runs keep their screenshots and Storybook builds. Unset: <c>screens</c> under the system temp folder's <c>antiphon</c>.</summary>
    public string? ArtifactsRoot { get; set; }

    /// <summary>How often the sweep looks for new PR heads to capture and starts the next queued run.</summary>
    public int SweepSeconds { get; set; } = 60;

    /// <summary>The most a run's command may take before it is stopped (screens.yaml <c>timeout</c> may lower it).</summary>
    public int TimeoutMinutes { get; set; } = 30;

    /// <summary>Runs older than this are deleted with their files (the newest run of an open PR is kept).</summary>
    public int KeepDays { get; set; } = 14;

    /// <summary>
    /// The completion chain that writes the visual check's note from the run's diffs and control findings. Empty: the rule's note
    /// (what changed, and each overlapping or clipped control the head introduced).
    /// </summary>
    public string NoteChain { get; set; } = "completions-cheap";

    /// <summary>
    /// Logins that opted in to UI items in Needs me (a run with changed screens they have not looked at). A flow's UI stage approvers
    /// get them too.
    /// </summary>
    public List<string> NeedsMeLogins { get; set; } = [];

    /// <summary>
    /// GitHub #240: the completion chain that scores each scenario step's screenshot 1 to 5 for simple and obvious (with the picture when
    /// the chain's dialect takes pictures). Empty: the rule's scores from the measurements.
    /// </summary>
    public string ScoreChain { get; set; } = "completions-cheap";

    /// <summary>GitHub #240: keep a scenario book (screens.yaml <c>book</c>) for repos with a screens run in this many days.</summary>
    public int BookLookbackDays { get; set; } = 30;
}

/// <summary>
/// GitHub #237: named flows (<c>TeamHome:Flows</c>; docs/features/017-team-home/design.md D5, D6, D16). Flows are read from
/// <see cref="Directory"/> (the instance layer), the org and team review bundles' <c>flows/</c> folders and the repo's
/// <c>.antiphon/flows/</c> at the base SHA. With none anywhere every change gets the built-in flow (build, code, merge).
/// </summary>
public sealed class FlowSettings
{
    /// <summary>Classify changes and keep their stage strips current. Off: no strip, no Team flow counts, no architecture items.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The instance layer: a folder on the server holding <c>&lt;name&gt;.yaml</c> flow files. Unset: no instance layer.</summary>
    public string? Directory { get; set; }

    /// <summary>
    /// The completion chain the intake agent uses to pick a flow (D16). When it is not configured (or fails) the flows' <c>match</c>
    /// hints pick, and an unsure pick takes the <c>default: true</c> flow; the reason recorded says which.
    /// </summary>
    public string ClassifierChain { get; set; } = "completions-cheap";

    /// <summary>
    /// The completion chain that writes the recorded agent architecture review (D6) when no <c>require-person</c> rule matches. When
    /// it is not configured the review is recorded by rule, saying no model read the plan.
    /// </summary>
    public string ArchitectureChain { get; set; } = "completions-cheap";

    /// <summary>How often the sweep classifies new changes, re-reads overrides and refreshes stage positions.</summary>
    public int SweepSeconds { get; set; } = 60;

    /// <summary>How often one open PR's labels (a <c>flow:&lt;name&gt;</c> override) and files are read again.</summary>
    public int RecheckMinutes { get; set; } = 5;

    /// <summary>Flows read for one repo commit are kept this long.</summary>
    public int CacheMinutes { get; set; } = 10;
}

/// <summary>
/// GitHub #235: GitHub organisation teams and memberships synced into <c>Teams</c>/<c>TeamMemberships</c> (review-engine
/// design section 12). Off until <see cref="Organization"/> is set. Membership webhooks (<c>membership</c>, <c>team</c>,
/// <c>organization</c>) request a sync at once; otherwise it runs every <see cref="IntervalHours"/> with conditional requests.
/// </summary>
public sealed class TeamSyncSettings
{
    /// <summary>The GitHub organisation to sync; null or blank turns the sync off.</summary>
    public string? Organization { get; set; }

    /// <summary>
    /// A repository in the organisation (<c>org/repo</c>) whose code-host binding (its <c>Review:CodeHosts</c> host: GitHub
    /// App installation or token) reads the teams; null uses <c>org/.github</c> on the default GitHub host. The App needs the
    /// "Members: read" organisation permission.
    /// </summary>
    public string? Repository { get; set; }

    public int IntervalHours { get; set; } = 24;

    /// <summary>Most teams read per sync (a guard against a runaway organisation).</summary>
    public int MaxTeams { get; set; } = 500;
}

/// <summary>
/// GitHub #235: Web Push (VAPID) for Needs me. The server sends a payload-less push when a person's Needs me count grows;
/// the service worker then reads <c>/api/needs-me</c> and shows the notification. Keys are generated on first use and kept in
/// <see cref="KeyPath"/> unless <see cref="PublicKey"/>/<see cref="PrivateKey"/> are configured.
/// </summary>
public sealed class WebPushSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>VAPID subject (a mailto: or https: URL identifying this instance to push services).</summary>
    public string Subject { get; set; } = "mailto:antiphon@localhost";

    /// <summary>Base64url uncompressed P-256 public key; with <see cref="PrivateKey"/>, overrides the generated pair.</summary>
    public string? PublicKey { get; set; }

    /// <summary>Base64url P-256 private scalar (32 bytes).</summary>
    public string? PrivateKey { get; set; }

    /// <summary>Where generated keys are kept; null uses <c>%LOCALAPPDATA%/Antiphon/web-push-vapid.json</c>.</summary>
    public string? KeyPath { get; set; }

    /// <summary>How often each subscribed person's Needs me count is checked.</summary>
    public int CheckSeconds { get; set; } = 60;
}
