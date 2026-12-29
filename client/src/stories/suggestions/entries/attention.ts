import type { Suggestion } from '../registry'

// CARD-2736. Three names for one line. Choose one. The list, the title and the headline stay.
const asked = 'The line for red tests on master still wears the grey “Unknown kind” badge. '
  + 'Pick the badge name. The title and the headline stay as the server wrote them, and the app stays as it is until you choose.'

const screens = [
  { id: 'attention-attentionpanel--red-tests-on-phone', name: 'The attention list, on a phone', phone: true, height: 980 },
  { id: 'attention-attentionpanel--red-tests-desktop', name: 'The attention list, on a desktop', height: 760 },
  { id: 'attention-attentionpanel--red-tests-on-phone-light', name: 'The attention list, on a phone, in the light theme', phone: true, height: 980 },
  { id: 'attention-attentionpanel--red-tests-desktop-light', name: 'The attention list, on a desktop, in the light theme', height: 760 },
]

// CARD-2879. A new line and two names for its badge. Choose one.
const askedPush = 'When GitHub refuses to close or reopen the issue of a card, only the sync report says so. The attention list should say it, once for each card.'

const screensPush = [
  { id: 'attention-attentionpanel--refused-push-on-phone', name: 'The attention list, on a phone', phone: true, height: 1000 },
  { id: 'attention-attentionpanel--refused-push-desktop', name: 'The attention list, on a desktop', height: 760 },
  { id: 'attention-attentionpanel--refused-push-on-phone-light', name: 'The attention list, on a phone, in the light theme', phone: true, height: 1000 },
  { id: 'attention-attentionpanel--refused-push-desktop-light', name: 'The attention list, on a desktop, in the light theme', height: 760 },
]

const changedPush = [
  'A card that is done or reopened here, while its issue on GitHub is not, gets a line under Suspect.',
  'The line says which issue it is, why, and that every sync tries again. It goes by itself once both agree.',
  'Two buttons: “Try again” and “Open card”.',
]

const needsPush = 'the server has to remember the refusal and send this line. “Try again” does nothing in this preview.'

export default [
  {
    id: 'master-ci-tests-red', area: 'Attention', title: 'Call the badge “Tests red”',
    asked,
    changed: [
      'The badge reads “Tests red”, in red, with a cross.',
      'The tooltip says the latest finished test run on master failed, and a later green run removes the line.',
      'With the switch off, the badge stays “Unknown kind”.',
    ],
    stories: screens,
    parts: ['The words “Tests red”'],
  },
  {
    id: 'master-ci-named', area: 'Attention', title: 'Call the badge “Master CI”',
    asked,
    changed: [
      'The badge reads “Master CI”, the same name the line’s title already uses.',
      'The tooltip says Master CI’s latest finished run failed, and a later green run removes the line.',
      'With the switch off, the badge stays “Unknown kind”.',
    ],
    stories: screens,
    parts: ['The words “Master CI”'],
  },
  {
    id: 'master-ci-github', area: 'Attention', title: 'Call the badge “GitHub CI”',
    asked,
    changed: [
      'The badge reads “GitHub CI”, so the line is not the nightly qualification.',
      'The tooltip says the GitHub test workflow on master failed, and a later green run removes the line.',
      'With the switch off, the badge stays “Unknown kind”.',
    ],
    stories: screens,
    parts: ['The words “GitHub CI”'],
  },
  {
    id: 'push-not-on-github', area: 'Attention', title: 'Show a refused push, called “Not on GitHub”',
    asked: askedPush, proposed: true, changed: ['The badge reads “Not on GitHub”: what is the matter.', ...changedPush],
    needs: needsPush, stories: screensPush, parts: ['The words “Not on GitHub”', 'The line itself', 'The button “Try again”'],
  },
  {
    id: 'push-github-refused', area: 'Attention', title: 'Show a refused push, called “GitHub refused”',
    asked: askedPush, proposed: true, changed: ['The badge reads “GitHub refused”: who said no.', ...changedPush],
    needs: needsPush, stories: screensPush, parts: ['The words “GitHub refused”', 'The line itself', 'The button “Try again”'],
  },
] satisfies Suggestion[]
