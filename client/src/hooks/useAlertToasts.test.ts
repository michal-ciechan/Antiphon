import { act, renderHook, waitFor } from '@testing-library/react'
import type { HubConnection } from '@microsoft/signalr'
import { notifications } from '@mantine/notifications'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { apiGet } from '../api/client'
import { useConnectionStore } from '../stores/connectionStore'
import { useAlertToasts } from './useAlertToasts'

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))
vi.mock('../api/client', () => ({ apiGet: vi.fn() }))

beforeEach(() => {
  vi.clearAllMocks()
  vi.mocked(apiGet).mockResolvedValue([])
})

afterEach(() => {
  useConnectionStore.getState().setStatus('disconnected')
  sessionStorage.clear()
})

it('delivers one operator toast per incident across partial publication, replay and remount', () => {
  const desktop = vi.fn(class { static permission = 'granted' })
  Object.defineProperty(desktop, 'permission', { value: 'granted' })
  vi.stubGlobal('Notification', desktop)
  const hidden = vi.spyOn(document, 'hidden', 'get').mockReturnValue(true)
  const callbacks = new Map<string, (value: object) => void>()
  const connection = { on: (name: string, callback: (value: object) => void) => callbacks.set(name, callback),
    off: (name: string) => callbacks.delete(name) }
  const ref = { current: connection as unknown as HubConnection }
  const first = { id: 'test-1101', severity: 'Critical', title: 'Overdue', source: 'ChannelBridge' }
  const second = { ...first, id: 'test-1102' }
  const mount = () => renderHook(() => useAlertToasts(ref))
  const view = mount()
  act(() => callbacks.get('AlertRaised')!(first))
  act(() => callbacks.get('AlertRaised')!(first))
  expect(notifications.show).toHaveBeenCalledTimes(1)
  act(() => callbacks.get('AgentChanged')!({ operatorAlert: first }))
  view.unmount()
  const resumed = mount()
  act(() => callbacks.get('AlertRaised')!(first))
  act(() => callbacks.get('AgentChanged')!({ operatorAlert: second }))
  expect(vi.mocked(notifications.show).mock.calls.map(([toast]) => toast.id)).toEqual([first.id, second.id])
  expect(desktop).toHaveBeenCalledTimes(2)
  resumed.unmount()
  hidden.mockRestore()
  vi.unstubAllGlobals()
})

it('replays an open operator incident once after both live broadcasts were missed', async () => {
  const incident = { id: 'missed', severity: 'Critical', title: 'Channel reply overdue', source: 'ChannelBridge' }
  vi.mocked(apiGet).mockResolvedValue([incident])
  const callbacks = new Map<string, (value: object) => void>()
  const ref = { current: {
    on: (name: string, callback: (value: object) => void) => callbacks.set(name, callback),
    off: (name: string) => callbacks.delete(name),
  } as unknown as HubConnection }

  renderHook(() => useAlertToasts(ref))
  act(() => useConnectionStore.getState().setStatus('connected'))
  await waitFor(() => expect(notifications.show).toHaveBeenCalledTimes(1))
  expect(vi.mocked(notifications.show).mock.calls[0][0].id).toBe(incident.id)
  await act(async () => window.dispatchEvent(new Event('focus')))
  act(() => callbacks.get('AlertRaised')!(incident))
  act(() => callbacks.get('AgentChanged')!({ operatorAlert: incident }))
  expect(notifications.show).toHaveBeenCalledTimes(1)
})
