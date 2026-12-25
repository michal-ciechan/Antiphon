import type { Meta, StoryObj } from '@storybook/react'
import { useState } from 'react'
import { expect, userEvent, waitFor, within } from 'storybook/test'
import type { ReviewIntakeStatus } from '../../../api/reviewEngine'
import { FAKE_DEFAULT_VIEWER_LOGIN, useFakeViewerStore } from '../fake/fakeViewer'
import { fakeReviewApi } from '../reviewApi'
import { ReviewStoryShell } from '../ReviewStoryShell'
import { EMPTY_RUNS_FILTERS, useReviewUiStore } from '../useReviewUiStore'
import { NewReviewModal } from './NewReviewModal'

/** The modal starts open over the runs page. Closing it leaves the page, whose own "New review" button opens it again. */
function OpenModal() {
  const [opened, setOpened] = useState(true)
  return <NewReviewModal opened={opened} onClose={() => setOpened(false)} />
}

/**
 * "New review" on its own, against the in-memory fake API. One text box takes a pull request link,
 * `owner/repo#123`, a folder on the server or a few words; "Check" shows how it was read, and the
 * same button then starts the review. The fake's answers come from `fake/fakeIntake.ts`: edit the
 * text in any story and check again to try other inputs.
 */
const meta: Meta = {
  title: 'Review/New review',
  parameters: { layout: 'fullscreen' },
  beforeEach: () => {
    fakeReviewApi.reset()
    useFakeViewerStore.setState({ login: FAKE_DEFAULT_VIEWER_LOGIN })
    useReviewUiStore.setState({ runsView: 'table', runsFilters: EMPTY_RUNS_FILTERS, demoSeedUnavailable: false })
  },
  render: () => (
    <ReviewStoryShell initialPath="/reviews">
      <OpenModal />
    </ReviewStoryShell>
  ),
}
export default meta

type Story = StoryObj

/** The modal renders in a portal, so everything is found from the document body, not the story canvas. */
const body = () => within(document.body)

/** Pastes the text into the box and presses the one button. */
async function check(text: string) {
  const box = await body().findByTestId('review-intake-text')
  await userEvent.click(box)
  await userEvent.paste(text)
  await userEvent.click(body().getByTestId('review-intake-primary'))
}

/** Waits for the answer (a model read takes a second or two) and checks the button that follows from it. */
async function answered(status: ReviewIntakeStatus) {
  const result = await body().findByTestId('review-intake-result', undefined, { timeout: 8000 })
  await waitFor(() => expect(result).toHaveAttribute('data-status', status))
  await expect(body().getByTestId('review-intake-primary')).toHaveTextContent(status === 'Resolved' ? 'Start review' : 'Check')
}

/** As it opens: the box, what it takes, and "Check" disabled until there is text. */
export const Empty: Story = {
  play: async () => {
    await body().findByTestId('review-intake-text')
    await expect(body().getByTestId('review-intake-primary')).toBeDisabled()
  },
}

/** A pull request link on github.com (the `/files` tail is ignored): a known link, title from the pull request. */
export const GitHubLink: Story = {
  name: 'GitHub link',
  play: async () => {
    await check('https://github.com/lumen/payments-api/pull/633/files')
    await answered('Resolved')
  },
}

/** The same link shape on the configured GitHub Enterprise Server URL. */
export const EnterpriseLink: Story = {
  name: 'Enterprise link',
  play: async () => {
    await check('https://github.lumen.example/platform/ledger-service/pull/88')
    await answered('Resolved')
  },
}

/** `repo#number` for a repo name only one known repo has. This pull request already has a run to open. */
export const Shorthand: Story = {
  name: 'Shorthand, already reviewed',
  play: async () => {
    await check('payments-api#612')
    await answered('Resolved')
    await expect(body().getByTestId('review-intake-existing')).toBeVisible()
  },
}

/** The text parses, but the code host has no such pull request: the repo and number are still shown, with the problem. */
export const PullRequestNotFound: Story = {
  name: 'Pull request not found',
  play: async () => {
    await check('lumen/payments-api#9001')
    await answered('Unresolved')
    await expect(body().getByTestId('review-intake-problem')).toHaveTextContent('GitHub has no pull request #9001 in lumen/payments-api.')
    await expect(body().getByTestId('review-intake-result')).toHaveTextContent('#9001')
  },
}

/** A folder on the server: its branch against origin/master, and a title written by AI from the branch, commits and diff. */
export const Folder: Story = {
  play: async () => {
    await check('C:\\src\\antiphon')
    await answered('Resolved')
  },
}

/** The folder is on master with nothing ahead of origin/master, so there is no change to review. */
export const FolderOnMaster: Story = {
  name: 'Folder on master',
  play: async () => {
    await check('C:\\src\\payments-api')
    await answered('Unresolved')
  },
}

/** A path that is not one of the server's configured local repos; the answer lists the ones that are. */
export const FolderNotSetUp: Story = {
  name: 'Folder not set up',
  play: async () => {
    await check('D:\\work\\billing')
    await answered('Unresolved')
  },
}

/** No known link or folder, so a small AI model reads it against the known repos and recent runs. */
export const FewWords: Story = {
  name: 'A few words',
  play: async () => {
    await check("Lena's webhook retry change")
    await answered('Resolved')
  },
}

/** Two pull requests fit the words about equally. Picking one puts it in the box and checks again. */
export const MoreThanOneMatch: Story = {
  name: 'More than one match',
  play: async () => {
    await check('the partial refunds PR')
    await answered('Ambiguous')
  },
}

/** A link on a host Antiphon does not know. */
export const NoMatch: Story = {
  name: 'No match',
  play: async () => {
    await check('https://gitlab.com/lumen/payments-api/-/merge_requests/41')
    await answered('Unresolved')
  },
}

/** While the server reads the text. The fake never answers here, so the state stays on screen. */
export const Checking: Story = {
  beforeEach: () => {
    const original = fakeReviewApi.resolveIntake
    fakeReviewApi.resolveIntake = () => new Promise(() => {})
    return () => {
      fakeReviewApi.resolveIntake = original
    }
  },
  play: async () => {
    await check('the settings page move to Mantine 8')
    await body().findByTestId('review-intake-pending')
    // past the point where the wait says a model may be reading it
    await body().findByText(/small AI model, which takes/, undefined, { timeout: 4000 })
  },
}

/** "Fill in the fields yourself": the fields form, empty. */
export const FieldsForm: Story = {
  name: 'Fields form',
  play: async () => {
    await userEvent.click(await body().findByTestId('review-intake-manual'))
    await body().findByTestId('review-intake-form')
  },
}

/** The fields form after a check: it starts from what the check read, here a local folder. */
export const FieldsFormFilled: Story = {
  name: 'Fields form, filled from a check',
  play: async () => {
    await check('C:\\src\\antiphon')
    await answered('Resolved')
    await userEvent.click(body().getByTestId('review-intake-manual'))
    await expect(await body().findByTestId('review-intake-repo')).toHaveValue('antiphon')
  },
}
