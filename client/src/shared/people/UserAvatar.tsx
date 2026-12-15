import { Text } from '@mantine/core'
import type { ReactNode } from 'react'

/** GitHub #289 (CARD-2517): red scaffold. The compact avatar, hover card and profile link land next. */

export type UserAvatarSize = 'sm' | 'md' | 'lg'

export interface UserAvatarProps {
  login: string | null | undefined
  displayName?: string | null
  size?: UserAvatarSize
  withName?: boolean
  link?: boolean
  hoverCard?: boolean
  note?: ReactNode
}

export function UserAvatar({ login, displayName }: UserAvatarProps) {
  return <Text component="span">{displayName ?? login}</Text>
}
