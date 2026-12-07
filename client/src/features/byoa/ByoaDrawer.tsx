import { Alert, Anchor, Badge, Box, Button, Code, Drawer, Group, SegmentedControl, Stack, Switch, Tabs, Text } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useMemo, useState } from 'react'
import { TbBraces, TbCheck, TbCopy, TbKey } from 'react-icons/tb'
import { Link, useLocation } from 'react-router'
import { getApiErrorMessage } from '../../api/client'
import { BYOA_KEY_ENV, BYOA_KEY_HEADER } from '../../api/byoa'
import { mergeByoaContext, useByoaContextStore, type ByoaGuideArea } from './byoaContext'
import { copyByoaJson, copyByoaText } from './byoaClipboard'
import { buildByoaJson, buildByoaPrompt, formatByoaSize, type ByoaOneOffKey } from './byoaPrompt'
import { BYOA_SHORTCUT_LABEL } from './byoaShortcut'
import { ByoaIcon } from './ByoaIcon'
import { useByoaAuthMode, useCreateByoaKey } from './useByoa'

type OneOffAccess = 'read' | 'change'

/** The scopes a one-off key gets for a guide area. Never an approve scope. */
const ONE_OFF_SCOPES: Record<ByoaGuideArea, Record<OneOffAccess, string[]>> = {
  reviews: { read: ['reviews.read'], change: ['reviews.read', 'reviews.dryrun', 'reviews.write'] },
  'cards-and-agents': { read: ['cards.read', 'agents.read'], change: ['cards.read', 'cards.write', 'agents.read', 'agents.write'] },
  experiments: { read: ['experiments.read'], change: ['experiments.read', 'experiments.write', 'experiments.run'] },
  // GitHub #185: a one-off key may schedule prompts and card moves, never spend.
  schedules: { read: ['schedules.read'], change: ['schedules.read', 'schedules.write'] },
}

/**
 * GitHub #113: "Talk to AI about what I see". The drawer shows the exact text that will be copied: an instruction block
 * (what Antiphon is, how to authenticate, what not to do) and this page's context (route, tab, filters, ids, visible
 * state, the selection, links and API routes). Toggles choose bodies, diffs and selected items only; the size updates
 * as they change. Copy prompt copies the text; Copy JSON copies the same context as `application/json` where the
 * clipboard supports it. The key is never in the copy unless a short-lived key is made for it here.
 */
export function ByoaDrawer({ opened, onClose }: { opened: boolean; onClose: () => void }) {
  const location = useLocation()
  const page = useByoaContextStore((s) => s.page?.contribution ?? null)
  const selectionMap = useByoaContextStore((s) => s.selections)
  const auth = useByoaAuthMode(opened)
  const createKey = useCreateByoaKey()
  const [tab, setTab] = useState<string | null>('agent')
  const [includeBodies, setIncludeBodies] = useState(true)
  const [includeDiffs, setIncludeDiffs] = useState(false)
  const [selectedOnly, setSelectedOnly] = useState(false)
  const [access, setAccess] = useState<OneOffAccess>('read')
  const [oneOffKey, setOneOffKey] = useState<ByoaOneOffKey | null>(null)
  const [copied, setCopied] = useState<'prompt' | 'json' | null>(null)

  const origin = typeof window === 'undefined' ? '' : window.location.origin
  const baseUrl = auth.data?.baseUrl ?? origin
  const context = useMemo(
    () => mergeByoaContext(page, Object.values(selectionMap), { pathname: location.pathname, search: location.search }, origin),
    [page, selectionMap, location.pathname, location.search, origin],
  )
  const options = {
    includeBodies,
    includeDiffs,
    selectedOnly,
    baseUrl,
    login: auth.data?.viewerLogin ?? null,
    auth: auth.data ?? null,
    oneOffKey,
    serverVersion: `UI build ${__ANTIPHON_SHA__.slice(0, 12)}`,
  }
  // Built only while open: a closed drawer does no work when a page's context changes.
  const text = opened ? buildByoaPrompt(context, options) : ''
  const json = opened ? buildByoaJson(context, options) : ''
  const guide = context.guide
  const keysReachApp = auth.data?.keysReachApp ?? true

  const close = () => {
    // The short-lived key lives only in this drawer: closing forgets it.
    setOneOffKey(null)
    setCopied(null)
    onClose()
  }

  const copyPrompt = async () => {
    try {
      await copyByoaText(text)
      setCopied('prompt')
    } catch (error) {
      notifications.show({ color: 'danger', title: 'Could not copy', message: getApiErrorMessage(error, 'The clipboard refused the text.') })
    }
  }

  const copyJson = async () => {
    try {
      const format = await copyByoaJson(json)
      setCopied('json')
      notifications.show({ color: 'gray', message: format === 'application/json' ? 'Copied as application/json.' : 'Copied the JSON as text (this browser cannot put application/json on the clipboard).' })
    } catch (error) {
      notifications.show({ color: 'danger', title: 'Could not copy', message: getApiErrorMessage(error, 'The clipboard refused the JSON.') })
    }
  }

  const makeOneOffKey = () => {
    const scopes = ONE_OFF_SCOPES[guide ?? 'reviews'][access]
    createKey.mutate(
      { oneOff: true, scopes, name: `one-off: ${context.page.title}`.slice(0, 100) },
      {
        onSuccess: (created) => setOneOffKey({ secret: created.secret, scopes: created.key.scopes, expiresAt: created.key.expiresAt }),
        onError: (error) => notifications.show({ color: 'danger', title: 'Could not make a key', message: getApiErrorMessage(error, 'The key was not made.') }),
      },
    )
  }

  return (
    <Drawer
      opened={opened}
      onClose={close}
      position="right"
      size="min(760px, 100vw)"
      title={
        <Group gap={10} wrap="nowrap">
          <ByoaIcon size={22} />
          <Box>
            <Text fw={700}>Talk to AI about what I see</Text>
            <Text size="xs" c="dimmed">
              BYOA (bring your own agent): copy this page for an agent on your machine · {BYOA_SHORTCUT_LABEL}
            </Text>
          </Box>
        </Group>
      }
      data-testid="byoa-drawer"
    >
      <Tabs value={tab} onChange={setTab}>
        <Tabs.List>
          <Tabs.Tab value="agent" leftSection={<ByoaIcon size={14} />}>
            BYOA: for your agent
          </Tabs.Tab>
          <Tabs.Tab value="you">For you</Tabs.Tab>
        </Tabs.List>

        <Tabs.Panel value="you" pt="sm">
          <Stack gap="xs">
            <Text size="sm">
              Copy the prompt and paste it into Claude Code, Codex or any agent with a shell. It says what Antiphon is, how the agent authenticates, what it
              must not do, and what is on this page right now: {context.page.title}.
            </Text>
            <Text size="sm">
              The agent acts as you with a BYOA key. Make one under your user menu → <Anchor component={Link} to="/byoa/keys" onClick={close}>BYOA keys</Anchor>, then set{' '}
              <Code>{BYOA_KEY_ENV}</Code> where the agent runs. The copied text never contains a key unless you make a short-lived one here.
            </Text>
          </Stack>
        </Tabs.Panel>

        <Tabs.Panel value="agent" pt="sm">
          <Stack gap="xs">
            <AuthLine mode={auth.data?.mode ?? null} keysReachApp={keysReachApp} deviceFlowCommand={auth.data?.deviceFlowCommand ?? null} proxyScheme={auth.data?.proxyAuthorizationScheme ?? null} loading={auth.isLoading} />
            <Group gap="lg" wrap="wrap">
              <Switch size="xs" checked={includeBodies} onChange={(e) => setIncludeBodies(e.currentTarget.checked)} label="Bodies" data-testid="byoa-toggle-bodies" />
              <Switch size="xs" checked={includeDiffs} onChange={(e) => setIncludeDiffs(e.currentTarget.checked)} label="Diffs" data-testid="byoa-toggle-diffs" />
              <Switch
                size="xs"
                checked={selectedOnly}
                onChange={(e) => setSelectedOnly(e.currentTarget.checked)}
                label="Selected items only"
                data-testid="byoa-toggle-selected"
              />
            </Group>

            {keysReachApp && (
              <Group gap="sm" wrap="wrap" align="center">
                {oneOffKey ? (
                  <Alert color="warning" variant="light" p="xs" icon={<TbKey size={16} />} style={{ flex: 1 }} data-testid="byoa-one-off-warning">
                    <Group justify="space-between" wrap="nowrap" gap="xs">
                      <Text size="xs">
                        The copy now holds a short-lived key that acts as you ({oneOffKey.scopes.join(', ')}). Paste it only into your own agent. Closing the drawer forgets it.
                      </Text>
                      <Button size="compact-xs" variant="subtle" color="gray" onClick={() => setOneOffKey(null)}>
                        Remove
                      </Button>
                    </Group>
                  </Alert>
                ) : (
                  <>
                    <SegmentedControl
                      size="xs"
                      value={access}
                      onChange={(v) => setAccess(v as OneOffAccess)}
                      data={[
                        { value: 'read', label: 'Read only' },
                        { value: 'change', label: 'May change things' },
                      ]}
                    />
                    <Button size="xs" variant="default" leftSection={<TbKey size={14} />} loading={createKey.isPending} onClick={makeOneOffKey} data-testid="byoa-one-off">
                      Include a short-lived key
                    </Button>
                    <Text size="xs" c="dimmed">
                      Off by default: the text says to read the key from <Code fz={10}>{BYOA_KEY_ENV}</Code>.
                    </Text>
                  </>
                )}
              </Group>
            )}

            <Code block fz={11.5} mah="52vh" style={{ overflow: 'auto', whiteSpace: 'pre-wrap' }} data-testid="byoa-preview">
              {text}
            </Code>

            <Group justify="space-between" wrap="wrap" gap="xs">
              <Group gap={6}>
                <Badge variant="light" color="gray" radius="sm" tt="none" data-testid="byoa-size">
                  {formatByoaSize(text)}
                </Badge>
                <Text size="xs" c="dimmed">
                  {context.selection.length} selected · {selectedOnly ? 0 : context.items.length} visible · {context.apiRoutes.length} routes
                </Text>
              </Group>
              <Group gap="xs">
                <Button size="sm" variant="default" leftSection={copied === 'json' ? <TbCheck size={16} /> : <TbBraces size={16} />} onClick={() => void copyJson()} data-testid="byoa-copy-json">
                  {copied === 'json' ? 'Copied JSON' : 'Copy JSON'}
                </Button>
                <Button size="sm" color={copied === 'prompt' ? 'success' : undefined} leftSection={copied === 'prompt' ? <TbCheck size={16} /> : <TbCopy size={16} />} onClick={() => void copyPrompt()} data-testid="byoa-copy-prompt">
                  {copied === 'prompt' ? 'Copied' : 'Copy prompt'}
                </Button>
              </Group>
            </Group>

            <Group gap="md" wrap="wrap">
              {guide && (
                <>
                  <Anchor component={Link} to={`/byoa/${guide}`} size="xs" onClick={close} data-testid="byoa-guide-link">
                    The {guide.replace(/-/g, ' ')} guide
                  </Anchor>
                  <Anchor href={`/byoa/${guide}.md`} target="_blank" rel="noreferrer" size="xs">
                    {guide}.md (for agents)
                  </Anchor>
                </>
              )}
              <Anchor component={Link} to="/byoa/index" size="xs" onClick={close}>
                All BYOA guides
              </Anchor>
              <Anchor component={Link} to="/byoa/keys" size="xs" onClick={close}>
                BYOA keys
              </Anchor>
            </Group>
            {createKey.error && <Text size="xs" c="danger">{getApiErrorMessage(createKey.error, 'The key was not made.')}</Text>}
          </Stack>
        </Tabs.Panel>
      </Tabs>
    </Drawer>
  )
}

function AuthLine({
  mode,
  keysReachApp,
  deviceFlowCommand,
  proxyScheme,
  loading,
}: {
  mode: string | null
  keysReachApp: boolean
  deviceFlowCommand: string | null
  proxyScheme: string | null
  loading: boolean
}) {
  if (loading) return <Text size="xs" c="dimmed">Checking how agents sign in here…</Text>
  if (!keysReachApp)
    return (
      <Alert color="active" variant="light" p="xs" data-testid="byoa-auth-device-flow">
        <Text size="xs">
          This instance is behind an authenticating gateway ({mode}) that does not pass BYOA keys through. The agent mints a bearer token instead:
        </Text>
        {deviceFlowCommand ? (
          <Code block fz={11} mt={4}>
            {deviceFlowCommand}
          </Code>
        ) : (
          <Text size="xs" mt={4} c="dimmed">
            No device-flow command is configured (Byoa:Gateway:DeviceFlowCommand). Ask your operator, or see the BYOA reference.
          </Text>
        )}
      </Alert>
    )
  return (
    <Text size="xs" c="dimmed" data-testid="byoa-auth-key">
      {mode === 'sign-in' ? 'Sign-in is on here; a BYOA key stands in for it. ' : ''}The agent sends <Code fz={10}>{BYOA_KEY_HEADER}</Code> with the key from{' '}
      <Code fz={10}>{BYOA_KEY_ENV}</Code>.
      {proxyScheme && (
        <>
          {' '}This page came through a proxy that authenticates with <Code fz={10}>Authorization: {proxyScheme}</Code>; the agent sends that
          header too, obtained the way you obtain it, and keeps the key in <Code fz={10}>{BYOA_KEY_HEADER}</Code>.
        </>
      )}
    </Text>
  )
}
