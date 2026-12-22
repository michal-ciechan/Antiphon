import type { Suggestion } from '../registry'

const CUT = 'The server cuts any single text at 16,384 characters for a reviewer. '
  + 'For an agent session it keeps 10,000 characters of a tool’s input and 4,000 of its output.'

export default [
  {
    id: 'transcript-page', area: 'Transcripts', title: 'Transcript: the answer first, then what mattered',
    asked: 'The result at the top, then the moments that mattered, then every step. Merge the separate views. Thinking folded.',
    changed: [
      'The result comes first: findings as findings, or why it failed.',
      '“What mattered” lists files read, tests, failures, helpers and the answer. Click one to open its step.',
      'Steps say what happened: “Read RefundService.cs”, “Ran tests: 1 of 3 failed”. Time, tokens and cost stay on the row, in grey.',
      'Today’s tree and its numbers are one click away, under “Tree”.',
      'Thinking is folded under the step it belongs to. Failed is red, and a failed tool is a red line, not a red block.',
      'On a phone, a step opens where you tap it.',
    ],
    needs: 'The page now loads prompts and answers as it opens. Today that waits for “Show content”. The server already sends all of it.',
    stories: [
      { id: 'review-transcript-page--finished', name: 'A finished reviewer' },
      { id: 'review-transcript-page--failed-tool', name: 'The failed test run, opened' },
      { id: 'review-transcript-page--failed', name: 'A reviewer that failed' },
      { id: 'review-transcript-page--still-running', name: 'Still working' },
      { id: 'review-transcript-page--tree', name: 'Tree' },
      { id: 'review-transcript-page--failed-tool-on-phone', name: 'Phone', phone: true, height: 1500 },
    ],
    parts: ['Result', 'What mattered', 'Asked (the original prompt)', 'Steps', 'Tree', 'Thinking, folded', 'Step details',
      'Search and failures only', 'Attempts'],
  },
  {
    id: 'transcript-downloads', area: 'Transcripts', title: 'Download or copy any input and output',
    asked: 'An easy way to download the raw input and output of any step and any call, the original prompt and the final output.',
    changed: [
      'One Download menu: original prompt, final output, all calls, everything, and a version to read.',
      'Every step has a small button to copy or save its raw input, raw output or the whole step.',
      'The menu says what is cut short or missing. For a cut prompt or final output of a reviewer it fetches the whole text.',
      'The server’s zips are in the same menu, one link for each kind.',
    ],
    needs: `Files hold what the server sends, and it does not send everything. ${CUT} The full text sent to the model on each single step `
      + 'is not kept for agents that run in a command line. Longer texts for one step need server work. '
      + 'The server masks keys and passwords for a reviewer but not for an agent session; the menu says so.',
    stories: [
      { id: 'review-transcript-page--downloads', name: 'The menu on a reviewer' },
      { id: 'review-transcript-page--downloads-cut-short', name: 'When some of it is cut short' },
      { id: 'review-transcript-page--failed-tool', name: 'One step: copy and download' },
      { id: 'agents-session-transcript-states--download-menu', name: 'The menu on an agent session', height: 700 },
      { id: 'agents-session-transcript-states--failed-tool-opened', name: 'One step of an agent session', height: 700 },
      { id: 'review-transcript-page--downloads-on-phone', name: 'Phone', phone: true },
    ],
  },
  {
    id: 'transcript-session', area: 'Transcripts', title: 'Agents and tasks use the same transcript viewer',
    asked: 'There are separate views for reviewers, agents and tasks: merge them into one viewer.',
    changed: [
      'The terminal window, chat panels, tasks and stored sessions show the same rows as a reviewer’s transcript.',
      'The last answer and what mattered stay at the top while the steps follow the newest one.',
      'A running turn says “Working” and how long so far. The wait before a message is above it, not at the end of the turn.',
      '“Failures only”, search, and “Tree” in place of “Trace view”.',
    ],
    needs: 'Cost per step is not sent for agent sessions, so only time and tokens show.',
    stories: [
      { id: 'agents-dialogs--terminal-transcript', name: 'In the terminal window' },
      { id: 'agents-session-transcript-states--failed-tool-opened', name: 'A failed test run, opened', height: 700 },
      { id: 'agents-session-transcript-states--still-running', name: 'With the message box', height: 700 },
      { id: 'agents-sessiontranscripttrace--with-text', name: 'Tree', height: 500 },
      { id: 'agents-session-transcript-states--on-phone', name: 'Phone', phone: true },
    ],
    parts: ['Last answer', 'What mattered', 'Asked (the first message)', 'Steps by turn', 'Failures only', 'Search', 'Tree'],
  },
  {
    id: 'transcript-reviewers', area: 'Transcripts', title: 'Switch between reviewers on the transcript',
    asked: 'Opened from the reviewer list, it must land on the right reviewer, with the others one click away.',
    changed: [
      'The reviewers of the same round sit side by side: state, model, time, cost and what each reported.',
      'The one you opened is marked. Another is one click away, and so is the same reviewer in another round.',
      'On a phone it is one line with arrows and a list.',
    ],
    stories: [
      { id: 'review-transcript-page--another-reviewer', name: 'Opened on the security reviewer' },
      { id: 'review-transcript-page--finished-on-phone', name: 'Phone', phone: true },
    ],
  },
] satisfies Suggestion[]
