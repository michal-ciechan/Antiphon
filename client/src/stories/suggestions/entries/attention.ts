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
] satisfies Suggestion[]
