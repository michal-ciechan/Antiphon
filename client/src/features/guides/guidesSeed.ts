import { QueryClient } from '@tanstack/react-query'
import { byoaKeys } from '../../api/byoa'
import { guideKeys, type GuideRepoDto, type GuideSetupDto, type GuideSetupItemDto, type GuideSummaryDto, type GuidesDto } from '../../api/guides'

/**
 * GitHub #241: the Guides page's data for stories (the scenario book's J9 walkthrough), so it renders with no network. The guides
 * mirror ConfigGuides.cs on the server; the Markdown is an excerpt of two of them.
 */

const BASE = 'https://antiphon.example'

function guide(id: string, title: string, summary: string, when: string, repoScoped: boolean): GuideSummaryDto {
  return { id, title, summary, when, repoScoped, markdownUrl: `${BASE}/byoa/${id}.md`, pagePath: `/guides/${id}` }
}

export const GUIDES: GuideSummaryDto[] = [
  guide('get-started', 'Get started', 'What Antiphon is, and the three things on the home page: Needs you, My changes and My work in flight.',
    'Your first day: read it before anything else.', false),
  guide('add-a-repo', 'Add a repo', "Connect GitHub, have Antiphon follow a repo's pull requests, and add the repo's review layer (.antiphon/review/).",
    'When Antiphon does not show your repo yet, or reviews none of its pull requests.', true),
  guide('flows', 'Flows',
    'The stages a change goes through in this repo (.antiphon/flows/*.yaml): architecture, UI, code review and merge, with approvers and when each applies.',
    "When the built-in flow (build, code review, merge) does not match how your team works, or some changes need a person's approval.", true),
  guide('screens', 'Screens',
    'Screenshots of the stories a pull request changes, before and after, with a layout check (.antiphon/screens.yaml and Storybook), and the scenario book.',
    'When your repo has a web client with Storybook and you want reviewers to see what users will see.', true),
  guide('after-merge', 'After merge',
    'Environments, deployers, promotions and health watches, and how CI reports deployments and test runs (GitHub Deployments, the webhook, the report routes).',
    'When you want to see where a merged change is (dev, beta, production), gate promotions, or get a rollback proposed.', true),
  guide('teams-and-people', 'Teams and people', "GitHub team sync, an operator's include and exclude overrides, and who is an operator.",
    "When team lenses, team approvers or the review queue's Teams view do not know your teams, or someone needs operator rights.", false),
  guide('notifications', 'Notifications', 'Browser push for new Needs you items, linked Slack and Telegram accounts, quiet hours and digests.',
    'When you want to hear about what needs you without keeping Antiphon open.', false),
  guide('agents-and-runners', 'Agents and runners', 'BYOA keys for your own agent, runners on other machines, and the credentials agents use.',
    'When you want your own coding agent to act in Antiphon for you, or an operator is adding machines or model credentials.', false),
]

/** The repos an operator sees: one on the built-in flow, one with its own flows, environments and screens, one with a broken flow. */
export const REPOS: GuideRepoDto[] = [
  { repo: 'lumen/widgets', flows: 'builtin', flowProblem: null, environments: 0, screens: false },
  { repo: 'lumen/payments', flows: 'declared', flowProblem: null, environments: 3, screens: true },
  { repo: 'lumen/ledger', flows: 'declared', flowProblem: "hotfix.yaml: unknown key 'stage'", environments: 0, screens: false },
]

const COMMON = [
  '## How to use this guide',
  '',
  'You are a coding agent helping one person configure Antiphon, the self-hosted control plane for AI agents and code review',
  `at ${BASE}. Most configuration is files in their repository, read from the default branch, so:`,
  '',
  "- Edit what is there. Read the repo's existing `.antiphon/` files first and change only what the person asked for.",
  '- Check the result. Antiphon reports every problem in a file it reads (the routes below say where); a file with a',
  '  problem is not used, and the reason is shown. Fix every problem before you finish.',
  '- Open it as a pull request on a new branch, with a description that says what changed and why. Do not push to the',
  '  default branch.',
  '- Never write a secret (a key, a token, a password) into a file, a commit or your output.',
].join('\n')

export const MARKDOWN: Record<string, string> = {
  'add-a-repo': [
    '# Configuration guide: add a repo',
    '',
    GUIDES[1].summary,
    '',
    COMMON,
    '',
    '## 1. Antiphon can read the repo',
    '',
    'An operator connects GitHub once for the instance (a GitHub App). If the App is not installed on your repo\'s organisation,',
    'ask them to add the repo to the installation. Antiphon cannot see a repo the App cannot read.',
    '',
    '## 2. Antiphon follows its pull requests',
    '',
    `In Antiphon, open **Review runs**, then **Repos** (${BASE}/reviews/repos). The **Seen** tab lists repositories that sent`,
    'events. Enroll yours, then open its **Repo rule** to choose when reviews start (every PR, or only PRs with a label).',
    '',
    "## 3. The repo's review layer",
    '',
    'Files under `.antiphon/review/` tune the review for this repo. Start with the policy file:',
    '',
    '```yaml',
    'policy:',
    '  approval:',
    '    blockAtLeast: major        # findings at or above this severity block approval',
    '```',
    '',
    '## 4. Check it',
    '',
    `- Open a small pull request. A review run appears on ${BASE}/reviews within a few minutes.`,
    "- The run's Policy tab shows the policy it used and the layer each value came from.",
  ].join('\n'),
  flows: [
    '# Configuration guide: flows',
    '',
    GUIDES[2].summary,
    '',
    COMMON,
    '',
    'A flow is the list of stages a change goes through. With no flow file, the built-in flow applies: build, code review, merge.',
    '',
    '## The file',
    '',
    "One file per flow: `.antiphon/flows/<name>.yaml`, where `<name>` is the flow's `name`. Mark one `default: true`.",
    '',
    '```yaml',
    'name: default',
    'default: true',
    'stages:',
    '  - build',
    '  - id: architecture',
    '    review: architecture',
    '    when:',
    '      size: ">400 lines"',
    '    approvers: { team: payments-core }',
    '  - id: code',
    '    review: code',
    '  - merge',
    '```',
    '',
    '## Check it',
    '',
    `Before you push, send each flow file to \`POST ${BASE}/api/config/check\` with \`{ "file": ".antiphon/flows/<name>.yaml", "text": "<the whole file>" }\`. \`problems\` must be empty.`,
    '',
    `Once the branch is pushed, \`GET ${BASE}/api/flows?repo=<owner/name>&sha=<the commit>\` lists the flows Antiphon reads at that commit, with every problem.`,
  ].join('\n'),
}

/** GitHub #244: a Set up checklist item, for stories. */
export function setupItem(id: GuideSetupItemDto['id'], done: boolean, detail: string): GuideSetupItemDto {
  const titles = { repo: 'A repo followed', flows: 'Its own flows', notifications: 'Notifications on', byoa: 'A BYOA key made' }
  const guides = { repo: 'add-a-repo', flows: 'flows', notifications: 'notifications', byoa: 'agents-and-runners' }
  return { id, title: titles[id], done, detail, guidePath: `/guides/${guides[id]}` }
}

/** Every item done, so the checklist is hidden (the default for stories that are not about it). */
export const SETUP_DONE: GuideSetupDto = {
  items: [
    setupItem('repo', true, 'Antiphon follows 3 repos.'),
    setupItem('flows', true, 'lumen/payments has its own flows.'),
    setupItem('notifications', true, 'Browser push is on.'),
    setupItem('byoa', true, 'You made a BYOA key.'),
  ],
  dismissed: false,
}

/** Seeds the Guides page (and each guide's Markdown, and the home page's Set up checklist) into `client`. */
export function seedGuides(client: QueryClient, data: Partial<GuidesDto> = {}, setup: GuideSetupDto = SETUP_DONE): QueryClient {
  client.setQueryData(guideKeys.all, { guides: GUIDES, repos: REPOS, canSeeRepos: true, yourRepos: [], ...data } satisfies GuidesDto)
  client.setQueryData(guideKeys.setup, setup)
  for (const [id, text] of Object.entries(MARKDOWN)) client.setQueryData(byoaKeys.guide(id), text)
  return client
}
