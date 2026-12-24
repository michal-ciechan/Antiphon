import type { IconType } from 'react-icons'
import {
  TbAdjustments, TbBinaryTree, TbCalendarTime, TbChartBar, TbCoin, TbFlask, TbFolders, TbGavel, TbPencilCheck, TbGitPullRequest, TbInbox,
  TbLayoutDashboard, TbLayoutKanban, TbListCheck, TbMail, TbMap, TbMapSearch, TbMessages, TbRobot, TbRoute, TbServer, TbSettings,
  TbShieldCheck, TbSitemap, TbTestPipe,
} from 'react-icons/tb'

export interface MenuItem {
  to: string
  label: string
  icon: IconType
  /** Pages without an entry of their own that belong to this one. */
  owns?: string[]
  children?: MenuItem[]
}

export interface MenuGroup {
  title: string
  items: MenuItem[]
}

export const MENU: MenuGroup[] = [
  {
    title: 'For you',
    items: [
      { to: '/', label: 'Needs you', icon: TbInbox, owns: ['/attention'] },
      { to: '/cockpit', label: 'Cockpit', icon: TbLayoutDashboard },
      { to: '/inbox', label: 'Inbox', icon: TbMail },
    ],
  },
  {
    title: 'Work',
    items: [
      {
        to: '/boards', label: 'Boards', icon: TbLayoutKanban, owns: ['/thread'],
        children: [{ to: '/plans', label: 'Plans', icon: TbMap }],
      },
      { to: '/workflows', label: 'Workflows', icon: TbBinaryTree, owns: ['/workflow'] },
      { to: '/orchestrator', label: 'Orchestrator', icon: TbSitemap },
      { to: '/schedules', label: 'Schedules', icon: TbCalendarTime },
    ],
  },
  {
    title: 'Code review',
    items: [
      { to: '/review-queue', label: 'Review queue', icon: TbListCheck },
      {
        to: '/reviews', label: 'Reviews', icon: TbGitPullRequest, owns: ['/changes', '/review-checks'],
        children: [
          { to: '/reviews/stats/code-host', label: 'Stats', icon: TbChartBar, owns: ['/reviews/stats'] },
          { to: '/reviews/costs', label: 'Costs', icon: TbCoin },
          { to: '/reviews/evals', label: 'Evals', icon: TbFlask },
          { to: '/reviews/repos', label: 'Repos', icon: TbFolders, owns: ['/reviews/teams', '/reviews/rules'] },
          { to: '/reviews/policy', label: 'Policy', icon: TbGavel },
          { to: '/reviews/rule-changes', label: 'Rule changes', icon: TbPencilCheck },
          { to: '/reviews/routing', label: 'Model routing', icon: TbRoute },
          { to: '/reviews/coverage', label: 'Coverage', icon: TbShieldCheck },
          { to: '/reviews/context-map', label: 'Context map', icon: TbMapSearch },
          { to: '/reviews/settings', label: 'Review settings', icon: TbAdjustments },
        ],
      },
    ],
  },
  {
    title: 'Agents',
    items: [
      { to: '/agents', label: 'Agents', icon: TbRobot },
      { to: '/hosts', label: 'Hosts', icon: TbServer },
      { to: '/channels', label: 'Channels', icon: TbMessages },
    ],
  },
  {
    title: 'System',
    items: [
      { to: '/scenarios', label: 'Scenarios', icon: TbTestPipe },
      { to: '/settings', label: 'Settings', icon: TbSettings },
    ],
  },
]

/** With the one "Needs you" list (suggestion `needs-you-links`), Inbox and Review queue are kinds in it, not entries of their own. */
export function menuGroups(oneList: boolean): MenuGroup[] {
  const replaced = ['/inbox', '/review-queue']
  return oneList ? MENU.map((group) => ({ ...group, items: group.items.filter((item) => !replaced.includes(item.to)) })) : MENU
}

const under = (path: string, prefix: string) => path === prefix || (prefix !== '/' && path.startsWith(`${prefix}/`))

/** The entry for the page at `path`: the one with the longest matching address, or null for pages the menu does not list. */
export function currentEntry(path: string): string | null {
  let best: { to: string; length: number } | null = null
  const all = MENU.flatMap((group) => group.items.flatMap((item) => [item, ...(item.children ?? [])]))
  for (const item of all) {
    for (const prefix of [item.to, ...(item.owns ?? [])]) {
      if (under(path, prefix) && (!best || prefix.length > best.length)) best = { to: item.to, length: prefix.length }
    }
  }
  return best?.to ?? null
}

// Storybook is served at storybook.<app-host> behind Caddy on codeperf, else :17209 locally.
export function storybookUrl(): string {
  const { protocol, host, hostname } = window.location
  return host.endsWith('.codeperf.net') ? `${protocol}//storybook.${host}` : `${protocol}//${hostname}:17209`
}
