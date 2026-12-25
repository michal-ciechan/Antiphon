import { describe, expect, it } from 'vitest'
import type { ReviewHostApprovalNote } from '../../../api/reviewEngine'
import { hostApprovalDecides, hostApprovalText } from './hostApproval'

const note: ReviewHostApprovalNote = {
  login: 'lee',
  reviewId: '93401',
  commitSha: '3341334133413341334133413341334133413341',
  submittedAt: '2026-12-17T11:00:00Z',
  action: 'approved',
  reviewedHead: '3341334133413341334133413341334133413341',
  commitsSince: 0,
  seenAt: '2026-12-17T11:00:01Z',
}

describe('GitHub #334: an approval on GitHub seen at a gate', () => {
  it('says who approved which head, and whether it decided the gate', () => {
    expect(hostApprovalDecides(note)).toBe(true)
    expect(hostApprovalText(note)).toBe('Approved on GitHub by @lee at 3341334')
    expect(hostApprovalText({ ...note, action: 'carried', commitsSince: 2 })).toBe('Approved on GitHub by @lee at 3341334 · 2 commits since, no open finding in them')
  })

  it('marks an approval it only shows, an earlier head and a dismissal', () => {
    expect(hostApprovalDecides({ ...note, action: 'flagged' })).toBe(false)
    expect(hostApprovalText({ ...note, action: 'flagged' })).toBe('Already approved on GitHub by @lee at 3341334 · shown only, the gate still needs a decision')
    expect(hostApprovalText({ ...note, action: 'older', commitsSince: 3 })).toBe(
      'Already approved on GitHub by @lee at 3341334 · 3 commits since, with open findings · shown only, the gate still needs a decision',
    )
    const dismissed = { ...note, dismissedAt: '2026-12-17T12:00:00Z' }
    expect(hostApprovalDecides(dismissed)).toBe(false)
    expect(hostApprovalText(dismissed)).toBe('Approved on GitHub by @lee at 3341334 · review dismissed since')
  })
})
