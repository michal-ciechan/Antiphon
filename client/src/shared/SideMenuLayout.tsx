import { ActionIcon, AppShell, Avatar, Box, Drawer, Group, HoverCard, ScrollArea, SimpleGrid, Text, Tooltip } from '@mantine/core'
import { useLocalStorage, useMediaQuery } from '@mantine/hooks'
import { useState } from 'react'
import {
  TbBook, TbBug, TbChevronDown, TbChevronRight, TbHelp, TbLayoutSidebarLeftCollapse, TbLayoutSidebarLeftExpand, TbMenu2,
} from 'react-icons/tb'
import { Link, Outlet, useLocation } from 'react-router'
import { useAgentTaskListSummary } from '../api/agentTasks'
import { useNeedsMeCount } from '../api/teamHome'
import { useByoaUiStore } from '../features/byoa/byoaContext'
import { ByoaHeaderButton } from '../features/byoa/ByoaHeaderButton'
import { ByoaIcon } from '../features/byoa/ByoaIcon'
import { useNeedsMeNotifier } from '../features/teamHome/useNeedsMeNotifier'
import { useConnectionStore } from '../stores/connectionStore'
import { ConnectionIndicator, RebelLogo, ViewportBadge } from './LayoutParts'
import { currentEntry, menuGroups, storybookUrl, type MenuItem } from './menuItems'
import { ReportBugTrigger } from './ReportBugTrigger'
import classes from './SideMenu.module.css'
import { useSuggestion } from './suggestions'
import { UserMenu } from './UserMenu'

interface Count {
  n: number
  tone?: 'danger' | 'warning'
  says: string
}
type Counts = Record<string, Count[]>

/** Also raises the browser's "something needs you" notice, which the old header badge did. */
function useMenuCounts(): Counts {
  const needsMe = useNeedsMeCount()
  const newest = needsMe.data?.newest?.[0]
  useNeedsMeNotifier(needsMe.data?.ids ?? null, newest?.title ?? null, newest?.link ?? '/')
  const tasks = useAgentTaskListSummary()
  const states = tasks.data?.byStatus ?? {}
  const running = (states.Working ?? 0) + (states.Dispatched ?? 0)
  const blocked = states.Blocked ?? 0
  const list: [string, Count][] = [
    ['/', { n: needsMe.data?.count ?? 0, tone: 'danger', says: 'need you' }],
    ['/cockpit', { n: blocked, tone: 'warning', says: 'waiting for an answer' }],
    ['/cockpit', { n: running, says: 'running' }],
  ]
  const counts: Counts = {}
  for (const [to, count] of list) if (count.n > 0) (counts[to] ??= []).push(count)
  return counts
}

function CountPills({ counts, first = false }: { counts?: Count[]; first?: boolean }) {
  if (!counts) return null
  return (
    <span className={classes.counts}>
      {(first ? counts.slice(0, 1) : counts).map((count) => (
        <span key={count.says} className={classes.count} data-tone={count.tone} title={`${count.n} ${count.says}`}>
          {count.n > 99 ? '99+' : count.n}
        </span>
      ))}
    </span>
  )
}

const spoken = (item: MenuItem, counts?: Count[]) =>
  counts ? `${item.label}, ${counts.map((count) => `${count.n} ${count.says}`).join(', ')}` : undefined

function Entry({ item, current, counts, child = false }: { item: MenuItem; current: string | null; counts?: Count[]; child?: boolean }) {
  return (
    <Link to={item.to} className={`${classes.item} ${child ? classes.child : ''}`} data-current={current === item.to || undefined}
      aria-current={current === item.to ? 'page' : undefined} aria-label={spoken(item, counts)}>
      <item.icon size={child ? 14 : 17} />
      <span className={classes.label}>{item.label}</span>
      <CountPills counts={counts} />
    </Link>
  )
}

function WideItem({ item, current, counts }: { item: MenuItem; current: string | null; counts: Counts }) {
  const holdsCurrent = item.children?.some((child) => child.to === current) ?? false
  const [open, setOpen] = useLocalStorage<boolean | null>({ key: `antiphon-menu-open-${item.label}`, defaultValue: null })
  if (!item.children) return <Entry item={item} current={current} counts={counts[item.to]} />
  const shown = open ?? (holdsCurrent || current === item.to)
  return (
    <>
      <Box pos="relative">
        <Entry item={item} current={current} counts={counts[item.to]} />
        <ActionIcon variant="subtle" c="dimmed" color="gray" size={22} pos="absolute" right={3} top={3} aria-expanded={shown}
          aria-label={`${shown ? 'Hide' : 'Show'} pages under ${item.label}`} onClick={() => setOpen(!shown)}>
          {shown ? <TbChevronDown size={13} /> : <TbChevronRight size={13} />}
        </ActionIcon>
      </Box>
      {shown && item.children.map((child) => <Entry key={child.to} item={child} current={current} child />)}
    </>
  )
}

function NarrowItem({ item, current, counts }: { item: MenuItem; current: string | null; counts?: Count[] }) {
  const here = current === item.to || item.children?.some((child) => child.to === current)
  const link = (
    <Link to={item.to} className={`${classes.item} ${classes.narrow}`} data-current={here || undefined}
      aria-current={current === item.to ? 'page' : undefined} aria-label={spoken(item, counts) ?? item.label}>
      <item.icon size={19} />
      <CountPills counts={counts} first />
    </Link>
  )
  if (!item.children) return <Tooltip label={spoken(item, counts) ?? item.label} position="right" withArrow>{link}</Tooltip>
  return (
    <HoverCard position="right-start" shadow="md" openDelay={80} withinPortal>
      <HoverCard.Target>{link}</HoverCard.Target>
      <HoverCard.Dropdown p={6}>
        {[item, ...item.children].map((entry) => <Entry key={entry.to} item={entry} current={current} />)}
      </HoverCard.Dropdown>
    </HoverCard>
  )
}

function Person() {
  return (
    <UserMenu
      fallback={
        <Tooltip label="May the Force be with you, Admin" withArrow position="right">
          <Avatar radius="xl" size="sm" color="active"><RebelLogo size={18} /></Avatar>
        </Tooltip>
      }
    />
  )
}

function StorybookEntry({ narrow = false }: { narrow?: boolean }) {
  if (!import.meta.env.DEV) return null
  return (
    <a href={storybookUrl()} target="_blank" rel="noreferrer" title="Open Storybook (dev)" aria-label="Storybook"
      className={`${classes.item} ${narrow ? classes.narrow : ''}`}>
      <TbBook size={narrow ? 19 : 17} />
      {!narrow && <span className={classes.label}>Storybook ↗</span>}
    </a>
  )
}

function DesktopMenu({ narrow, onToggle, counts, current }: { narrow: boolean; onToggle: () => void; counts: Counts;
  current: string | null }) {
  const groups = menuGroups(useSuggestion('needs-you-links'))
  const toggleLabel = narrow ? 'Show names' : 'Show icons only'
  return (
    <>
      <Group justify={narrow ? 'center' : 'space-between'} gap={0} px={narrow ? 0 : 10} h={42} wrap="nowrap" style={{ flexShrink: 0 }}>
        {!narrow && (
          <Text component={Link} to="/" size="lg" fw={700} variant="gradient" gradient={{ from: 'active', to: 'cyan', deg: 45 }}>
            Antiphon
          </Text>
        )}
        <Tooltip label={toggleLabel} position="right" withArrow>
          <ActionIcon variant="subtle" color="gray" onClick={onToggle} aria-label={toggleLabel}>
            {narrow ? <TbLayoutSidebarLeftExpand size={18} /> : <TbLayoutSidebarLeftCollapse size={18} />}
          </ActionIcon>
        </Tooltip>
      </Group>
      <ScrollArea scrollbarSize={6} style={{ flex: 1, minHeight: 0 }} px={6} type="hover">
        <nav aria-label="Main">
          {groups.map((group, index) => (
            <Box key={group.title} component="section" aria-label={group.title}>
              {!narrow && <div className={classes.title}>{group.title}</div>}
              {narrow && index > 0 && <div className={classes.rule} />}
              {group.items.map((item) => narrow
                ? <NarrowItem key={item.to} item={item} current={current} counts={counts[item.to]} />
                : <WideItem key={item.to} item={item} current={current} counts={counts} />)}
            </Box>
          ))}
          <StorybookEntry narrow={narrow} />
        </nav>
      </ScrollArea>
      <Group gap={narrow ? 2 : 4} py={6} px={narrow ? 0 : 8} justify={narrow ? 'center' : 'space-between'} wrap="nowrap"
        style={{ flexDirection: narrow ? 'column' : 'row', flexShrink: 0, borderTop: '1px solid var(--mantine-color-default-border)' }}>
        <ByoaHeaderButton />
        <Tooltip label="Guides: set up Antiphon" withArrow position="top">
          <ActionIcon component={Link} to="/guides" variant="subtle" color="gray" size="lg" aria-label="Guides">
            <TbHelp size={20} />
          </ActionIcon>
        </Tooltip>
        <ReportBugTrigger>
          {(open) => (
            <Tooltip label="Report bug" withArrow position="top">
              <ActionIcon variant="subtle" color="gray" size="lg" aria-label="Report bug" onClick={open}><TbBug size={18} /></ActionIcon>
            </Tooltip>
          )}
        </ReportBugTrigger>
        <ConnectionIndicator />
        <Person />
      </Group>
    </>
  )
}

const TABS = ['/', '/cockpit', '/boards', '/reviews']

function PhoneMenu({ counts, current }: { counts: Counts; current: string | null }) {
  const { key } = useLocation()
  // Open for one page only, so going anywhere closes it.
  const [openAt, setOpenAt] = useState<string | null>(null)
  const status = useConnectionStore((s) => s.status)
  const toggleByoa = useByoaUiStore((s) => s.toggle)
  const groups = menuGroups(useSuggestion('needs-you-links'))
  const items = groups.flatMap((group) => group.items)
  const holder = items.find((item) => item.to === current || item.children?.some((child) => child.to === current))?.to
  const tabs = TABS.map((to) => items.find((item) => item.to === to)!)
  return (
    <ReportBugTrigger>
      {(reportBug) => (
        <>
          <Group component="nav" aria-label="Main" gap={0} wrap="nowrap">
            {tabs.map((item) => (
              <Link key={item.to} to={item.to} className={classes.tab} data-current={holder === item.to || undefined}
                aria-current={current === item.to ? 'page' : undefined} aria-label={spoken(item, counts[item.to])}>
                <item.icon size={21} />
                {item.label}
                <CountPills counts={counts[item.to]} first />
              </Link>
            ))}
            <button type="button" className={classes.tab} style={{ background: 'none', border: 0, font: 'inherit', fontSize: 11 }}
              data-current={(current !== null && !TABS.includes(holder ?? '')) || undefined} aria-haspopup="dialog"
              onClick={() => setOpenAt(openAt === key ? null : key)}>
              <TbMenu2 size={21} />
              More
              {status === 'disconnected' && <CountPills counts={[{ n: 1, tone: 'danger', says: 'connection lost' }]} />}
            </button>
          </Group>
          <Drawer opened={openAt === key} onClose={() => setOpenAt(null)} position="bottom" size="82%" title="Menu" hiddenFrom="sm"
            classNames={{ body: classes.sheet }}
              styles={{ header: { minHeight: 44, padding: '4px 12px' }, body: { padding: '0 12px 16px' } }}>
            <Group justify="space-between" wrap="nowrap" pb={6} style={{ borderBottom: '1px solid var(--mantine-color-default-border)' }}>
              <Group gap="xs" wrap="nowrap"><Person /><ConnectionIndicator /></Group>
              <Group gap={2} wrap="nowrap">
                <button type="button" className={classes.item} style={{ background: 'none', border: 0, width: 'auto' }}
                  onClick={() => { setOpenAt(null); toggleByoa() }}>
                  <ByoaIcon size={18} />Ask AI
                </button>
                <Link to="/guides" className={classes.item} style={{ width: 'auto' }}><TbHelp size={18} />Help</Link>
                <button type="button" className={classes.item} style={{ background: 'none', border: 0, width: 'auto' }}
                  onClick={() => { setOpenAt(null); reportBug() }}>
                  <TbBug size={18} />Report bug
                </button>
              </Group>
            </Group>
            {groups.map((group) => (
              <Box key={group.title} component="section" aria-label={group.title}>
                <div className={classes.title}>{group.title}</div>
                <SimpleGrid cols={2} spacing={4} verticalSpacing={0}>
                  {group.items.map((item) => <Entry key={item.to} item={item} current={current} counts={counts[item.to]} />)}
                </SimpleGrid>
                {group.items.map((item) => item.children && (
                  <SimpleGrid key={item.to} cols={2} spacing={4} verticalSpacing={0}>
                    {item.children.map((child) => <Entry key={child.to} item={child} current={current} child />)}
                  </SimpleGrid>
                ))}
              </Box>
            ))}
            <StorybookEntry />
          </Drawer>
        </>
      )}
    </ReportBugTrigger>
  )
}

/** The app frame with the menu down the side, or along the bottom on a phone. There is no top bar: all it held is in the menu. */
export function SideMenuLayout() {
  const { pathname } = useLocation()
  const phone = useMediaQuery('(max-width: 47.99em)', false, { getInitialValueInEffect: false }) ?? false
  const small = useMediaQuery('(max-width: 74.99em)', false, { getInitialValueInEffect: false }) ?? false
  const [chosen, setChosen] = useLocalStorage<boolean | null>({ key: 'antiphon-menu-narrow', defaultValue: null,
    getInitialValueInEffect: false })
  const narrow = chosen ?? small
  const counts = useMenuCounts()
  const current = currentEntry(pathname)
  return (
    <AppShell
      padding="md"
      navbar={{ width: narrow ? 52 : 184, breakpoint: 'sm', collapsed: { mobile: true } }}
      footer={{ height: 'calc(56px + env(safe-area-inset-bottom))', collapsed: !phone, offset: phone }}
      transitionDuration={0}
    >
      {!phone && (
        <AppShell.Navbar style={{ display: 'flex' }}>
          <DesktopMenu narrow={narrow} onToggle={() => setChosen(!narrow)} counts={counts} current={current} />
        </AppShell.Navbar>
      )}
      {phone && (
        <AppShell.Footer>
          <PhoneMenu counts={counts} current={current} />
          <Box style={{ display: 'none' }}><ByoaHeaderButton /></Box>
        </AppShell.Footer>
      )}
      <AppShell.Main style={{ '--app-shell-header-offset': '0px' }}>
        <Outlet />
      </AppShell.Main>
      <ViewportBadge bottom={phone ? 64 : 8} />
    </AppShell>
  )
}
