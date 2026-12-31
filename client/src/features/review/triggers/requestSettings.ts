export type RequestKey = 'reviewRequests' | 'reviewRequestSource'

/** GitHub #397. `accept` and `ignore` are the stored values behind the two buttons. */
export const requestSettings: { key: RequestKey; label: string; hint: string; accept: string; ignore: string }[] = [
  { key: 'reviewRequests', label: 'All team requests', accept: 'on', ignore: 'off', hint: 'Whoever asks the team, a person or GitHub.' },
  { key: 'reviewRequestSource', label: 'Requests GitHub makes from CODEOWNERS', accept: 'any', ignore: 'manual',
    hint: 'GitHub asks the owning team when a PR opens or is marked ready.' },
]
