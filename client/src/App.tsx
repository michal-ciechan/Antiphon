import '@mantine/core/styles.css'
import '@mantine/notifications/styles.css'
import { MantineProvider } from '@mantine/core'
import { Notifications } from '@mantine/notifications'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { lazy } from 'react'
import { BrowserRouter, Routes, Route } from 'react-router'
import { useSignalR } from './hooks/useSignalR'
import { useSignalRInvalidation } from './hooks/useSignalRInvalidation'
import { useStreamingEvents } from './hooks/useStreamingEvents'
import { useSessionFinishedToasts } from './hooks/useSessionFinishedToasts'
import { useAlertToasts } from './hooks/useAlertToasts'
import { theme } from './theme'
import { Layout } from './shared/Layout'
import { GatewaySessionBanner } from './shared/GatewaySessionBanner'
import { ErrorBoundary } from './shared/ErrorBoundary'
import { SuspenseBoundary } from './shared/SuspenseBoundary'
import { NotFoundPage } from './shared/NotFoundPage'

const HomePage = lazy(() =>
  import('./features/home/HomePage').then((m) => ({ default: m.HomePage })),
)
// GitHub #235: the team home is `/`; the files cockpit (HomePage) moved to `/cockpit`.
const TeamHomePage = lazy(() =>
  import('./features/teamHome/TeamHomePage').then((m) => ({ default: m.TeamHomePage })),
)
const DashboardPage = lazy(() =>
  import('./features/dashboard/DashboardPage').then((m) => ({ default: m.DashboardPage })),
)
const WorkflowDetailPage = lazy(() =>
  import('./features/workflow/WorkflowDetailPage').then((m) => ({ default: m.WorkflowDetailPage })),
)
const SettingsPage = lazy(() =>
  import('./features/settings/SettingsPage').then((m) => ({ default: m.SettingsPage })),
)
const BoardPage = lazy(() =>
  import('./features/board/BoardPage').then((m) => ({ default: m.BoardPage })),
)
const OrchestratorPage = lazy(() =>
  import('./features/orchestrator/OrchestratorPage').then((m) => ({ default: m.OrchestratorPage })),
)
const AttentionPage = lazy(() =>
  import('./features/attention/AttentionPage').then((m) => ({ default: m.AttentionPage })),
)
const AgentsPage = lazy(() =>
  import('./features/agents/AgentsPage').then((m) => ({ default: m.AgentsPage })),
)
const SchedulesPage = lazy(() =>
  import('./features/schedules/SchedulesPage').then((m) => ({ default: m.SchedulesPage })),
)
const AsksPage = lazy(() =>
  import('./features/asks/AsksPage').then((m) => ({ default: m.AsksPage })),
)
const HostsPage = lazy(() =>
  import('./features/hosts/HostsPage').then((m) => ({ default: m.HostsPage })),
)
const AgentFilesPage = lazy(() =>
  import('./features/agents/AgentFilesPage').then((m) => ({ default: m.AgentFilesPage })),
)
const ChannelsPage = lazy(() =>
  import('./features/channels/ChannelsPage').then((m) => ({ default: m.ChannelsPage })),
)
const ChangeViewerPage = lazy(() =>
  import('./features/flows/ChangeViewerPage').then((m) => ({ default: m.ChangeViewerPage })),
)
const ReleasePage = lazy(() =>
  import('./features/afterMerge/ReleasePage').then((m) => ({ default: m.ReleasePage })),
)
const ScenarioBookPage = lazy(() =>
  import('./features/scenarios/ScenarioBookPage').then((m) => ({ default: m.ScenarioBookPage })),
)
const PlanReaderPage = lazy(() =>
  import('./features/plans/PlanReaderPage').then((m) => ({ default: m.PlanReaderPage })),
)
const CardThreadPage = lazy(() =>
  import('./features/thread/CardThreadPage').then((m) => ({ default: m.CardThreadPage })),
)
const ReviewRunsPage = lazy(() =>
  import('./features/review/ReviewRunsPage').then((m) => ({ default: m.ReviewRunsPage })),
)
const ReviewReposPage = lazy(() =>
  import('./features/review/triggers/ReviewReposPage').then((m) => ({ default: m.ReviewReposPage })),
)
const PersonProfilePage = lazy(() =>
  import('./features/people/PersonProfilePage').then((m) => ({ default: m.PersonProfilePage })),
)
const PeoplePage = lazy(() =>
  import('./features/people/PeoplePage').then((m) => ({ default: m.PeoplePage })),
)
const ReviewTeamPage = lazy(() =>
  import('./features/review/triggers/ReviewTriggerPages').then((m) => ({ default: m.ReviewTeamPage })),
)
const ReviewTriggerRulePage = lazy(() =>
  import('./features/review/triggers/ReviewTriggerPages').then((m) => ({ default: m.ReviewTriggerRulePage })),
)
const MyReviewSettingsPage = lazy(() =>
  import('./features/review/triggers/ReviewTriggerPages').then((m) => ({ default: m.MyReviewSettingsPage })),
)
const ReviewContextMapPage = lazy(() =>
  import('./features/review/contextMap/ReviewContextMapPage').then((m) => ({ default: m.ReviewContextMapPage })),
)
const RuleChangesPage = lazy(() =>
  import('./features/review/checks/RuleChangesPage').then((m) => ({ default: m.RuleChangesPage })),
)
const ReviewStatsPage = lazy(() =>
  import('./features/review/stats/ReviewStatsPage').then((m) => ({ default: m.ReviewStatsPage })),
)
const ReviewCostsPage = lazy(() =>
  import('./features/review/costs/ReviewCostsPage').then((m) => ({ default: m.ReviewCostsPage })),
)
const ReviewTriggerCoveragePage = lazy(() =>
  import('./features/review/triggers/ReviewTriggerPages').then((m) => ({ default: m.ReviewTriggerCoveragePage })),
)
const ReviewRunPage = lazy(() =>
  import('./features/review/ReviewRunPage').then((m) => ({ default: m.ReviewRunPage })),
)
// GitHub #217: a PR explainer deck full screen, at a shareable URL (#/3 opens slide 3).
const DeckStandalonePage = lazy(() =>
  import('./features/review/deck/DeckStandalonePage').then((m) => ({ default: m.DeckStandalonePage })),
)
// GitHub #199: one execution's transcript full width, at a shareable URL.
const ExecutionTranscriptPage = lazy(() =>
  import('./features/review/ExecutionTranscriptPage').then((m) => ({ default: m.ExecutionTranscriptPage })),
)
// GitHub #202: one check's page (definition, source, full text, recent runs, rates; a run's context), the target of check links.
const ReviewCheckPage = lazy(() =>
  import('./features/review/checks/ReviewCheckPage').then((m) => ({ default: m.ReviewCheckPage })),
)
const ReviewQueuePage = lazy(() =>
  import('./features/review/ReviewQueuePage').then((m) => ({ default: m.ReviewQueuePage })),
)
const ReviewEvalPage = lazy(() =>
  import('./features/review/evals/ReviewEvalPage').then((m) => ({ default: m.ReviewEvalPage })),
)
// GitHub #165: the eval list and the N-way comparison.
const ReviewEvalsPage = lazy(() =>
  import('./features/review/evals/ReviewEvalsPage').then((m) => ({ default: m.ReviewEvalsPage })),
)
const ReviewEvalComparePage = lazy(() =>
  import('./features/review/evals/ReviewEvalComparePage').then((m) => ({ default: m.ReviewEvalComparePage })),
)
const ReviewRoutingPage = lazy(() =>
  import('./features/review/evals/ReviewRoutingPage').then((m) => ({ default: m.ReviewRoutingPage })),
)
const ReviewPolicyPage = lazy(() =>
  import('./features/review/policy/ReviewPolicyPage').then((m) => ({ default: m.ReviewPolicyPage })),
)

const ByoaKeysPage = lazy(() =>
  import('./features/byoa/ByoaKeysPage').then((m) => ({ default: m.ByoaKeysPage })),
)
const CredentialsPage = lazy(() =>
  import('./features/credentials/CredentialsPage').then((m) => ({ default: m.CredentialsPage })),
)
const ByoaGuidePage = lazy(() =>
  import('./features/byoa/ByoaGuidePage').then((m) => ({ default: m.ByoaGuidePage })),
)
const GuidesPage = lazy(() => import('./features/guides/GuidesPage').then((m) => ({ default: m.GuidesPage })))
const GuidePage = lazy(() => import('./features/guides/GuidePage').then((m) => ({ default: m.GuidePage })))

const queryClient = new QueryClient()

function SignalRProvider({ children }: { children: React.ReactNode }) {
  const connectionRef = useSignalR()
  useSignalRInvalidation(connectionRef)
  useStreamingEvents(connectionRef)
  useSessionFinishedToasts(connectionRef)
  useAlertToasts(connectionRef)
  return <>{children}</>
}

export default function App() {
  return (
    <MantineProvider theme={theme} defaultColorScheme="dark">
      <Notifications position="top-right" limit={3} />
      <GatewaySessionBanner />
      <QueryClientProvider client={queryClient}>
        <SignalRProvider>
          <BrowserRouter>
            <Routes>
              {/* Full-screen (no app chrome): the agent files review tab. */}
              <Route
                path="agents/:id/files"
                element={
                  <ErrorBoundary fallbackTitle="Files error">
                    <SuspenseBoundary variant="page">
                      <AgentFilesPage />
                    </SuspenseBoundary>
                  </ErrorBoundary>
                }
              />
              {/* GitHub #217: a PR explainer deck, full screen. */}
              <Route
                path="reviews/:runId/decks/:deckId"
                element={
                  <ErrorBoundary fallbackTitle="Deck error">
                    <SuspenseBoundary variant="page">
                      <DeckStandalonePage />
                    </SuspenseBoundary>
                  </ErrorBoundary>
                }
              />
              <Route element={<Layout />}>
                <Route
                  index
                  element={
                    <ErrorBoundary fallbackTitle="Home error">
                      <SuspenseBoundary variant="page">
                        <TeamHomePage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="cockpit"
                  element={
                    <ErrorBoundary fallbackTitle="Cockpit error">
                      <SuspenseBoundary variant="page">
                        <HomePage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="workflows"
                  element={
                    <ErrorBoundary fallbackTitle="Dashboard error">
                      <SuspenseBoundary variant="page">
                        <DashboardPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="workflow/:id"
                  element={
                    <ErrorBoundary fallbackTitle="Workflow error">
                      <SuspenseBoundary variant="page">
                        <WorkflowDetailPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="boards"
                  element={
                    <ErrorBoundary fallbackTitle="Board error">
                      <SuspenseBoundary variant="page">
                        <BoardPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="boards/:id"
                  element={
                    <ErrorBoundary fallbackTitle="Board error">
                      <SuspenseBoundary variant="page">
                        <BoardPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="agents"
                  element={
                    <ErrorBoundary fallbackTitle="Agents error">
                      <SuspenseBoundary variant="page">
                        <AgentsPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="inbox"
                  element={
                    <ErrorBoundary fallbackTitle="Inbox error">
                      <SuspenseBoundary variant="page">
                        <AsksPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="schedules"
                  element={
                    <ErrorBoundary fallbackTitle="Schedules error">
                      <SuspenseBoundary variant="page">
                        <SchedulesPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="hosts"
                  element={
                    <ErrorBoundary fallbackTitle="Hosts error">
                      <SuspenseBoundary variant="page">
                        <HostsPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="channels"
                  element={
                    <ErrorBoundary fallbackTitle="Channels error">
                      <SuspenseBoundary variant="page">
                        <ChannelsPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="changes"
                  element={
                    <ErrorBoundary fallbackTitle="Change error">
                      <SuspenseBoundary variant="page">
                        <ChangeViewerPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                {/* GitHub #239: a release (a deployment) with its changes, checks, health and deck. */}
                <Route
                  path="scenarios"
                  element={
                    <ErrorBoundary fallbackTitle="Scenario book error">
                      <SuspenseBoundary variant="page">
                        <ScenarioBookPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="releases/:id"
                  element={
                    <ErrorBoundary fallbackTitle="Release error">
                      <SuspenseBoundary variant="page">
                        <ReleasePage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="plans"
                  element={
                    <ErrorBoundary fallbackTitle="Plans error">
                      <SuspenseBoundary variant="page">
                        <PlanReaderPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="thread/:cardId"
                  element={
                    <ErrorBoundary fallbackTitle="Thread error">
                      <SuspenseBoundary variant="page">
                        <CardThreadPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews"
                  element={
                    <ErrorBoundary fallbackTitle="Reviews error">
                      <SuspenseBoundary variant="page">
                        <ReviewRunsPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/evals"
                  element={
                    <ErrorBoundary fallbackTitle="Review evals error">
                      <SuspenseBoundary variant="page">
                        <ReviewEvalsPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/evals/compare"
                  element={
                    <ErrorBoundary fallbackTitle="Review eval comparison error">
                      <SuspenseBoundary variant="page">
                        <ReviewEvalComparePage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/evals/:evalId"
                  element={
                    <ErrorBoundary fallbackTitle="Review eval error">
                      <SuspenseBoundary variant="page">
                        <ReviewEvalPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/routing"
                  element={
                    <ErrorBoundary fallbackTitle="Reviewer routing error">
                      <SuspenseBoundary variant="page">
                        <ReviewRoutingPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/policy"
                  element={
                    <ErrorBoundary fallbackTitle="Review policy error">
                      <SuspenseBoundary variant="page">
                        <ReviewPolicyPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/repos"
                  element={
                    <ErrorBoundary fallbackTitle="Review trigger settings error">
                      <SuspenseBoundary variant="page">
                        <ReviewReposPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/teams/:org/:team"
                  element={
                    <ErrorBoundary fallbackTitle="Review trigger settings error">
                      <SuspenseBoundary variant="page">
                        <ReviewTeamPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/rules/:scope"
                  element={
                    <ErrorBoundary fallbackTitle="Review trigger settings error">
                      <SuspenseBoundary variant="page">
                        <ReviewTriggerRulePage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/settings"
                  element={
                    <ErrorBoundary fallbackTitle="Review trigger settings error">
                      <SuspenseBoundary variant="page">
                        <MyReviewSettingsPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/stats/code-host"
                  element={
                    <ErrorBoundary fallbackTitle="Code host report error">
                      <SuspenseBoundary variant="page">
                        <ReviewStatsPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/stats/teams/:org/:team"
                  element={
                    <ErrorBoundary fallbackTitle="Review stats error">
                      <SuspenseBoundary variant="page">
                        <ReviewStatsPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/stats/people/:login"
                  element={
                    <ErrorBoundary fallbackTitle="Review stats error">
                      <SuspenseBoundary variant="page">
                        <ReviewStatsPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/rule-changes"
                  element={
                    <ErrorBoundary fallbackTitle="Rule changes error">
                      <SuspenseBoundary variant="page">
                        <RuleChangesPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/costs"
                  element={
                    <ErrorBoundary fallbackTitle="Review costs error">
                      <SuspenseBoundary variant="page">
                        <ReviewCostsPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/context-map"
                  element={
                    <ErrorBoundary fallbackTitle="Context map error">
                      <SuspenseBoundary variant="page">
                        <ReviewContextMapPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/coverage"
                  element={
                    <ErrorBoundary fallbackTitle="Review trigger settings error">
                      <SuspenseBoundary variant="page">
                        <ReviewTriggerCoveragePage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/:runId"
                  element={
                    <ErrorBoundary fallbackTitle="Review run error">
                      <SuspenseBoundary variant="page">
                        <ReviewRunPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="reviews/:runId/executions/:executionId/transcript"
                  element={
                    <ErrorBoundary fallbackTitle="Transcript error">
                      <SuspenseBoundary variant="page">
                        <ExecutionTranscriptPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="review-checks/:checkId"
                  element={
                    <ErrorBoundary fallbackTitle="Review check error">
                      <SuspenseBoundary variant="page">
                        <ReviewCheckPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="people"
                  element={
                    <ErrorBoundary fallbackTitle="People error">
                      <SuspenseBoundary variant="page">
                        <PeoplePage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="people/:login"
                  element={
                    <ErrorBoundary fallbackTitle="Profile error">
                      <SuspenseBoundary variant="page">
                        <PersonProfilePage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="review-queue"
                  element={
                    <ErrorBoundary fallbackTitle="Review queue error">
                      <SuspenseBoundary variant="page">
                        <ReviewQueuePage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="orchestrator"
                  element={
                    <ErrorBoundary fallbackTitle="Orchestrator error">
                      <SuspenseBoundary variant="page">
                        <OrchestratorPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="attention"
                  element={
                    <ErrorBoundary fallbackTitle="Attention error">
                      <SuspenseBoundary variant="page">
                        <AttentionPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                {/* GitHub #159: the user's LLM credentials (user menu). */}
                <Route
                  path="credentials"
                  element={
                    <ErrorBoundary fallbackTitle="LLM credentials error">
                      <SuspenseBoundary variant="page">
                        <CredentialsPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                {/* GitHub #241: the configuration guides (the header's help entry; Markdown at /byoa/{id}.md). */}
                <Route
                  path="guides"
                  element={
                    <ErrorBoundary fallbackTitle="Guides error">
                      <SuspenseBoundary variant="page">
                        <GuidesPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="guides/:id"
                  element={
                    <ErrorBoundary fallbackTitle="Guide error">
                      <SuspenseBoundary variant="page">
                        <GuidePage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                {/* GitHub #113: BYOA keys (user menu) and the per-area guides (also served as /byoa/{area}.md). */}
                <Route
                  path="byoa/keys"
                  element={
                    <ErrorBoundary fallbackTitle="BYOA keys error">
                      <SuspenseBoundary variant="page">
                        <ByoaKeysPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="byoa/:area"
                  element={
                    <ErrorBoundary fallbackTitle="BYOA guide error">
                      <SuspenseBoundary variant="page">
                        <ByoaGuidePage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route
                  path="settings"
                  element={
                    <ErrorBoundary fallbackTitle="Settings error">
                      <SuspenseBoundary variant="page">
                        <SettingsPage />
                      </SuspenseBoundary>
                    </ErrorBoundary>
                  }
                />
                <Route path="*" element={<NotFoundPage />} />
              </Route>
            </Routes>
          </BrowserRouter>
        </SignalRProvider>
      </QueryClientProvider>
    </MantineProvider>
  )
}
