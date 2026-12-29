import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

export default { title: 'Suggestions/Attention' } satisfies Meta

const page = (id: string, name: string): StoryObj => ({ name, render: () => <SuggestionPage id={id} /> })

export const TestsRed = page('master-ci-tests-red', 'Badge: Tests red')
export const MasterCi = page('master-ci-named', 'Badge: Master CI')
export const GitHubCi = page('master-ci-github', 'Badge: GitHub CI')
export const NotOnGitHub = page('push-not-on-github', 'Refused push: Not on GitHub')
export const GitHubRefused = page('push-github-refused', 'Refused push: GitHub refused')
