import type {
  ReviewIntakeAiDto,
  ReviewIntakeCandidateDto,
  ReviewIntakeConfidence,
  ReviewIntakePullRequestState,
  ReviewIntakeResolutionDto,
  ReviewIntakeStepDto,
  ReviewRunStatus,
  ReviewRunSummaryDto,
} from '../../../api/reviewEngine'
import { FAKE_PEOPLE, personName } from './seed'

/**
 * The fake's answer to `POST /api/review-runs/resolve`: a pure function from the typed text and the
 * runs the fake holds to a `ReviewIntakeResolutionDto`. It tries things in the server's order:
 *
 * 1. a pull request link on github.com,
 * 2. the same link on the configured GitHub Enterprise Server URL,
 * 3. shorthand (`owner/repo#12`, or `repo#12` when one known repo has that name),
 * 4. a folder path, or the name of a configured local repo,
 * 5. anything else goes to a small model with the known hosts, repos and recent runs. Here that is
 *    word matching against the runs' titles, branches, authors and repos.
 *
 * No latency and no state: `fakeReviewApi.resolveIntake` adds the delay (longer when a model was used).
 */

export const FAKE_GITHUB_URL = 'https://github.com'
/** The fake's configured GitHub Enterprise Server web root. */
export const FAKE_ENTERPRISE_URL = 'https://github.lumen.example'
export const FAKE_ENTERPRISE_SETTING = 'Review:CodeHosts:Hosts:github:BaseUrl'
export const FAKE_INTAKE_MODEL = 'haiku'
/** A pull request number from here up does not exist on the fake's code host. */
export const FAKE_MISSING_PR_FROM = 9000
/** The fake's stand-in for `origin`'s default branch: a local folder is compared with this. */
export const FAKE_COMPARE_TO = 'origin/master'

/** Repos the fake knows even before any run exists. */
export const FAKE_KNOWN_REPOS = ['lumen/antiphon', 'lumen/payments-api', 'lumen/web-portal']

export interface FakeLocalRepo {
  /** the configured name: what a Local run's `repo` carries */
  repo: string
  /** where it is on the server's machine */
  folder: string
  branch: string
  ahead: number
  behind: number
  uncommittedFiles: number
  /** commit subjects ahead of the compared branch, newest first */
  commits: string[]
  diff: { files: number; added: number; removed: number }
  /** what the model writes from the branch name, the commit messages and the diff summary */
  aiTitle: string
}

/** The local repos the fake server has configured (`Review:CodeHosts:Repos`, each with its path). */
export const FAKE_LOCAL_REPOS: FakeLocalRepo[] = [
  {
    repo: 'antiphon',
    folder: 'C:\\src\\antiphon',
    branch: 'review-intake-textbox',
    ahead: 4,
    behind: 2,
    uncommittedFiles: 2,
    commits: [
      'New review: show how the text was read',
      'Resolve endpoint: links, shorthand and folders',
      'Ask a small model when nothing known matches',
      'Fake resolver and stories',
    ],
    diff: { files: 9, added: 412, removed: 38 },
    aiTitle: 'New review: start from a link, a folder or a few words',
  },
  {
    repo: 'payments-api',
    folder: 'C:\\src\\payments-api',
    branch: 'master',
    ahead: 0,
    behind: 0,
    uncommittedFiles: 0,
    commits: [],
    diff: { files: 0, added: 0, removed: 0 },
    aiTitle: '',
  },
]

/** Folders that exist on the fake server but hold no git repository. */
export const FAKE_PLAIN_FOLDERS = ['C:\\src\\scratch-notes']

const AI_READ_COST_USD = 0.0012
const AI_TITLE_COST_USD = 0.0019

const PLAUSIBLE_TITLES = [
  'Invoices: export totals as CSV',
  'Retry the poll after a 502',
  'Search: keep the filter in the address bar',
  'Audit log: record who changed a limit',
  'Config: read timeouts from settings',
  'Notifications: group repeats within a minute',
  'Health check: report the queue depth',
]

// ---------------------------------------------------------------- small helpers

const step = (name: string, outcome: ReviewIntakeStepDto['outcome'], detail: string): ReviewIntakeStepDto => ({ name, outcome, detail })

const hostName = (url: string) => url.replace(/^https?:\/\//, '')

const plural = (n: number, one: string, many = `${one}s`) => `${n} ${n === 1 ? one : many}`

function base(overrides: Partial<ReviewIntakeResolutionDto>): ReviewIntakeResolutionDto {
  return {
    status: 'Unresolved',
    source: 'Pattern',
    kind: 'Unknown',
    request: null,
    repo: null,
    prNumber: null,
    hostUrl: null,
    enterprise: false,
    title: null,
    titleSource: 'None',
    authorLogin: null,
    state: null,
    baseRef: null,
    headRef: null,
    local: null,
    ai: null,
    titleAi: null,
    existingRunId: null,
    steps: [],
    problem: null,
    candidates: [],
    ...overrides,
  }
}

function stateOf(status: ReviewRunStatus): ReviewIntakePullRequestState {
  return status === 'Merged' ? 'Merged' : status === 'Closed' ? 'Closed' : 'Open'
}

function knownRepos(runs: ReviewRunSummaryDto[]): string[] {
  return [...new Set([...FAKE_KNOWN_REPOS, ...runs.filter((r) => r.subject.host === 'GitHub').map((r) => r.subject.repo)])].sort()
}

// ---------------------------------------------------------------- pull requests

interface PullRequestRef {
  hostUrl: string
  enterprise: boolean
  repo: string
  number: number
}

/** The "Pull request lookup" half: what the code host says about a repo and a number. */
function pullRequest(
  ref: PullRequestRef,
  runs: ReviewRunSummaryDto[],
  steps: ReviewIntakeStepDto[],
  read: Pick<ReviewIntakeResolutionDto, 'source' | 'ai'>,
): ReviewIntakeResolutionDto {
  const hostLabel = ref.enterprise ? 'GitHub Enterprise Server' : 'GitHub'
  // the repo and the number are known as soon as the text parsed, whether or not the pull request exists
  const common = { ...read, kind: 'GitHubPullRequest' as const, hostUrl: ref.hostUrl, enterprise: ref.enterprise, repo: ref.repo, prNumber: ref.number }

  if (ref.number >= FAKE_MISSING_PR_FROM) {
    const problem = `${hostLabel} has no pull request #${ref.number} in ${ref.repo}.`
    return base({ ...common, steps: [...steps, step('Pull request lookup', 'Failed', problem)], problem })
  }

  // the seeded runs are all on github.com
  const run = ref.enterprise ? undefined : runs.find((r) => r.subject.host === 'GitHub' && r.subject.repo === ref.repo && r.subject.prNumber === ref.number)
  const people = FAKE_PEOPLE.filter((p) => !p.service)
  const author = run?.subject.authorLogin ?? people[ref.number % people.length].login
  const title = run?.subject.title ?? PLAUSIBLE_TITLES[ref.number % PLAUSIBLE_TITLES.length]
  const headRef = run?.subject.headRef ?? `${author}/${title.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '').split('-').slice(0, 3).join('-')}`
  const baseRef = run?.subject.baseRef ?? 'main'
  const state = run ? stateOf(run.status) : 'Open'

  const all = [
    ...steps,
    step('Pull request lookup', 'Matched', `${hostLabel} returned "${title}" by ${author}: ${state.toLowerCase()}, ${headRef} → ${baseRef}.`),
    step('Title', 'Info', "The pull request's own title."),
  ]
  if (run) all.push(step('Earlier reviews', 'Info', `Antiphon already has a review of ${ref.repo}#${ref.number}, at round ${run.round}.`))

  return base({
    ...common,
    status: 'Resolved',
    request: { host: 'GitHub', repo: ref.repo, prNumber: ref.number },
    title,
    titleSource: 'PullRequest',
    authorLogin: author,
    state,
    baseRef,
    headRef,
    existingRunId: run?.id ?? null,
    steps: all,
    problem:
      state === 'Closed'
        ? 'This pull request is closed. A review can still run, but there is nothing left to merge.'
        : state === 'Merged'
          ? 'This pull request is already merged. A review now can only report on it.'
          : null,
  })
}

const PR_PATH = /^\/([\w.-]+)\/([\w.-]+)\/pull\/(\d+)(?:[/?#].*)?$/

/** Steps 1 to 3: a pull request link on a known host, or shorthand. */
function knownLink(text: string, runs: ReviewRunSummaryDto[]): ReviewIntakeResolutionDto | null {
  const pattern = { source: 'Pattern' as const, ai: null }
  for (const hostUrl of [FAKE_GITHUB_URL, FAKE_ENTERPRISE_URL]) {
    const enterprise = hostUrl === FAKE_ENTERPRISE_URL
    const host = hostName(hostUrl)
    const prefix = new RegExp(`^https?://(?:www\\.)?${host.replace(/\./g, '\\.')}(/.*)$`, 'i')
    const path = prefix.exec(text)?.[1]
    const m = path ? PR_PATH.exec(path) : null
    if (!m) continue
    const repo = `${m[1]}/${m[2]}`
    const number = Number(m[3])
    const detail = enterprise
      ? `A pull request link on ${host}, the GitHub Enterprise Server set in ${FAKE_ENTERPRISE_SETTING}: ${repo}, number ${number}.`
      : `A pull request link on ${host}: ${repo}, number ${number}.`
    return pullRequest({ hostUrl, enterprise, repo, number }, runs, [step('Known links', 'Matched', detail)], pattern)
  }

  const full = /^([\w.-]+)\/([\w.-]+)\s*#(\d+)$/.exec(text)
  if (full) {
    const repo = `${full[1]}/${full[2]}`
    const number = Number(full[3])
    const detail = `Shorthand for a pull request on ${hostName(FAKE_GITHUB_URL)}: ${repo}, number ${number}.`
    return pullRequest({ hostUrl: FAKE_GITHUB_URL, enterprise: false, repo, number }, runs, [step('Known links', 'Matched', detail)], pattern)
  }

  const short = /^([\w.-]+)\s*#(\d+)$/.exec(text)
  if (short) {
    const named = knownRepos(runs).filter((r) => r.split('/')[1].toLowerCase() === short[1].toLowerCase())
    if (named.length === 1) {
      const number = Number(short[2])
      const detail = `Shorthand for a pull request. ${named[0]} is the only known repo called "${short[1]}".`
      return pullRequest({ hostUrl: FAKE_GITHUB_URL, enterprise: false, repo: named[0], number }, runs, [step('Known links', 'Matched', detail)], pattern)
    }
  }
  return null
}

// ---------------------------------------------------------------- local folders

const SERVER_NOTE = "Folders are read on the server's machine, not yours."

const looksLikePath = (text: string) => /^(?:[a-zA-Z]:[\\/]|\\\\|\/|~[\\/]|\.{1,2}[\\/])/.test(text) && !text.includes('\n')

const normalisePath = (path: string) => path.replace(/\//g, '\\').replace(/\\+$/, '').toLowerCase()

const configuredList = () => FAKE_LOCAL_REPOS.map((r) => `${r.repo} (${r.folder})`).join(', ')

/** Step 4: a folder path, or the name of a configured local repo. */
function localFolder(text: string): ReviewIntakeResolutionDto | null {
  const isPath = looksLikePath(text)
  const byName = isPath ? undefined : FAKE_LOCAL_REPOS.find((r) => r.repo.toLowerCase() === text.toLowerCase())
  if (!isPath && !byName) return null

  const steps = [step('Known links', 'NoMatch', 'Not a pull request link or owner/repo#number.')]
  const typed = normalisePath(text)
  const repo = byName ?? FAKE_LOCAL_REPOS.find((r) => typed === normalisePath(r.folder) || typed.startsWith(`${normalisePath(r.folder)}\\`))

  if (!repo) {
    const plain = FAKE_PLAIN_FOLDERS.find((f) => typed === normalisePath(f))
    const detail = plain ? `${plain} is a folder on the server, but it is not a git repository.` : `${text} is not one of the configured local repos.`
    const problem = plain ? `${detail} ${SERVER_NOTE}` : `${detail} Configured: ${configuredList()}. ${SERVER_NOTE}`
    return base({ kind: 'LocalFolder', steps: [...steps, step('Local folder', 'Failed', `Looked up on the server's machine. ${detail}`)], problem })
  }

  const local = { folder: repo.folder, branch: repo.branch, compareTo: FAKE_COMPARE_TO, ahead: repo.ahead, behind: repo.behind, uncommittedFiles: repo.uncommittedFiles }
  steps.push(
    step(
      'Local folder',
      'Matched',
      byName ? `"${repo.repo}" is a configured local repo at ${repo.folder}. ${SERVER_NOTE}` : `${repo.folder} is the configured local repo "${repo.repo}". ${SERVER_NOTE}`,
    ),
  )

  if (repo.ahead === 0) {
    const problem = `${repo.folder} is on ${repo.branch} with nothing ahead of ${FAKE_COMPARE_TO}, so there is no change to review. Check out the branch you want reviewed.`
    return base({
      kind: 'LocalFolder',
      repo: repo.repo,
      local,
      baseRef: FAKE_COMPARE_TO,
      headRef: repo.branch,
      steps: [...steps, step('Branch', 'Failed', `On ${repo.branch}: nothing ahead of ${FAKE_COMPARE_TO}.`)],
      problem,
    })
  }

  const uncommitted = repo.uncommittedFiles > 0 ? ` ${plural(repo.uncommittedFiles, 'uncommitted file')} ${repo.uncommittedFiles === 1 ? 'is' : 'are'} not included.` : ''
  steps.push(
    step('Branch', 'Matched', `On ${repo.branch}: ${plural(repo.ahead, 'commit')} ahead of ${FAKE_COMPARE_TO} and ${repo.behind} behind.${uncommitted}`),
    step(
      'Title',
      'Info',
      `There is no pull request to take a title from, so the branch name, ${plural(repo.commits.length, 'commit message')} and a diff summary (${plural(repo.diff.files, 'file')}, +${repo.diff.added} −${repo.diff.removed}) went to ${FAKE_INTAKE_MODEL}.`,
    ),
  )
  return base({
    status: 'Resolved',
    kind: 'LocalFolder',
    repo: repo.repo,
    request: { host: 'Local', repo: repo.repo, baseSha: FAKE_COMPARE_TO, headSha: repo.branch, title: repo.aiTitle },
    title: repo.aiTitle,
    titleSource: 'Ai',
    titleAi: {
      model: FAKE_INTAKE_MODEL,
      reason: `Written from the branch name, ${plural(repo.commits.length, 'commit message')} and the diff summary.`,
      confidence: 'Medium',
      costUsd: AI_TITLE_COST_USD,
    },
    baseRef: FAKE_COMPARE_TO,
    headRef: repo.branch,
    local,
    steps,
  })
}

// ---------------------------------------------------------------- the model

const STOP_WORDS = new Set(
  'a an and the pr prs pull request change changes review reviews for of in on to by from please that this one branch with my me we is it its can you look at'.split(' '),
)

/** Lower case, without a plural or possessive ending, so "Lena's" meets "lena" and "webhooks" meets "webhook". */
const stem = (word: string) => (word.length > 3 && word.endsWith('s') ? word.slice(0, -1) : word)

function words(text: string): string[] {
  return text
    .toLowerCase()
    .replace(/['’]s\b/g, '')
    .split(/[^a-z0-9]+/)
    .filter((w) => w.length > 1 && !STOP_WORDS.has(w))
    .map(stem)
}

const meets = (word: string, hay: string[]) =>
  hay.some((h) => h === word || (word.length >= 4 && h.startsWith(word)) || (h.length >= 4 && word.startsWith(h)))

interface Scored {
  run: ReviewRunSummaryDto
  score: number
  inTitle: string[]
  inBranch: string[]
  author: boolean
  inRepo: boolean
  number: boolean
}

function score(tokens: string[], run: ReviewRunSummaryDto): Scored {
  const s = run.subject
  const title = words(s.title)
  const branch = words(s.headRef)
  const author = words(`${s.authorLogin} ${s.authorDisplayName ?? personName(s.authorLogin) ?? ''}`)
  const repo = words(s.repo)
  const hit: Scored = { run, score: 0, inTitle: [], inBranch: [], author: false, inRepo: false, number: false }
  for (const token of tokens) {
    if (/^\d+$/.test(token)) {
      if (Number(token) === s.prNumber) {
        hit.number = true
        hit.score += 4
      }
    } else if (meets(token, title)) {
      hit.inTitle.push(token)
      hit.score += 2
    } else if (meets(token, branch)) {
      hit.inBranch.push(token)
      hit.score += 2
    } else if (meets(token, author)) {
      hit.author = true
      hit.score += 2
    } else if (meets(token, repo)) {
      hit.inRepo = true
      hit.score += 0.5
    }
  }
  return hit
}

const quoted = (list: string[]) => list.map((w) => `"${w}"`).join(' and ')

function why(hit: Scored): string {
  const s = hit.run.subject
  const parts: string[] = []
  if (hit.number) parts.push(`the number is ${s.prNumber}`)
  if (hit.inTitle.length) parts.push(`${quoted(hit.inTitle)} ${hit.inTitle.length === 1 ? 'is' : 'are'} in the title`)
  if (hit.inBranch.length) parts.push(`${quoted(hit.inBranch)} ${hit.inBranch.length === 1 ? 'is' : 'are'} in the branch name`)
  if (hit.author) parts.push(`${s.authorDisplayName ?? s.authorLogin} is the author`)
  if (hit.inRepo) parts.push(`it is in ${s.repo}`)
  const text = parts.length > 1 ? `${parts.slice(0, -1).join(', ')} and ${parts[parts.length - 1]}` : (parts[0] ?? '')
  return `${text.charAt(0).toUpperCase()}${text.slice(1)}.`
}

const canonical = (run: ReviewRunSummaryDto) => `${run.subject.repo}#${run.subject.prNumber}`

const ai = (reason: string, confidence: ReviewIntakeConfidence): ReviewIntakeAiDto => ({ model: FAKE_INTAKE_MODEL, reason, confidence, costUsd: AI_READ_COST_USD })

/** Step 5: no known link or folder matched, so the text goes to a small model with what the server knows. */
function askModel(text: string, runs: ReviewRunSummaryDto[]): ReviewIntakeResolutionDto {
  const repos = knownRepos(runs)
  const prs = runs.filter((r) => r.subject.host === 'GitHub' && r.subject.prNumber !== null)
  const hosts = `${hostName(FAKE_GITHUB_URL)}, ${hostName(FAKE_ENTERPRISE_URL)}`
  const sent = `Sent the text to ${FAKE_INTAKE_MODEL} with the known hosts (${hosts}), ${plural(repos.length, 'known repo')} and the ${plural(prs.length, 'most recent run')}.`
  const url = /^https?:\/\/([^/\s]+)(\/\S*)?$/i.exec(text)
  const onKnownHost = url ? [FAKE_GITHUB_URL, FAKE_ENTERPRISE_URL].find((h) => hostName(h) === url[1].toLowerCase().replace(/^www\./, '')) : undefined

  const steps = [
    step(
      'Known links',
      'NoMatch',
      url && onKnownHost ? `A link on ${hostName(onKnownHost)}, but not to a pull request.` : url ? `A link, but ${url[1]} is not a known code host.` : 'Not a pull request link or owner/repo#number.',
    ),
    step('Local folder', 'NoMatch', 'Not a folder path or the name of a configured local repo.'),
  ]
  const asked = `Asked ${FAKE_INTAKE_MODEL}`

  const unresolved = (reason: string, problem: string, confidence: ReviewIntakeConfidence = 'High') =>
    base({ source: 'Ai', ai: ai(reason, confidence), steps: [...steps, step(asked, 'NoMatch', `${sent} ${reason}`)], problem })

  const resolved = (run: ReviewRunSummaryDto, reason: string, confidence: ReviewIntakeConfidence) =>
    pullRequest(
      { hostUrl: FAKE_GITHUB_URL, enterprise: false, repo: run.subject.repo, number: run.subject.prNumber! },
      runs,
      [...steps, step(asked, 'Matched', `${sent} It picked ${canonical(run)}. ${reason}`)],
      { source: 'Ai', ai: ai(reason, confidence) },
    )

  const ambiguous = (reason: string, candidates: ReviewIntakeCandidateDto[], otherwise = 'add a pull request number') =>
    base({
      status: 'Ambiguous',
      source: 'Ai',
      // Unknown unless every candidate is the same kind; the fake only ever offers pull requests
      kind: candidates.length > 0 ? 'GitHubPullRequest' : 'Unknown',
      ai: ai(reason, 'Low'),
      steps: [...steps, step(asked, 'Info', `${sent} ${reason}`)],
      problem: `${reason} Pick one below, or ${otherwise}.`,
      candidates,
    })

  if (url && !onKnownHost) {
    const reason = `The link is on ${url[1]}, which is not one of the known code hosts.`
    return unresolved(reason, `${reason} Antiphon reviews pull requests on ${hostName(FAKE_GITHUB_URL)} and ${hostName(FAKE_ENTERPRISE_URL)}, and folders on the server.`)
  }

  if (url && onKnownHost) {
    const tree = /^\/([\w.-]+)\/([\w.-]+)\/tree\/(.+?)\/?$/.exec((url[2] ?? '').replace(/[?#].*$/, ''))
    if (!tree) {
      const reason = 'The link is not to a pull request or a branch.'
      return unresolved(reason, `${reason} Paste the pull request link instead.`)
    }
    const repo = `${tree[1]}/${tree[2]}`
    const branch = decodeURIComponent(tree[3])
    const run = prs.find((r) => r.subject.repo === repo && r.subject.headRef === branch)
    if (run) return resolved(run, `The link is to the branch ${branch} in ${repo}, and pull request #${run.subject.prNumber} has that head branch.`, 'High')
    const reason = `The link is to the branch ${branch} in ${repo}, and no recent pull request there has that head branch.`
    return unresolved(reason, `${reason} Paste the pull request link instead.`, 'Medium')
  }

  const bare = /^#?(\d+)$/.exec(text)
  if (bare) {
    const number = Number(bare[1])
    const seeded = prs.filter((r) => r.subject.prNumber === number)
    if (seeded.length === 1) {
      return resolved(seeded[0], `${canonical(seeded[0])} is the only recent run with the number ${number}.`, 'Medium')
    }
    if (number >= FAKE_MISSING_PR_FROM || repos.length === 0) {
      const reason = `No known repo has a pull request #${number}.`
      return unresolved(reason, `${reason} Paste the pull request link, or type owner/repo#${number}.`)
    }
    const picks = seeded.length > 1 ? seeded.map((r) => r.subject.repo) : repos
    return ambiguous(
      `A number on its own does not say which repo. #${number} exists in ${plural(picks.length, 'known repo')}.`,
      picks.slice(0, 3).map((repo) => ({ text: `${repo}#${number}`, label: `Pull request #${number} in ${repo}`, reason: 'A known repo with a pull request of that number.' })),
      'paste the pull request link',
    )
  }

  const hits = prs
    .map((run) => score(words(text), run))
    .filter((h) => h.score > 0)
    .sort((a, b) => b.score - a.score || Date.parse(b.run.updatedAt) - Date.parse(a.run.updatedAt))
  const top = hits[0]
  if (!top || top.score < 2) {
    const reason = 'Nothing in the known repos or the recent runs matches these words.'
    return unresolved(reason, `${reason} Paste a pull request link, or type owner/repo#123.`, 'Medium')
  }
  const close = hits.filter((h) => h.score >= top.score * 0.75)
  if (close.length > 1) {
    return ambiguous(
      `${close.length === 2 ? 'Two' : 'Several'} recent pull requests match about equally well.`,
      close.slice(0, 3).map((h) => ({ text: canonical(h.run), label: h.run.subject.title, reason: why(h) })),
    )
  }
  const second = hits[1]?.score ?? 0
  const confidence: ReviewIntakeConfidence = top.score >= 4 && second <= top.score / 2 ? 'High' : top.score >= 3 ? 'Medium' : 'Low'
  return resolved(top.run, why(top), confidence)
}

// ---------------------------------------------------------------- entry

/** True when a model was used, to read the text or to write the title: the fake waits longer for those. */
export function fakeIntakeUsedModel(result: ReviewIntakeResolutionDto): boolean {
  return result.source === 'Ai' || result.titleSource === 'Ai'
}

/** `runs` is what the server would know as recent runs. The text must not be empty (the API answers 422 first). */
export function resolveFakeIntake(rawText: string, runs: ReviewRunSummaryDto[]): ReviewIntakeResolutionDto {
  const text = rawText.trim()
  return knownLink(text, runs) ?? localFolder(text) ?? askModel(text, runs)
}
