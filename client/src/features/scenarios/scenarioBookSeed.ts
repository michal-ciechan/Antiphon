import type { ScenarioBookDto, ScenarioShotDto, ScenarioStepViewDto, ScreensRunDto } from '../../api/screens'
import { mock } from '../flows/screensSeed'

/** Story data for the scenario book: two jobs of the web console, scored, with a layout problem and a person's own score. */

const REPO = 'lumen/web-console'

/** "Made 3h ago" stays true whenever the story is opened. */
const ago = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()

export function bookRun(extra: Partial<ScreensRunDto> = {}): ScreensRunDto {
  return {
    id: 'book-7', repo: REPO, prNumber: 0, headSha: '9f2c1ab4e7d03c55', baseSha: '', status: 'done',
    reason: 'The Storybook project changed on main', note: null,
    noteBy: null, stories: 3, changed: 0, flagged: 1, storybookUrl: '#', createdAt: ago(190), startedAt: ago(189), finishedAt: ago(180),
    log: null, ...extra,
  }
}

function shot(id: string, viewport: 'desktop' | 'phone', simple: number, obvious: number, why: string,
  extra: Partial<ScenarioShotDto> = {}): ScenarioShotDto {
  const [width, height] = viewport === 'desktop' ? [1440, 900] : [390, 844]
  return {
    id, viewport, width, height, url: mock(420, 540, simple >= 4 ? '#2b8a3e' : '#e67700', viewport === 'desktop' ? 720 : 300), findings: [],
    storyUrl: '#',
    override: null, score: { simple, obvious, why, by: 'agent', baseSimple: null, baseObvious: null }, ...extra,
  }
}

function step(job: string, jobTitle: string, n: number, stepTitle: string, person: string, goal: string,
  shots: ScenarioShotDto[]): ScenarioStepViewDto {
  return {
    storyId: `scenarios-${job.toLowerCase()}--${n}`, title: `Scenarios/${job} ${jobTitle}`, name: `${n} ${stepTitle}`,
    scenario: { job, jobTitle, step: n, stepTitle, person, goal }, shots,
  }
}

const PAY = 'Find a payout that failed'
const EXPORT = 'Export the month for finance'

export const BOOK: ScenarioBookDto = {
  repo: REPO, repos: [REPO, 'lumen/payments-api'], run: bookRun(), pending: null,
  jobs: [
    {
      job: 'J1', title: PAY,
      steps: [
        step('J1', PAY, 1, 'Open the payouts list', 'Dana Ruiz (support lead)', 'See at once which of today\'s payouts failed', [
          shot('s1', 'desktop', 4, 5, 'Failed payouts are first and red; the filter row is not needed for this.'),
          shot('s2', 'phone', 2, 3, 'The status column is off screen, so a failed payout looks like any other.', {
            findings: [{ kind: 'overflow', element: 'table', other: '612 px wide on a 390 px screen', introduced: true, rect: null }],
          }),
        ]),
        step('J1', PAY, 2, 'Retry it', 'Dana Ruiz (support lead)', 'Send the payout again without paying twice', [
          shot('s3', 'desktop', 3, 2, 'Retry is behind a menu, and nothing says whether it could pay twice.', {
            override: { simple: 3, obvious: 4, note: 'The menu is on purpose: a retry is rare.', by: 'druiz', updatedAt: ago(1500) },
          }),
          shot('s4', 'phone', 4, 4, 'One card, one button.'),
        ]),
      ],
    },
    {
      job: 'J2', title: EXPORT,
      steps: [
        step('J2', EXPORT, 1, 'Pick the month and download', 'Kenji Sato (finance partner)', 'Get one file for November', [
          shot('s5', 'desktop', 5, 5, 'One question, one button.', { score: { simple: 5, obvious: 5, why: 'One question, one button.',
            by: 'rules', baseSimple: null, baseObvious: null } }),
          shot('s6', 'phone', 0, 0, '', { url: null, score: { simple: null, obvious: null, why: null, by: null, baseSimple: null,
            baseObvious: null },
            findings: [{ kind: 'render-error', element: 'story', other: 'months is undefined', introduced: true, rect: null }] }),
        ]),
      ],
    },
  ],
}

export const NO_BOOK: ScenarioBookDto = { repo: null, repos: [], run: null, jobs: [], pending: null }
