import { describe, expect, it } from 'vitest'
import type { ReviewSubjectDto } from '../../../api/reviewEngine'
import { renderWithProviders, screen, userEvent } from '../../../test/utils'
import { createFakeReviewApi } from '../fake/fakeReviewApi'
import { ResolvedAuthorNote, ResolvedAuthorTag } from './ResolvedAuthor'

// GitHub #346: how a service account's pull request was attributed, beside its author.
const fake = createFakeReviewApi({ latencyMs: 0, now: () => Date.parse('2026-12-18T12:00:00Z') })

async function aSubject(overrides: Partial<ReviewSubjectDto>): Promise<ReviewSubjectDto> {
  const base = (await fake.listRuns({})).items[0].subject
  return { ...base, authorResolvedBy: null, authorResolution: null, openedByLogin: base.authorLogin, ...overrides }
}

describe('ResolvedAuthor (GitHub #346)', () => {
  it('names the bot and the deciding signal, and the tooltip lists what each signal read and the model pick', async () => {
    const subject = await aSubject({
      authorLogin: 'person-three',
      openedByLogin: 'agent-bot-1[bot]',
      authorResolvedBy: 'model',
      authorResolution: {
        by: 'model',
        candidates: [
          { login: 'person-two', signal: 'requested-by', evidence: 'Requested by: @person-two' },
          { login: 'person-three', signal: 'commit-author', evidence: 'author of 1a2b3c4: Person Three <p3@corp.example>' },
        ],
        modelPick: 'person-three',
        modelConfidence: 0.8,
        modelProblem: null,
        commitsProblem: null,
        at: '2026-12-18T11:00:00Z',
      },
    })
    renderWithProviders(<ResolvedAuthorNote subject={subject} />)
    const note = screen.getByTestId('review-author-resolution')
    expect(note).toHaveTextContent('(via')
    expect(note).toHaveTextContent('· model)')
    await userEvent.hover(note)
    expect(await screen.findByText(/@person-two \(requested-by\): Requested by: @person-two/)).toBeInTheDocument()
    expect(screen.getByText(/the model chose @person-three, confidence 80%/)).toBeInTheDocument()
  })

  it('says the author is unknown when no signal named anyone, and shows nothing for a person-opened pull request', async () => {
    const unknown = await aSubject({
      authorLogin: 'agent-bot-1[bot]',
      openedByLogin: 'agent-bot-1[bot]',
      authorResolvedBy: 'unknown',
      authorResolution: { by: 'unknown', candidates: [], modelPick: null, modelConfidence: null, modelProblem: null, commitsProblem: null, at: '2026-12-18T11:00:00Z' },
    })
    const { unmount } = renderWithProviders(<ResolvedAuthorTag subject={unknown} />)
    const tag = screen.getByTestId('review-author-resolution')
    expect(tag).toHaveTextContent('author unknown')
    await userEvent.hover(tag)
    expect(await screen.findByText(/stays with the team queue/)).toBeInTheDocument()
    unmount()

    renderWithProviders(<ResolvedAuthorNote subject={await aSubject({})} />)
    expect(screen.queryByTestId('review-author-resolution')).toBeNull()
  })

  it('gives the queue the bot and the signal in a compact line', async () => {
    const subject = await aSubject({ authorLogin: 'grao', openedByLogin: 'antiphon-delegate', authorResolvedBy: 'ticket' })
    renderWithProviders(<ResolvedAuthorTag subject={subject} />)
    expect(screen.getByTestId('review-author-resolution')).toHaveTextContent('via @antiphon-delegate · ticket')
  })
})
