import { Badge, Code, Table, Text } from '@mantine/core'
import type { PolicyValue } from '../../../api/reviewPolicy'
import { LayerLabelText } from './LayerLabelText'
import { SOURCE_COLORS, showPolicyValue } from './policySource'
import { PhoneTable } from '../../../shared/PhoneTable'

/** GitHub #160: effective policy values, each with the layer it came from. Shared by the run's Policy tab and the policy preview. */
export function PolicyValuesTable({ values }: { values: PolicyValue[] }) {
  return (
    <PhoneTable phone={{ rows: ['fit', 'grow', 'line'] }} striped withTableBorder fz="xs">
      <Table.Thead>
        <Table.Tr>
          <Table.Th>Setting</Table.Th>
          <Table.Th>Value</Table.Th>
          <Table.Th>Source</Table.Th>
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        {values.map((v) => (
          <Table.Tr key={v.path} data-testid={`policy-value-${v.path}`}>
            <Table.Td>
              <Code>{v.path}</Code>
            </Table.Td>
            <Table.Td style={{ wordBreak: 'break-word' }}>{showPolicyValue(v.value)}</Table.Td>
            <Table.Td>
              <Badge size="xs" variant="light" color={SOURCE_COLORS[v.source] ?? 'gray'}>
                {v.source}
              </Badge>
              {v.detail && (
                <Text span size="xs" c="dimmed" ml={4}>
                  {v.detail}
                </Text>
              )}
              <LayerLabelText label={v.label} testId={`policy-value-label-${v.path}`} />
            </Table.Td>
          </Table.Tr>
        ))}
      </Table.Tbody>
    </PhoneTable>
  )
}
