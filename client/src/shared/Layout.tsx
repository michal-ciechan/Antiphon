import {
  AppShell,
  Group,
  Text,
  Avatar,
  Anchor,
  Box,
  Button,
  UnstyledButton,
  Tooltip,
  Burger,
  Drawer,
  Stack,
  ActionIcon,
} from '@mantine/core'
import { useDisclosure } from '@mantine/hooks'
import { TbBug, TbHelp } from 'react-icons/tb'
import { useRef } from 'react'
import { Outlet, useLocation, useNavigate, NavLink } from 'react-router'
import { ReportBugButton } from '../features/diagnostics/ReportBugButton'
import { NeedsMeBadge } from '../features/teamHome/NeedsMeBadge'
import { ByoaHeaderButton } from '../features/byoa/ByoaHeaderButton'
import { ConnectionIndicator, RebelLogo, ViewportBadge } from './LayoutParts'
import { storybookUrl } from './menuItems'
import { SideMenuLayout } from './SideMenuLayout'
import { useSuggestion } from './suggestions'
import { TopNav } from './TopNav'
import { isCurrent } from './topNavModel'
import { UserMenu } from './UserMenu'

const NAV_ITEMS = [
  { to: '/', label: 'Home', end: true },
  { to: '/cockpit', label: 'Cockpit' },
  { to: '/inbox', label: 'Inbox' },
  { to: '/workflows', label: 'Workflows' },
  { to: '/boards', label: 'Boards' },
  { to: '/agents', label: 'Agents' },
  { to: '/schedules', label: 'Schedules' },
  { to: '/hosts', label: 'Hosts' },
  { to: '/channels', label: 'Channels' },
  { to: '/reviews', label: 'Reviews' },
  { to: '/review-queue', label: 'Review queue' },
  { to: '/scenarios', label: 'Scenarios' },
  { to: '/orchestrator', label: 'Orchestrator' },
  { to: '/settings', label: 'Settings' },
]

// Shared by the desktop header and the mobile drawer. onNavigate closes the drawer on tap.
function NavLinks({ onNavigate, markCurrent = false }: { onNavigate?: () => void; markCurrent?: boolean }) {
  const { pathname } = useLocation()
  return (
    <>
      {NAV_ITEMS.map((item) => (
        <Anchor
          key={item.to}
          component={NavLink}
          to={item.to}
          end={item.end}
          onClick={onNavigate}
          underline="never"
          c={markCurrent && isCurrent(item, pathname) ? 'var(--mantine-color-active-4)' : 'dimmed'}
          fw={500}
          style={({ isActive }: { isActive: boolean }) =>
            isActive ? { color: 'var(--mantine-color-active-4)' } : undefined
          }
        >
          {item.label}
        </Anchor>
      ))}
      {import.meta.env.DEV && (
        <Anchor
          href={storybookUrl()}
          target="_blank"
          rel="noreferrer"
          onClick={onNavigate}
          underline="never"
          c="dimmed"
          fw={500}
          title="Open Storybook (dev)"
        >
          Storybook ↗
        </Anchor>
      )}
    </>
  )
}

export function Layout() {
  return useSuggestion('side-menu') ? <SideMenuLayout /> : <TopBarLayout />
}

function TopBarLayout() {
  const oneLine = useSuggestion('menu-cut')
  const phoneFits = useSuggestion('phone-menu')
  const reportBug = useRef<HTMLDivElement>(null)
  const navigate = useNavigate()
  const [drawerOpened, { toggle: toggleDrawer, close: closeDrawer }] = useDisclosure(false)

  return (
    <AppShell header={{ height: 56 }} padding="md">
      <AppShell.Header>
        <Group h="100%" px="md" justify="space-between" wrap="nowrap">
          {/* Logo — left */}
          <UnstyledButton onClick={() => navigate('/')}>
            <Text
              size="xl"
              fw={700}
              variant="gradient"
              gradient={{ from: 'active', to: 'cyan', deg: 45 }}
            >
              Antiphon
            </Text>
          </UnstyledButton>

          {/* Nav links — center (desktop only) */}
          {oneLine ? (
            <Box visibleFrom="sm" px="md" style={{ flex: 1, minWidth: 0 }}>
              <TopNav items={NAV_ITEMS} storybook={import.meta.env.DEV ? storybookUrl() : undefined} />
            </Box>
          ) : (
            <Group gap="lg" visibleFrom="sm">
              <NavLinks />
            </Group>
          )}

          {/* Right — report-bug + connection status + user avatar + mobile burger */}
          <Group gap="sm" wrap="nowrap" style={oneLine ? { flexShrink: 0 } : undefined}>
            {/* GitHub #235: what needs the signed-in person, on every page and on phones */}
            <NeedsMeBadge />
            {/* GitHub #113: BYOA, on every page (Alt+Shift+B) */}
            <ByoaHeaderButton />
            {/* GitHub #241: help: the configuration guides, on every page */}
            <Tooltip label="Guides: set up Antiphon" withArrow position="bottom">
              <ActionIcon component={NavLink} to="/guides" variant="subtle" color="gray" size="lg" aria-label="Guides" data-testid="header-guides">
                <TbHelp size={20} />
              </ActionIcon>
            </Tooltip>
            {phoneFits ? <Box ref={reportBug} visibleFrom="sm"><ReportBugButton /></Box> : <ReportBugButton />}
            <ConnectionIndicator />
            <UserMenu
              fallback={
                <Tooltip label="May the Force be with you, Admin" withArrow position="bottom-end">
                  <Avatar radius="xl" size="sm" color="active" style={{ cursor: 'default' }}>
                    <RebelLogo size={18} />
                  </Avatar>
                </Tooltip>
              }
            />
            <Burger
              opened={drawerOpened}
              onClick={toggleDrawer}
              hiddenFrom="sm"
              size="sm"
              aria-label="Toggle navigation menu"
            />
          </Group>
        </Group>
      </AppShell.Header>

      {/* Mobile navigation drawer */}
      <Drawer
        opened={drawerOpened}
        onClose={closeDrawer}
        title="Menu"
        position="right"
        size="70%"
        hiddenFrom="sm"
      >
        <Stack gap="lg">
          <NavLinks onNavigate={closeDrawer} markCurrent={oneLine} />
          {phoneFits && (
            <Button variant="subtle" color="gray" justify="flex-start" px={0} leftSection={<TbBug size={16} />}
              onClick={() => { closeDrawer(); reportBug.current?.querySelector('button')?.click() }}>
              Report bug
            </Button>
          )}
        </Stack>
      </Drawer>

      <AppShell.Main>
        <Outlet />
      </AppShell.Main>

      <ViewportBadge />
    </AppShell>
  )
}
