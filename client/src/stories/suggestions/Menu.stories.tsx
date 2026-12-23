import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

export default { title: 'Suggestions/Menu' } satisfies Meta

const page = (id: string, name: string): StoryObj => ({ name, render: () => <SuggestionPage id={id} /> })

export const SideMenu = page('side-menu', 'Side menu')
export const PhoneMenu = page('phone-menu', 'Menu button on a phone')
export const MenuCut = page('menu-cut', 'Top menu on one line')
