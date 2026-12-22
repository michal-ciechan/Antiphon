import agents from './shots/agents.jpg'
import attention from './shots/attention.jpg'
import cockpit from './shots/cockpit.jpg'
import dispute from './shots/dispute.jpg'
import findings from './shots/findings.jpg'
import gate from './shots/gate.jpg'
import home from './shots/home.jpg'
import inbox from './shots/inbox.jpg'
import layout from './shots/layout.jpg'
import queue from './shots/queue.jpg'
import runHeader from './shots/run-header.jpg'
import runPhone from './shots/run-phone.jpg'
import run from './shots/run.jpg'
import runsPhone from './shots/runs-phone.jpg'
import runs from './shots/runs.jpg'
import timeline from './shots/timeline.jpg'
import transcript from './shots/transcript.jpg'
import workflow from './shots/workflow.jpg'

/** Pictures of the pages as they were on 2026-12-22, taken from their stories by `npm run grill -- shots`. */
export const SHOTS = {
  agents, attention, cockpit, dispute, findings, gate, home, inbox, layout, queue, 'run-header': runHeader, 'run-phone': runPhone, run,
  'runs-phone': runsPhone, runs, timeline, transcript, workflow,
}
export type ShotName = keyof typeof SHOTS
