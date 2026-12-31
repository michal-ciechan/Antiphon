import { Anchor, Group, Stack, Table, Text, Title, VisuallyHidden } from '@mantine/core'
import type { ReactNode } from 'react'
import { TbCheck, TbLock } from 'react-icons/tb'
import { Link } from 'react-router'
import type { TriggerRuleOrigin, TriggerRuleScope, TriggerRuleSettings } from '../../../api/reviewEngine'
import { teamRuleLink, triggerRuleLink } from './triggerRuleLinks'
import { fieldName, sameLayer, settingText } from './triggerRuleFields'

export interface TriggerLayer {
  origin: TriggerRuleOrigin
  settings: TriggerRuleSettings
  /** The rule being edited on this page. */
  current?: boolean
}

type Key = keyof TriggerRuleSettings

export interface TriggerLayerRow {
  key: Key
  /** The layer whose value counts; its source is `default` when no rule sets the field. */
  winner?: TriggerRuleOrigin
  /** The layer that locks the field. */
  lock?: TriggerRuleOrigin | null
  result: string
  /** Anything else about the result, such as the file that decided it. */
  note?: ReactNode
}

/** The old required label setting means start by label with that label. */
const withoutAlias = (layer: TriggerLayer): TriggerLayer => {
  const label = layer.settings.requireLabel?.trim()
  return label ? { ...layer, settings: { ...layer.settings, start: 'Label', optInLabel: label } } : layer
}

const layerNames: Record<string, string> = { instance: 'Instance', org: 'Organization', team: 'Team', repo: 'Repo', user: 'Person' }

const layerName = (origin: TriggerRuleOrigin) =>
  origin.source === 'repo-file' ? 'Repo file' : layerNames[origin.scope.toLowerCase()] ?? origin.scope

function LayerHead({ origin, current }: TriggerLayer) {
  const scope = origin.scope.toLowerCase()
  // A repo's key is a number; without its name the column says enough.
  const name = scope === 'instance' ? 'all repos' : origin.displayName ?? (scope === 'repo' ? '' : origin.key)
  const file = origin.source === 'repo-file'
  const to = current || file || origin.source === 'configuration' || scope === 'user' ? undefined
    : scope === 'team' ? teamRuleLink(origin.key) : triggerRuleLink(scope as TriggerRuleScope, origin.key)
  return (
    <>
      <Text size="sm" fw={600}>{layerName(origin)}{current && ' (this rule)'}</Text>
      {to ? <Anchor size="xs" component={Link} to={to}>{name}</Anchor> : <Text size="xs" c="dimmed">{name}</Text>}
      {origin.source === 'configuration' && <Text size="xs" c="dimmed">server configuration</Text>}
    </>
  )
}

/** GitHub #397: what each layer says about each setting, from the widest to the narrowest, and which one counts. */
export function TriggerLayerTable({ layers, rows, hint }: { layers: TriggerLayer[]; rows: TriggerLayerRow[]; hint: string }) {
  const keys = rows.map((row) => row.key)
  const shown = layers.map(withoutAlias).filter((layer) => layer.current || keys.some((key) => layer.settings[key] != null))
  return (
    <Stack gap={6} component="section" aria-labelledby="rules-by-layer">
      <div>
        <Title order={3} size="h5" id="rules-by-layer">Rules by layer</Title>
        <Text size="xs" c="dimmed">{hint}</Text>
        {!!rows.length && <Text size="xs" c="dimmed" hiddenFrom="sm">Scroll the table sideways to see every layer.</Text>}
      </div>
      {!rows.length ? <Text size="sm">No layer sets anything yet, so the built-in defaults count.</Text> : (
        <Table.ScrollContainer minWidth={260 + shown.length * 130}>
          <Table fz="sm" verticalSpacing={6} aria-label="Rules by layer">
            <Table.Thead><Table.Tr>
              <Table.Th>Setting</Table.Th>
              <Table.Th>Result</Table.Th>
              {shown.map((layer) => (
                <Table.Th key={`${layer.origin.scope}:${layer.origin.key}:${layer.origin.source}`}><LayerHead {...layer} /></Table.Th>
              ))}
            </Table.Tr></Table.Thead>
            <Table.Tbody>{rows.map(({ key, winner, lock, result, note }) => (
              <Table.Tr key={key}>
                <Table.Td>{fieldName(key).replace(/ \(.*\)$/, '')}</Table.Td>
                <Table.Td>
                  <Text size="sm" fw={600}>{result}</Text>
                  {winner?.source === 'default' && <Text size="xs" c="dimmed">built-in default</Text>}
                  {/* On a phone the layers are out of sight, so the result names the one that counts. */}
                  {winner && winner.source !== 'default' && <Text size="xs" c="dimmed" hiddenFrom="sm">from {layerName(winner)}</Text>}
                  {note}
                </Table.Td>
                {shown.map((layer) => (
                  <Table.Td key={`${layer.origin.scope}:${layer.origin.key}:${layer.origin.source}`}>
                    <LayerCell layer={layer} field={key} wins={sameLayer(winner, layer.origin)} locks={sameLayer(lock, layer.origin)} locked={!!lock} />
                  </Table.Td>
                ))}
              </Table.Tr>
            ))}</Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}
    </Stack>
  )
}

function LayerCell({ layer, field, wins, locks, locked }: { layer: TriggerLayer; field: Key; wins: boolean; locks: boolean; locked: boolean }) {
  if (layer.settings[field] == null) return <Text size="sm" c="dimmed">—</Text>
  return (
    <Group gap={4} wrap="nowrap">
      {wins && <TbCheck size={14} aria-hidden color="var(--mantine-color-green-6)" style={{ flexShrink: 0 }} />}
      <Text size="sm" c={wins ? undefined : 'dimmed'} td={wins ? undefined : 'line-through'}>{settingText(field, layer.settings)}</Text>
      {locks && <TbLock size={14} aria-hidden style={{ flexShrink: 0 }} />}
      <VisuallyHidden>{wins ? ' counts' : locked ? ' ignored, the setting is locked' : ' overridden'}{locks && ', locked here'}</VisuallyHidden>
    </Group>
  )
}
