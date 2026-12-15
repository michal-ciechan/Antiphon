import type { ReactNode } from 'react'
import { UserAvatar } from '../../../shared/people/UserAvatar'

/**
 * A person in a review surface (queue and runs columns, gate decided-by and assignee, finding authors, run header). Since
 * GitHub #289 (CARD-2517) this is the shared compact `UserAvatar`: the alias on a stable colour, the full name on hover and in
 * `aria-label`, and a link to the profile. Null is "Unassigned".
 */
export function PersonChip({ login, displayName, size = 'sm', note }: { login: string | null; displayName?: string | null; size?: 'xs' | 'sm'; note?: ReactNode }) {
  return <UserAvatar login={login} displayName={displayName} size={size === 'xs' ? 'sm' : 'md'} note={note} />
}
