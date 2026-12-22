import { ActionIcon, Box, Group, Text, Tooltip } from '@mantine/core'
import { useDisclosure } from '@mantine/hooks'
import { useState } from 'react'
import { TbDeviceDesktop, TbServer, TbUserShare } from 'react-icons/tb'
import { Link } from 'react-router'
import { useHosts } from '../../../api/hosts'
import type { HomeTaskItemDto } from '../../../api/homeTasks'
import { useSuggestion } from '../../../shared/suggestions'
import { DelegateModal } from '../../delegations/DelegateModal'
import { displayRunner } from '../../delegations/placementModel'
import { MobileHomePage } from '../MobileHomePage'
import { HomeTaskModal } from '../tasks/HomeTaskModal'
import { Meter } from './JobFacts'
import { JobPane } from './JobPane'
import { useChosen } from './useChosen'
import { useCockpitWork } from './useCockpitWork'
import { WorkRail } from './WorkRail'

function HostStrip() {
  const hosts = useHosts()
  return (
    <Group gap={14} wrap="nowrap" c="dimmed" style={{ textDecoration: 'none', overflow: 'hidden' }}
      renderRoot={(props) => <Link to="/hosts" aria-label="Hosts" {...props} />}>
      {(hosts.data ?? []).map((host) => {
        const name = displayRunner(host.hostId)
        const Icon = name === 'Desktop' ? TbDeviceDesktop : TbServer
        const share = host.effectiveLimit ? host.inFlight / host.effectiveLimit : 0
        return (
          <Tooltip key={host.hostId} label={host.reason ?? name} withArrow>
            <Box>
              <Group gap={4} wrap="nowrap">
                <Icon size={13} />
                <Text size="xs" c={host.available ? 'dimmed' : 'danger.4'}>
                  {name} {host.available ? `${host.inFlight}/${host.effectiveLimit ?? '-'}` : 'off'}
                </Text>
              </Group>
              {host.available && <Meter share={share} width="100%" color={share >= 1 ? 'warning.5' : 'active.5'} />}
            </Box>
          </Tooltip>
        )
      })}
    </Group>
  )
}

const EVERYWHERE: never[] = []

/** The cockpit on a phone: hosts, then every job in the desktop's two-line rows; a tap opens the job on the whole screen. */
export function CockpitPhone() {
  const work = useCockpitWork(null, EVERYWHERE)
  const menuAtBottom = useSuggestion('side-menu')
  const [full, setFull] = useState<HomeTaskItemDto | null>(null)
  const [delegating, delegate] = useDisclosure(false)
  const { job, agent, onJob, onAgent, onBack } = useChosen(work, true, setFull)
  const modal = <HomeTaskModal item={full} onClose={() => setFull(null)} />
  if (job || agent) {
    return (
      // Today's top bar and the new bottom bar are both 56px high.
      <Box m={-8} style={{ height: `calc(100dvh - 56px - 16px${menuAtBottom ? ' - env(safe-area-inset-bottom)' : ''})` }}>
        <JobPane key={job?.key ?? agent?.id} job={job} agent={agent} now={work.now} onBack={onBack}
          onOpenFull={() => setFull(job?.item ?? null)} />
        {modal}
      </Box>
    )
  }
  return (
    <>
      <MobileHomePage
        needsMe={(
          <Box mx={-8}>
            <Group justify="space-between" wrap="nowrap" px={4} pb={4}>
              <HostStrip />
              <ActionIcon color="violet" size={30} aria-label="Delegate work" onClick={delegate.open}><TbUserShare size={16} /></ActionIcon>
            </Group>
            <WorkRail work={work} scope="all" chosen={{ job: null, agent: null }} onJob={onJob} onAgent={onAgent}
              onOpenFull={(picked) => setFull(picked.item)} />
          </Box>
        )}
        inMotion={null}
      />
      <DelegateModal opened={delegating} onClose={delegate.close} />
      {modal}
    </>
  )
}
