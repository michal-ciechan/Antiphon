import { Menu, type MenuProps } from '@mantine/core'
import { useRef } from 'react'

/**
 * A menu whose items can open a dialog. Use it in place of `Menu` there; its parts stay `Menu.Target`, `Menu.Item` and so on.
 *
 * Mantine's menu gives the focus back to its button 10 ms after it closes, also when the clicked item opened a dialog: what is typed next goes
 * to the button, and a space opens the menu again (GitHub #379, #380). This one gives it back at once, before the dialog opens. The dialog then
 * takes the focus and keeps it, and gives it back to the button when it closes.
 */
export function ActionMenu({ onOpen, onClose, ...props }: Omit<MenuProps, 'returnFocus'>) {
  const button = useRef<Element | null>(null)
  return (
    <Menu
      {...props}
      returnFocus={false}
      onOpen={() => {
        button.current = document.activeElement
        onOpen?.()
      }}
      onClose={() => {
        if (button.current instanceof HTMLElement) button.current.focus({ preventScroll: true })
        onClose?.()
      }}
    />
  )
}
