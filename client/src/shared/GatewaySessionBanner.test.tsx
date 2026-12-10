import { MantineProvider } from '@mantine/core'
import { fireEvent, render, screen } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { GATEWAY_SESSION_EXPIRED_MESSAGE, rememberGatewayMode, resetGatewaySessionForTests } from '../api/gatewaySession'
import { redirectToSignInIfRequired, resetApiClientForTests } from '../api/client'
import { GatewaySessionBanner } from './GatewaySessionBanner'

describe('GatewaySessionBanner', () => {
  beforeEach(() => {
    resetApiClientForTests()
  })

  it('is absent until a gateway reload has already been used', () => {
    resetGatewaySessionForTests()
    render(
      <MantineProvider forceColorScheme="dark">
        <GatewaySessionBanner />
      </MantineProvider>,
    )
    expect(screen.queryByTestId('gateway-session-expired')).toBeNull()
  })

  it('shows the expired-session message and a button that signs in again', async () => {
    rememberGatewayMode('header-identity')
    sessionStorage.setItem('antiphon.gatewayReloadAt', String(Date.now()))
    const navigate = vi.fn()
    expect(await redirectToSignInIfRequired(new Response('OAuth flow failed.', { status: 401 }), navigate)).toBe(true)
    expect(navigate).not.toHaveBeenCalled()

    const onSignIn = vi.fn()
    render(
      <MantineProvider forceColorScheme="dark">
        <GatewaySessionBanner onSignIn={onSignIn} />
      </MantineProvider>,
    )
    expect(screen.getByText(GATEWAY_SESSION_EXPIRED_MESSAGE)).toBeInTheDocument()
    fireEvent.click(screen.getByTestId('gateway-session-sign-in'))
    expect(onSignIn).toHaveBeenCalledOnce()
  })
})
