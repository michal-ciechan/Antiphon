import { Button, Card, Group, SimpleGrid, Stack, Table, Text, Title, useComputedColorScheme } from '@mantine/core'
import { useState } from 'react'
import type { StatsPoint } from '../../../api/reviewStats'
import { bucketLabel, bucketName, niceMax } from './trendBuckets'

/** Validated (dataviz validate_palette) against the app's card surfaces: #ffffff light, #2e2e2e dark. */
const BAR = { light: '#257de0', dark: '#338ced' } as const

const W = 320
const H = 132
const PAD = { top: 18, right: 8, bottom: 22, left: 34 }

interface Measure {
  key: 'pullRequests' | 'findings' | 'gatesDecided' | 'costUsd'
  title: string
  format: (value: number) => string
}

const MEASURES: Measure[] = [
  { key: 'pullRequests', title: 'PRs reviewed', format: (v) => String(v) },
  { key: 'findings', title: 'Findings', format: (v) => String(v) },
  { key: 'gatesDecided', title: 'Human gates decided', format: (v) => String(v) },
  { key: 'costUsd', title: 'Cost', format: (v) => `$${v.toFixed(2)}` },
]

/**
 * GitHub #298: the period's trend on the stats pages: one small column chart per measure (PRs reviewed, findings, human gates decided,
 * cost) over the buckets the server cut the period into, a readout of the hovered or focused column, and a table view of every value.
 */
export function StatsTrend({ points }: { points: StatsPoint[] }) {
  const [table, setTable] = useState(false)
  const scheme = useComputedColorScheme('dark')
  if (points.length === 0) return null
  const per = bucketName(points)
  const withTime = per.endsWith('hours')
  return (
    <Card withBorder padding="sm" component="section" aria-label="Trend">
      <Group justify="space-between" mb="xs">
        <Title order={4}>Trend, per {per}</Title>
        <Button size="compact-xs" variant="subtle" onClick={() => setTable((t) => !t)} data-testid="stats-trend-table-toggle">
          {table ? 'Show charts' : 'Show table'}
        </Button>
      </Group>
      {table ? (
        <Table striped withTableBorder fz="xs" data-testid="stats-trend-table">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{withTime ? 'From (UTC)' : 'Day'}</Table.Th>
              {MEASURES.map((m) => <Table.Th key={m.key} ta="right">{m.title}</Table.Th>)}
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {points.map((p) => (
              <Table.Tr key={p.since}>
                <Table.Td>{bucketLabel(p, withTime)}</Table.Td>
                {MEASURES.map((m) => <Table.Td key={m.key} ta="right">{m.format(p[m.key])}</Table.Td>)}
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      ) : (
        <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="md">
          {MEASURES.map((m) => (
            <ColumnChart key={m.key} measure={m} per={per} points={points} withTime={withTime} color={BAR[scheme]} />
          ))}
        </SimpleGrid>
      )}
    </Card>
  )
}

function ColumnChart({ measure, per, points, withTime, color }: {
  measure: Measure; per: string; points: StatsPoint[]; withTime: boolean; color: string
}) {
  const [hover, setHover] = useState<number | null>(null)
  const values = points.map((p) => p[measure.key])
  const top = niceMax(Math.max(...values))
  const plotW = W - PAD.left - PAD.right
  const plotH = H - PAD.top - PAD.bottom
  const band = plotW / points.length
  const barW = Math.max(2, Math.min(24, band - 2))
  const peak = values.indexOf(Math.max(...values))
  const y = (v: number) => PAD.top + plotH - (v / top) * plotH
  const shown = hover ?? null
  return (
    <Stack gap={2} data-testid={`stats-trend-${measure.key}`}>
      <Text size="sm" fw={600}>{measure.title} per {per}</Text>
      <Text size="xs" c="dimmed" mih={18} aria-live="polite" data-testid={`stats-trend-${measure.key}-readout`}>
        {shown !== null ? `${bucketLabel(points[shown], withTime)}: ${measure.format(values[shown])}` : 'Hover or focus a column for its value.'}
      </Text>
      <svg viewBox={`0 0 ${W} ${H}`} width="100%" role="img" aria-label={`${measure.title} per ${per}`} style={{ display: 'block' }}>
        {/* Recessive hairline grid: the baseline and the axis top. */}
        {[0, top].map((tick) => (
          <g key={tick}>
            <line x1={PAD.left} x2={W - PAD.right} y1={y(tick)} y2={y(tick)} stroke="var(--mantine-color-default-border)" strokeWidth={1} />
            <text x={PAD.left - 4} y={y(tick) + 3} textAnchor="end" fontSize={9} fill="var(--mantine-color-dimmed)">
              {measure.format(tick)}
            </text>
          </g>
        ))}
        {points.map((p, i) => {
          const v = values[i]
          const x = PAD.left + i * band + (band - barW) / 2
          const h = Math.max(0, y(0) - y(v))
          const r = Math.min(4, barW / 2, h)
          const base = y(0)
          return (
            <g key={p.since}>
              {h > 0 ? (
                <path
                  d={`M${x},${base} V${base - h + r} Q${x},${base - h} ${x + r},${base - h} H${x + barW - r} Q${x + barW},${base - h} ${x + barW},${base - h + r} V${base} Z`}
                  fill={color}
                  opacity={shown === null || shown === i ? 1 : 0.55}
                />
              ) : null}
              {i === peak && v > 0 ? (
                <text x={x + barW / 2} y={base - h - 4} textAnchor="middle" fontSize={9} fill="var(--mantine-color-text)">
                  {measure.format(v)}
                </text>
              ) : null}
              {/* The hit target is the whole band, taller than the column. */}
              <rect
                x={PAD.left + i * band} y={PAD.top} width={band} height={plotH} fill="transparent" tabIndex={0}
                aria-label={`${bucketLabel(p, withTime)}: ${measure.format(v)}`}
                onPointerEnter={() => setHover(i)} onPointerLeave={() => setHover(null)} onFocus={() => setHover(i)} onBlur={() => setHover(null)}
                data-testid={`stats-trend-${measure.key}-${i}`}
              />
            </g>
          )
        })}
        <text x={PAD.left} y={H - 6} fontSize={9} fill="var(--mantine-color-dimmed)">{bucketLabel(points[0], withTime)}</text>
        {points.length > 1 ? (
          <text x={W - PAD.right} y={H - 6} textAnchor="end" fontSize={9} fill="var(--mantine-color-dimmed)">
            {bucketLabel(points[points.length - 1], withTime)}
          </text>
        ) : null}
      </svg>
    </Stack>
  )
}
