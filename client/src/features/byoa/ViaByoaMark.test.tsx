import { describe, expect, it } from 'vitest'
import { renderWithProviders, screen } from '../../test/utils'
import { ViaByoaMark } from './ViaByoaMark'

/** GitHub #133: an action taken through a BYOA key is marked "via BYOA"; a direct one carries no mark. */
describe('ViaByoaMark', () => {
  it('marks an action made through a key', () => {
    renderWithProviders(<ViaByoaMark via />)
    expect(screen.getByTestId('via-byoa')).toHaveTextContent('via BYOA')
  })

  it.each([false, null, undefined])('renders nothing for a direct action (%s)', (via) => {
    renderWithProviders(<ViaByoaMark via={via} />)
    expect(screen.queryByTestId('via-byoa')).toBeNull()
  })
})
