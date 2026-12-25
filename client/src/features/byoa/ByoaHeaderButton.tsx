import { ActionIcon, Tooltip } from '@mantine/core'
import { useByoaUiStore } from './byoaContext'
import { BYOA_SHORTCUT_LABEL, useByoaShortcut } from './byoaShortcut'
import { ByoaDrawer } from './ByoaDrawer'
import { ByoaIcon } from './ByoaIcon'

/**
 * GitHub #113: the always-visible BYOA button in the app header, on every page, with the Alt+Shift+B shortcut. It opens
 * the "Talk to AI about what I see" drawer for whatever page is showing.
 */
export function ByoaHeaderButton() {
  const opened = useByoaUiStore((s) => s.opened)
  const toggle = useByoaUiStore((s) => s.toggle)
  const close = useByoaUiStore((s) => s.close)
  useByoaShortcut()
  const label = `BYOA: talk to your AI agent about this page (${BYOA_SHORTCUT_LABEL})`
  return (
    <>
      <Tooltip label={label} withArrow position="bottom">
        <ActionIcon variant="subtle" color="gray" size="lg" aria-label={label} onClick={toggle} data-testid="byoa-button">
          <ByoaIcon size={20} />
        </ActionIcon>
      </Tooltip>
      <ByoaDrawer opened={opened} onClose={close} />
    </>
  )
}
