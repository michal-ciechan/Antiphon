import { Button, Menu, Modal, TextInput } from '@mantine/core'
import { useState } from 'react'
import { describe, expect, it, vi } from 'vitest'
import { renderWithProviders, screen, userEvent, waitFor } from '../test/utils'
import { ActionMenu } from './ActionMenu'

function Page({ controlled = false }: { controlled?: boolean }) {
  const [dialog, setDialog] = useState(false)
  const [opened, setOpened] = useState(false)
  return (
    <>
      <ActionMenu {...(controlled ? { opened, onChange: setOpened } : {})}>
        <Menu.Target><Button>Actions</Button></Menu.Target>
        <Menu.Dropdown><Menu.Item onClick={() => setDialog(true)}>Rename</Menu.Item></Menu.Dropdown>
      </ActionMenu>
      <Modal opened={dialog} onClose={() => setDialog(false)} title="Rename it"><TextInput label="Name" /></Modal>
    </>
  )
}

// GitHub #380
describe('a menu whose item opens a dialog', () => {
  it.each([false, true])('leaves the focus in the dialog, and gives it back to the button afterwards (controlled: %s)', async (controlled) => {
    renderWithProviders(<Page controlled={controlled} />)
    const button = screen.getByRole('button', { name: 'Actions' })
    await userEvent.click(button)
    await userEvent.click(await screen.findByRole('menuitem', { name: 'Rename' }))
    const name = await screen.findByLabelText('Name')
    const taken = vi.fn()
    button.addEventListener('focus', taken)
    await userEvent.type(name, 'a new name', { delay: 5 })
    expect(name).toHaveValue('a new name')
    expect(taken).not.toHaveBeenCalled()
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(button).toHaveFocus())
  })

  it('gives the focus back to the button when it closes without a choice', async () => {
    renderWithProviders(<Page />)
    const button = screen.getByRole('button', { name: 'Actions' })
    await userEvent.click(button)
    await screen.findByRole('menuitem', { name: 'Rename' })
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(button).toHaveFocus())
  })
})
