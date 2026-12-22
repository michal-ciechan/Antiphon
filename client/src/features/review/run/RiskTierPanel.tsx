import { Badge, Code, Group, Stack, Text, Tooltip } from '@mantine/core'
import type { RiskTier } from '../../../api/reviewPolicy'
import { usePhoneSuggestion } from '../../../shared/usePhone'
import { LayerLabelText } from './LayerLabelText'

/**
 * GitHub #196: the run's risk tier: its name and reason (the #197 label, through LayerLabelText), whether its policy block applied and
 * what it did, the files that put the change in it, each tier a mixed change touched, and the declarations the run considered.
 * `compact` is the one-line form for the effective config overview.
 */
export function RiskTierPanel({ tier, compact = false }: { tier?: RiskTier | null; compact?: boolean }) {
  const phone = usePhoneSuggestion('phone-wide')
  if (!tier) return null
  // GitHub #248: the canonical name, then the aliases that named it.
  const aliases = tier.namedAs?.length ? ` (${tier.namedAs.length === 1 ? 'alias' : 'aliases'} ${tier.namedAs.join(', ')})` : ''
  const badge = (
    <Badge size="sm" variant={tier.applied ? 'filled' : 'light'} color={tier.isDefault ? 'gray' : 'lime'} style={{ textTransform: 'none' }}>
      risk tier {tier.tier}
      {aliases}
      {tier.applied ? ' (applied)' : ''}
    </Badge>
  )
  if (compact)
    return (
      <Tooltip label={[tier.label.reason, tier.effect].filter(Boolean).join('; ') || tier.tier} multiline w={360} withArrow>
        <span data-testid="config-risk-tier">{badge}</span>
      </Tooltip>
    )

  const more = tier.fileCount - tier.files.length
  return (
    <Stack gap={4} data-testid="policy-risk-tier">
      <Group gap={6} wrap="wrap">
        {badge}
        <LayerLabelText label={{ ...tier.label, name: null }} testId="policy-risk-tier-reason" />
        {tier.effect && (
          <Text span size="xs">
            {tier.effect}
          </Text>
        )}
        {tier.guarded && (
          <Badge size="xs" variant="outline" color="gray">
            guards apply
          </Badge>
        )}
      </Group>
      {tier.change && (
        <Text size="xs" c="dimmed">
          {tier.change}
        </Text>
      )}
      {tier.files.length > 0 && (
        <Text size="xs" data-testid="policy-risk-tier-files">
          Files in it:{' '}
          {tier.files.map((f) => (
            <Code key={f} mr={4} style={phone ? { overflowWrap: 'anywhere' } : undefined}>
              {f}
            </Code>
          ))}
          {more > 0 ? ` and ${more} more` : ''}
        </Text>
      )}
      {tier.mix.length > 1 && (
        <Text size="xs" c="dimmed" data-testid="policy-risk-tier-mix">
          A mixed change takes its highest-risk tier: {tier.mix.join(', ')}
        </Text>
      )}
      {tier.declarations.length > 0 && (
        <Text size="xs" c="dimmed">
          Declared: {tier.declarations.map((d) => `${d.tier}${d.alias ? ` (as ${d.alias})` : ''} ← ${d.detail}`).join('; ')}
        </Text>
      )}
    </Stack>
  )
}
