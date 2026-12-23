import type { StorybookConfig } from '@storybook/react-vite'
import { storybookAnswers } from '../scripts/storybook-answers.mjs'

const PROXY_HOSTS = ['.laptop.codeperf.net', '.desktop.codeperf.net', '.localhost.codeperf.net']

// GitHub #238: the screens capture (scripts/screens-capture.mjs) builds only the stories a change affects: STORYBOOK_STORIES is a
// JSON list of story files relative to this folder.
const stories = process.env.STORYBOOK_STORIES
  ? (JSON.parse(process.env.STORYBOOK_STORIES) as string[])
  : ['../src/**/*.stories.@(ts|tsx)']

const config: StorybookConfig = {
  stories,
  addons: [],
  framework: {
    name: '@storybook/react-vite',
    options: {},
  },
  // Storybook's MANAGER server host-checks requests (403 "Invalid host" otherwise), so allow the
  // per-machine reverse-proxy hosts here so it works behind Caddy at storybook.antiphon.<m>.codeperf.net.
  core: {
    allowedHosts: PROXY_HOSTS,
    disableWhatsNewNotifications: true,
  },
  // The "Get started" list is about setting Storybook up, not about Antiphon.
  features: { sidebarOnboardingChecklist: false },
  // The PREVIEW iframe is served by Vite, which has its own allow-list (mirrors client/vite.config.ts).
  viteFinal: (viteConfig) => {
    viteConfig.server ??= {}
    viteConfig.server.allowedHosts = PROXY_HOSTS
    // Answers given in the suggestions and the grill pack are written to a file, not only to the browser.
    viteConfig.plugins = [...(viteConfig.plugins ?? []), storybookAnswers()]
    // Force a single React copy — Storybook's pre-bundle and the app deps must share one React or
    // Mantine's hooks fail with "Cannot read properties of null (reading 'useRef')".
    viteConfig.resolve ??= {}
    viteConfig.resolve.dedupe = [...(viteConfig.resolve.dedupe ?? []), 'react', 'react-dom']
    return viteConfig
  },
}

export default config
