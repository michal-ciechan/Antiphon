using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// One configuration guide (GitHub #241): what it sets up (<see cref="Summary"/>), when you need it (<see cref="When"/>), and a
/// Markdown body with examples. <see cref="RepoScoped"/> guides take a repo, so their copy prompt carries what Antiphon knows about it.
/// </summary>
public sealed record ConfigGuide(string Id, string Title, string Summary, string When, bool RepoScoped, string Body);

/// <summary>One example in a guide: a fenced block whose info string names the file it is, such as <c>yaml file=.antiphon/screens.yaml</c>.</summary>
public sealed record ConfigGuideExample(string Guide, string File, string Text);

/// <summary>
/// GitHub #241: the configuration guides, beside the BYOA usage guides (<see cref="ByoaGuides"/>). Served as Markdown at
/// <c>/byoa/{id}.md</c> and <c>GET /api/byoa/guides/{id}</c>, listed on the Guides page (<c>/guides</c>, <c>GET /api/guides</c>), and
/// copied into a person's own coding agent with what Antiphon knows about their repo (<c>GET /api/guides/{id}/prompt</c>). Every
/// example names its file, and ConfigGuideExamplesTests parses each with the real parser, so a format change breaks the build rather than
/// leaving a guide wrong. <c>{{BASE_URL}}</c> is filled with the address the guide was fetched from.
/// </summary>
public static partial class ConfigGuides
{
    public const string Common = """
        ## How to use this guide

        You are a coding agent helping one person configure Antiphon, the self-hosted control plane for AI agents and code review
        at {{BASE_URL}}. Most configuration is files in their repository, read from the default branch, so:

        - Edit what is there. Read the repo's existing `.antiphon/` files first and change only what the person asked for.
        - Check the result before you push. `POST {{BASE_URL}}/api/config/check` with
          `{ "file": "<its path in the repo>", "text": "<the whole file>" }` reads a flow file, `.antiphon/screens.yaml` or
          `.antiphon/review/policy.yaml` with the reader Antiphon uses and answers `{ ok, problems, warnings, read }`. A file with a
          problem is not used. Fix every problem before you finish; `read` says what Antiphon understood.
        - Open it as a pull request on a new branch, with a description that says what changed and why. Do not push to the
          default branch.
        - Never write a secret (a key, a token, a password) into a file, a commit or your output. Settings that hold secrets are
          set by an operator on the server, not in the repo.
        - If the person gave you a BYOA key, send it in `X-Antiphon-Api-Key` (from the `ANTIPHON_API_KEY` environment
          variable); see {{BASE_URL}}/byoa/index.md. Any key may check a file; reading a repo's flows, environments and screens
          needs `reviews.read`. Where Antiphon asks no one to sign in, no key is needed.
        """;

    public static IReadOnlyList<ConfigGuide> All { get; } =
    [
        new("get-started", "Get started",
            "What Antiphon is, and the three things on the home page: Needs you, My changes and My work in flight.",
            "Your first day: read it before anything else.", false, """
            # Configuration guide: get started

            Antiphon watches your team's changes from the first card to production. It reviews pull requests with agents, keeps a
            flow of stages for each change (architecture, UI, code review, merge, environments) and tells each person what is
            waiting on them.

            ## The home page

            Open {{BASE_URL}}/. You are signed in with GitHub; your login and teams are at the top.

            - **Needs you**: everything waiting on you, by what you have to do, oldest first. Review gates on your pull requests,
              architecture approvals, questions from agents, decisions on your cards, promotions and rollbacks. Each row has its
              action inline (Approve, Answer, Take, Decide). The lens switches between Me, My team and Everyone.
            - **My changes**: your open pull requests, with the stage each one is at, who it waits on, open findings and failed
              checks. "Send agent to fix" hands the findings to an agent.
            - **My work in flight**: the cards and agent tasks you own.
            - **Team flow**: your team's changes counted at each stage of their flow.

            The Needs you count in the menu is on every page. "Notify me" turns on a push for each new item.

            The same answers as JSON: `GET {{BASE_URL}}/api/needs-me`, `GET {{BASE_URL}}/api/my-changes`, `GET {{BASE_URL}}/api/me`.

            ## What to set up next

            | You want | Guide |
            |---|---|
            | Antiphon on your repo | {{BASE_URL}}/byoa/add-a-repo.md |
            | Your own stages and approvers | {{BASE_URL}}/byoa/flows.md |
            | Screenshots of UI changes | {{BASE_URL}}/byoa/screens.md |
            | Environments after merge | {{BASE_URL}}/byoa/after-merge.md |
            | Teams and operators | {{BASE_URL}}/byoa/teams-and-people.md |
            | Pings in Slack, Telegram or the browser | {{BASE_URL}}/byoa/notifications.md |
            | Agents with your own keys | {{BASE_URL}}/byoa/agents-and-runners.md |
            """),

        new("add-a-repo", "Add a repo",
            "Connect GitHub, have Antiphon follow a repo's pull requests, and add the repo's review layer (.antiphon/review/).",
            "When Antiphon does not show your repo yet, or reviews none of its pull requests.", true, """
            # Configuration guide: add a repo

            ## 1. Antiphon can read the repo

            An operator connects GitHub once for the instance (a GitHub App, under `Review:CodeHosts`). If the App is not installed
            on your repo's organisation, ask them to add the repo to the installation. Antiphon cannot see a repo the App cannot
            read.

            ## 2. Antiphon follows its pull requests

            In Antiphon, open **Review runs**, then **Repos** ({{BASE_URL}}/reviews/repos). The **Seen** tab lists repositories
            that sent events. Enroll yours, then open its **Repo rule** to choose when reviews start (every PR, or only PRs with a
            label). Repos enrolled in the server's configuration (`Review:Polling:Repos`) are read-only there.

            The same as API calls: `GET {{BASE_URL}}/api/review-triggers/repos` lists them, and
            `PUT {{BASE_URL}}/api/review-triggers/repos/{repositoryId}/enrollment` enrolls one (someone with write access to the repo).

            ## 3. The repo's review layer

            Files under `.antiphon/review/` tune the review for this repo. They are read at each pull request's base, so a PR
            cannot change the rules it is reviewed by. Start with the policy file:

            ```yaml file=.antiphon/review/policy.yaml
            # How strict the review is for this repo. Later layers (this file) win over the instance and team defaults.
            policy:
              approval:
                blockAtLeast: major        # findings at or above this severity block approval
            policyPaths:
              - match: ["services/payments/**"]
                name: payments
                reason: Money moves here; a person decides
                policy:
                  approval:
                    blockAtLeast: minor
            ```

            ## 4. Check it

            - Before you push: `POST {{BASE_URL}}/api/config/check` with
              `{ "file": ".antiphon/review/policy.yaml", "text": "<the whole file>" }` must list no problems. It layers the file
              over this instance's policy as a review does, so a value a review would leave out is a problem here.
            - Open a small pull request. A review run appears on {{BASE_URL}}/reviews within a few minutes, and the change shows
              on the home page under My changes for its author.
            - The run's Policy tab shows the policy it used and the layer each value came from.

            Next: give the repo its own stages with {{BASE_URL}}/byoa/flows.md.
            """),

        new("flows", "Flows",
            "The stages a change goes through in this repo (.antiphon/flows/*.yaml): architecture, UI, code review and merge, with approvers and when each applies.",
            "When the built-in flow (build, code review, merge) does not match how your team works, or some changes need a person's approval.",
            true, """
            # Configuration guide: flows

            A flow is the list of stages a change goes through. Antiphon picks one flow for each change, pins it, and shows the
            change's place in it as a strip on the change page, the review run, My changes and the card. In order: a
            `flow:<name>` label, the `/antiphon flow <name>` command, the card's flow; else the intake agent picks, reading each
            flow's `match` hints (with no intake agent configured, the hints alone decide); else the default.

            With no flow file, the built-in flow applies: build, code review, merge.

            ## The file

            One file per flow: `.antiphon/flows/<name>.yaml`, where `<name>` is the flow's `name`. Mark one `default: true`.

            ```yaml file=.antiphon/flows/default.yaml
            name: default
            default: true
            description: Most changes.
            match:                        # hints for the intake agent; a flow:<name> label always wins
              paths: ["src/**"]
            stages:
              - build
              - id: architecture
                review: architecture
                when:                     # the stage applies only to these changes; others skip it
                  size: ">400 lines"
                require-person:           # these need a person's approval; the rest get an agent review
                  paths: ["src/Payments/**", "migrations/**"]
                otherwise: agent
                approvers: { team: payments-core }
                sla: 1d
              - id: ui
                review: ui
                when:
                  paths: ["client/**"]
                advisory: true            # shown, never blocks
              - id: code
                review: code
              - merge
            ```

            A second flow for urgent fixes, chosen with the `flow:hotfix` label:

            ```yaml file=.antiphon/flows/hotfix.yaml
            name: hotfix
            description: Production fixes; code review only.
            match:
              labels: ["hotfix"]
              branches: ["hotfix/*"]
            stages: [build, code, merge]
            ```

            ## Fields

            | Field | Meaning |
            |---|---|
            | `name`, `default`, `description` | The flow's name (the file name), whether it is the default, a line for people |
            | `match` | Hints: `paths`, `labels`, `branches`, `title` |
            | `stages` | In order. A stage can be just its id (`build`, `merge`) |
            | `id`, `name` | The stage's id and label |
            | `review` | `architecture`, `ui` or `code` |
            | `when` | `paths`, `labels`, `branches`, `size` (`">600 lines"`): the stage applies only then |
            | `require-person` | The same keys: these changes wait on a person's approval |
            | `otherwise: agent` | Other changes get a recorded agent architecture review |
            | `approvers` | `team`/`teams`, `user`/`users` (`"@login"`) |
            | `sla` | `30m`, `4h`, `2d`: how long before it shows as due |
            | `advisory` | `true`: shown, never blocks |
            | `environment`, `promote`, `rollback` | Where a merged change goes: see {{BASE_URL}}/byoa/after-merge.md |

            How the rules work:

            - `when` and `require-person` match when any one of their parts does: a changed path matches a glob, the change has
              one of the labels, its branch matches, or its size is in range. `size` takes `">400 lines"`, `">=400 lines"`,
              `"<50 lines"` or `"<=50 lines"`.
            - A stage whose `when` does not match is skipped, so `require-person` is only looked at for a stage that applies. To
              send every change in some paths to a person, leave `when` out and put the paths in `require-person`.
            - `require-person` is read on an `architecture` stage: matching changes wait on the approvers, the others get a
              recorded agent review. `otherwise: agent` says so; it is the only value and also what happens without it.
            - A stage with no `review` is shown from what Antiphon sees of the change: `shape` (also `plan`, `design`, `spec`),
              `build` (also `implement`, `develop`, `work`) and `merge` (also `land`). Any other id counts as passed once a
              later stage has started.
            - `match` is optional; with one flow, leave it out. A team in `approvers` is its slug (`payments-core`) or
              `org/team`.

            An unknown key, a wrong type or an unknown review kind is a problem, and a flow with a problem is not used (the
            default applies instead).

            ## Check it

            Before you push, send each flow file you wrote to `POST {{BASE_URL}}/api/config/check` with
            `{ "file": ".antiphon/flows/<name>.yaml", "text": "<the whole file>" }`. `problems` must be empty, and `read` lists the
            stages Antiphon understood. It needs no push and no commit.

            Once the branch is pushed, `GET {{BASE_URL}}/api/flows?repo=<owner/name>&sha=<the commit>` lists the flows Antiphon reads
            at that commit, layer by layer, with every problem, including those between files (two flows marked `default: true`).
            Without `sha` it reads the default branch. `problems` must be empty.
            """),

        new("screens", "Screens",
            "Screenshots of the stories a pull request changes, before and after, with a layout check (.antiphon/screens.yaml and Storybook), and the scenario book.",
            "When your repo has a web client with Storybook and you want reviewers to see what users will see.", true, """
            # Configuration guide: screens

            For each pull request that changes the web client, Antiphon builds Storybook at the base and the head, screenshots the
            stories the change affects at each viewport, diffs them and flags overlapping, clipped or squeezed controls. The change
            page's Screens tab shows them; reviewers pin comments to a region and send them to the agent. It is advisory: nothing
            waits on it.

            ## What the repo needs

            - Storybook (`.storybook/` and a `storybook` dev dependency) in the folder you name as `workdir`.
            - Stories that render without a network: seed their data in the story.
            - The capture script: copy `client/scripts/screens-capture.mjs` and `client/scripts/screens-lib.mjs` from Antiphon's
              repository into the workdir's `scripts/`, with `playwright-core` as a dev dependency. It uses the Edge or Chrome
              installed on the Antiphon host; no browser download.

            ## The file

            ```yaml file=.antiphon/screens.yaml
            workdir: client                       # the folder holding package.json and .storybook
            command: node scripts/screens-capture.mjs
            stories: "src/**/*.stories.{ts,tsx}"
            viewports:
              - { name: desktop, width: 1440, height: 900 }
              - { name: phone, width: 390, height: 844 }
            max-stories: 40                       # the most stories captured per pull request
            timeout: 25m
            book: true                            # the scenario book: src/scenarios/**/*.stories.{ts,tsx}
            ```

            It is read at the pull request's base, so a PR cannot change the command it runs; a new file takes effect for PRs
            opened after it is merged.

            ## The scenario book

            With `book: true` (or a glob of story files), Antiphon screenshots every scenario story at the default branch head
            when the workdir changes, scores each step 1 to 5 for how simple and obvious it is, and shows the book on
            {{BASE_URL}}/scenarios. A scenario story sets `parameters.scenario` to `{ job, jobTitle, step, stepTitle, person, goal }`.
            A pull request that makes a step score lower gets a flagged finding.

            ## Check it

            - Before you push: `POST {{BASE_URL}}/api/config/check` with `{ "file": ".antiphon/screens.yaml", "text": "<the whole file>" }`
              must list no problems.
            - `GET {{BASE_URL}}/api/screens?repo=<owner/name>&pr=<number>` shows a PR's run and why it was skipped, if it was.
            - `POST {{BASE_URL}}/api/screens/run` with `{ "repo": "<owner/name>", "prNumber": <n> }` runs it again by hand.
            - `GET {{BASE_URL}}/api/scenarios?repo=<owner/name>` shows the book.
            """),

        new("after-merge", "After merge",
            "Environments, deployers, promotions and health watches, and how CI reports deployments and test runs (GitHub Deployments, the webhook, the report routes).",
            "When you want to see where a merged change is (dev, beta, production), gate promotions, or get a rollback proposed.", true, """
            # Configuration guide: after merge

            An environment is a flow stage with an `environment` key, after `merge`. Antiphon reads them from the repo's flows at
            the default branch and shows them on the home page's Environments pane and on each release.

            ## The stages

            ```yaml file=.antiphon/flows/default.yaml
            name: default
            default: true
            description: From build to production.
            stages:
              - build
              - id: code
                review: code
              - merge
              - id: dev
                environment:
                  github-environment: Development   # the GitHub Deployments environment (default: the stage id)
              - id: e2e
                name: End to end
                environment:
                  kind: lane                        # a test profile run on a pinned SHA, not a deploy
                  profile: e2e                      # the test run name that counts
              - id: production
                environment:
                  url: https://widgets.example.com
                  watch: 30m                        # watch health this long after each deploy
                  health: { url: https://widgets.example.com/health, status: 200, contains: ok }
                  production: true
                promote:                            # a person approves each release into production
                  approvers: { team: release }
                  checks: [e2e]                     # test runs that must have passed on the SHA
                rollback: propose                   # a regression proposes a rollback; a person confirms it
            ```

            | Key | Meaning |
            |---|---|
            | `deployer` | `ci` (default: your CI deploys, Antiphon records it) or `antiphon` (Antiphon runs `command`) |
            | `source` | For `ci`: `github` (poll GitHub Deployments, default) or `api` (only what you report) |
            | `command`, `rollback-command` | For `antiphon`: run in the project's checkout with `ANTIPHON_DEPLOY_SHA` and friends |
            | `kind: lane`, `profile` | A test lane instead of a deploy |
            | `url`, `watch`, `health`, `soak` | Where it runs and how its health is watched |
            | `production` | The production environment (default: the last one) |
            | `promote` | `approvers`, `checks`, `soak`: a gate into this environment |
            | `rollback` | `propose` (default when watched) or `none` |

            ## Reporting from CI

            - **GitHub Deployments**: with `source: github` nothing else is needed; Antiphon polls them. For changes at once,
              point a `deployment_status` webhook at `POST {{BASE_URL}}/api/deployments/github` (an operator sets the secret).
            - **Any CI**: `POST {{BASE_URL}}/api/deployments` with `{ "repo", "environment", "sha", "status" }` (`queued`, `running`,
              `succeeded`, `failed`), and the same `externalId` to update it.
            - **Test runs**: `POST {{BASE_URL}}/api/test-runs` with `{ "repo", "name", "sha", "status" }` (`running`, `passed`,
              `failed`). A run named like a lane's profile counts for that lane.
            - **A gated deploy job** asks `GET {{BASE_URL}}/api/promotions/gate?repo=&environment=&sha=` and deploys once it says
              approved.

            The report routes take the operator token header (for CI), or a signed-in person with `reviews.write`.

            ## Check it

            - Before you push: `POST {{BASE_URL}}/api/config/check` with each flow file you changed
              (`{ "file": ".antiphon/flows/<name>.yaml", "text": "<the whole file>" }`) must list no problems; environment keys are
              checked there.
            - Once pushed: `GET {{BASE_URL}}/api/flows?repo=<owner/name>&sha=<the commit>` must list no problems.
            - `GET {{BASE_URL}}/api/environments?repo=<owner/name>` lists the environments Antiphon read, in flow order, with the
              latest deployment and test run.
            """),

        new("teams-and-people", "Teams and people",
            "GitHub team sync, an operator's include and exclude overrides, and who is an operator.",
            "When team lenses, team approvers or the review list's team sections do not know your teams, or someone needs operator rights.",
            false, """
            # Configuration guide: teams and people

            ## Teams come from GitHub

            An operator names the GitHub organisation (`TeamHome:TeamSync:Organization` on the server). Antiphon reads its teams and
            members every day, and within seconds of a team or membership webhook. A team is known as `slug` and `org/slug`, so a
            flow's `approvers: { team: payments-core }` and the Needs you list's My team lens both find it.

            - See them: the "Waiting for" sections of the review list ({{BASE_URL}}/reviews) or `GET {{BASE_URL}}/api/teams`.
            - Sync now (operators): `POST {{BASE_URL}}/api/teams/sync`.
            - Override one membership (operators): `PUT {{BASE_URL}}/api/teams/{key}/members/{login}` with
              `{ "override": "Include", "reason": "..." }` or `"Exclude"` (null clears it). An override survives every sync; GitHub
              decides the rest.

            ## People and operators

            Everyone who signs in gets a person record from their GitHub login. Operators see stuck machines in Needs you and get
            unowned decisions and questions. Operators are the instance's admin, the logins in `TeamHome:Operators`, and anyone an
            operator marks: `PUT {{BASE_URL}}/api/people/{login}/operator` with `{ "isOperator": true }`. `GET {{BASE_URL}}/api/people`
            lists everyone.

            ## Check it

            `GET {{BASE_URL}}/api/me` says who you are, your teams and whether you are an operator.
            """),

        new("notifications", "Notifications",
            "Browser push for new Needs you items, linked Slack and Telegram accounts, quiet hours and digests.",
            "When you want to hear about what needs you without keeping Antiphon open.", false, """
            # Configuration guide: notifications

            ## In the browser

            On the home page, **Notify me** subscribes this browser. Each new Needs you item then raises one notification that opens
            it. On a phone, add Antiphon to the home screen first.

            ## In Slack or Telegram

            Open {{BASE_URL}}/inbox, then **How questions reach you**:
            - **Link a chat account** gives a one-time code (`POST {{BASE_URL}}/api/asks/links/code`). Send `/link <code>` to the
              Antiphon bot in Slack or Telegram. Asks then reach you there, and you can answer them in the chat.
            - `POST {{BASE_URL}}/api/asks/smoke-test` (signed in) sends you a test ask and reports each hop.
            - Pause or revoke a link at any time (`GET {{BASE_URL}}/api/asks/links` lists them).

            ## When

            Your preferences (`PUT {{BASE_URL}}/api/asks/preferences`, or the same page):
            - **Quiet hours** and your time zone: nothing is sent then; it waits.
            - **Digest**: one message every N minutes instead of one per ask.
            - **Findings on your pull requests**: as asks, digest only, or off, with your own cap and lowest severity.

            ## Check it

            `GET {{BASE_URL}}/api/asks/preferences` shows what is set.
            """),

        new("agents-and-runners", "Agents and runners",
            "BYOA keys for your own agent, runners on other machines, and the credentials agents use.",
            "When you want your own coding agent to act in Antiphon for you, or an operator is adding machines or model credentials.", false,
            """
            # Configuration guide: agents and runners

            ## Your own agent (BYOA)

            Bring your own agent: Claude Code, Codex or any tool that can call HTTP, acting as you.
            - Make a key under your user menu, **BYOA keys** ({{BASE_URL}}/byoa/keys). Choose only the scopes it needs and an
              expiry. The key is shown once; put it in the agent's environment as `ANTIPHON_API_KEY`, never in a file or a prompt.
            - Point the agent at {{BASE_URL}}/byoa/index.md. The usage guides there cover reviews, cards and agents, experiments
              and schedules.
            - The BYOA button on any page copies that page's context for your agent. It adds a short-lived key only when you ask.
            - `GET {{BASE_URL}}/api/byoa/me` tells the agent which key it holds and what it may do.

            ## Runners (operators)

            A runner is a machine that runs agent sessions for this instance. Each one phones home and shows on {{BASE_URL}}/hosts
            with its load and budget (`GET {{BASE_URL}}/api/hosts`). Set how many sessions a host may run with
            `PUT {{BASE_URL}}/api/hosts/{hostId}/budget`.

            ## Credentials (operators)

            Credentials never go in a repo. People add their own or their team's LLM keys under the user menu, **LLM credentials**
            ({{BASE_URL}}/credentials): each is stored encrypted, shown once, and chosen by its profile name (`cred:<id>`) in a run,
            a repo policy or a trigger. The GitHub App's key is a server secret (`Review:Secrets`), set by an operator.
            """),
    ];

    public static ConfigGuide? Find(string? id) =>
        All.FirstOrDefault(g => string.Equals(g.Id, (id ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));

    private static string Lf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>The guide as Markdown with <c>{{BASE_URL}}</c> filled and the common block after the title.</summary>
    public static string Render(ConfigGuide guide, string baseUrl)
    {
        // A Windows checkout (text=auto) gives the raw literals CRLF; the guides are served with LF only.
        var body = Lf(guide.Body).TrimEnd();
        var firstBreak = body.IndexOf('\n');
        var title = firstBreak < 0 ? body : body[..firstBreak];
        var rest = firstBreak < 0 ? string.Empty : body[(firstBreak + 1)..].TrimStart('\n');
        var text = title + "\n\n" + guide.Summary + "\n\n" + Lf(Common) + "\n\n" + rest;
        return text.Replace(ByoaGuides.BaseUrlPlaceholder, baseUrl.TrimEnd('/'), StringComparison.Ordinal).TrimEnd() + "\n";
    }

    /// <summary>Every example in the guides: the fenced blocks whose info string names a file (<c>```yaml file=...</c>).</summary>
    public static IReadOnlyList<ConfigGuideExample> Examples() =>
        All.SelectMany(g => ExampleBlock().Matches(Lf(g.Body))
            .Select(m => new ConfigGuideExample(g.Id, m.Groups["file"].Value, m.Groups["text"].Value))).ToList();

    [GeneratedRegex(@"^```\w*[ \t]+file=(?<file>\S+)[ \t]*\n(?<text>.*?)^```[ \t]*$", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ExampleBlock();
}
