import { Badge, ThemeIcon, Tooltip } from '@mantine/core'
import { useViewportSize } from '@mantine/hooks'
import { TbLoader, TbWifi, TbWifiOff } from 'react-icons/tb'
import { useConnectionStore } from '../stores/connectionStore'

export function RebelLogo({ size = 20 }: { size?: number }) {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 100 100"
      fill="currentColor"
      xmlns="http://www.w3.org/2000/svg"
    >
      <path d="
        M50,8
        C48,14 42,20 36,24
        L14,17 L30,36
        C20,43 12,53 10,63
        L32,57
        C27,66 25,75 29,83
        L42,71 L43,91
        L50,79
        L57,91 L58,71
        L71,83
        C75,75 73,66 68,57
        L90,63
        C88,53 80,43 70,36
        L86,17 L64,24
        C58,20 52,14 50,8Z
      " />
    </svg>
  )
}

export function ConnectionIndicator() {
  const status = useConnectionStore((s) => s.status)

  const config = {
    connected:    { icon: TbWifi,    color: 'green',  label: 'Connected' },
    connecting:   { icon: TbLoader,  color: 'yellow', label: 'Connecting...' },
    reconnecting: { icon: TbLoader,  color: 'orange', label: 'Reconnecting...' },
    disconnected: { icon: TbWifiOff, color: 'red',    label: 'Disconnected — retrying' },
  }[status]

  return (
    <Tooltip label={config.label} withArrow>
      <ThemeIcon variant="subtle" color={config.color} size="sm">
        <config.icon size={16} />
      </ThemeIcon>
    </Tooltip>
  )
}

// Dev-only live viewport readout so you can read your phone's real CSS viewport size.
export function ViewportBadge({ bottom = 8 }: { bottom?: number }) {
  const { width, height } = useViewportSize()
  if (!import.meta.env.DEV || width === 0) return null
  return (
    <Badge
      variant="filled"
      color="dark"
      radius="sm"
      style={{
        position: 'fixed',
        bottom,
        right: 8,
        zIndex: 1000,
        fontFamily: 'var(--mantine-font-family-monospace)',
        opacity: 0.65,
        pointerEvents: 'none',
      }}
    >
      {width} × {height}
    </Badge>
  )
}
