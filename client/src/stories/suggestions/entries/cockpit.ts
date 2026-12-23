import type { Suggestion } from '../registry'

export default [
  {
    id: 'cockpit-rows', area: 'Cockpit', title: 'Jobs in two dense lines, job first',
    asked: 'Keep it info dense, but reshuffle and simplify into icons. Lead with the job, not the agent’s name. Fold idle agents.',
    changed: [
      'One list in place of two: needs you, running, to review, up next, done. Agents without a job are in the same list.',
      'Line one is the job and its time. Line two is icons: kind of work, model, host, cost, warnings.',
      'A bar shows how much of the expected time is used. It turns orange when the job runs over.',
      'Point at a row for the rest: id, branch, platform, why it waits. The cut-off double badges are gone.',
      'Idle agents are folded at the end. A switch shows this project or all projects.',
    ],
    stories: [{ id: 'pages-home--busy', name: 'A busy afternoon' }],
    parts: ['Job title first', 'Icons in place of badges', 'Time bar', 'Question on the row', 'Details when you point at a row',
      'Idle agents folded', 'This project or all'],
  },
  {
    id: 'cockpit-overview', area: 'Cockpit', title: 'The middle shows everything while nothing is chosen',
    asked: 'Expand the cockpit and make it fit for purpose, rather than build other screens.',
    changed: [
      'The cockpit opens on an overview. It no longer picks an agent for you.',
      'Questions can be answered right there.',
      '“Right now” has a line for each running job, from its last check-in.',
      'Hosts: jobs, processor, memory and builds. Below that, the stages, what is broken, and what finished today.',
      'Choose a job or an agent to leave the overview. “Overview” or the back arrow returns.',
    ],
    needs: 'Nothing, unless “Right now” must be live. It shows the last check-in, which can be some minutes old. '
      + 'The page asks for each running job once a minute. For a live line the server must send each agent’s current step in the list.',
    stories: [{ id: 'pages-home--busy', name: 'A busy afternoon', height: 1300 }],
    parts: ['Waiting for you, answered here', 'Right now', 'Hosts', 'By stage', 'Broken or odd', 'Finished in the last day'],
  },
  {
    id: 'cockpit-job', area: 'Cockpit', title: 'A chosen job opens on the page, with its files and live transcript',
    asked: 'Expand the cockpit rather than build other screens. Keep the file view.',
    changed: [
      'Choosing a job fills the page. Today it opens a window on top.',
      'At the top: the job, its facts, its last check-in, and links to its card, plan, files and agent.',
      'In the middle: its files, with what it was asked and what happened below. A file you open takes the whole height.',
      'On the right: its question to answer, the live transcript and the message box. One button hides or shows it.',
      'The address keeps the job you chose, so reload, Back and links work.',
    ],
    stories: [
      { id: 'pages-home--busy-job-chosen', name: 'A running job' },
      { id: 'pages-home--busy-question-chosen', name: 'A job with a question' },
      { id: 'pages-home--busy-file-open', name: 'A file opened' },
    ],
    parts: ['Heading with facts', '“Now” line', 'Links', 'Files', 'Brief and events', 'Question on the right', 'Live transcript',
      'All details'],
  },
  {
    id: 'cockpit-phone', area: 'Cockpit', title: 'The cockpit on a phone',
    asked: 'Keep the cockpit for me. This is the same cockpit made to fit a phone.',
    changed: [
      'Hosts in one line, then every job in two lines. Today’s phone page shows fewer jobs and less about each.',
      'A tap opens the job on the whole screen: its question, live transcript, brief and events.',
      'A button at the top hands out new work.',
      '“While you were away” is still there, below the list.',
      'It always shows all projects. A job’s files open on their own page.',
    ],
    stories: [
      { id: 'pages-home--busy-on-phone', name: 'The list', phone: true, height: 1200 },
      { id: 'pages-home--busy-question-on-phone', name: 'A job with a question', phone: true },
    ],
    parts: ['Hosts in one line', 'Two-line rows', 'Job on the whole screen', 'Hand out work'],
  },
] satisfies Suggestion[]
