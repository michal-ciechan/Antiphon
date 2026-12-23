/**
 * GitHub #147: one span's details, ported to Mantine from AgentPrism's DetailsView, DetailsViewHeader,
 * DetailsViewInputOutputTab, DetailsViewIOSection, DetailsViewThinkingTab, DetailsViewAttributesTab,
 * DetailsViewRawDataTab and DetailsViewSpanErrorCallout (https://github.com/evilmartians/agent-prism,
 * packages/ui/src/components/DetailsView).
 *
 * Copyright 2025 Evil Martians, Yuri Mikhin, Ivan Eltsov, Gleb Stroganov, Kirill Yakovenko. MIT License; see ./LICENSE.
 *
 * Changes from upstream: Mantine Tabs, Code and Table instead of Tailwind; a Diff tab (AgentPrism has no diff view)
 * for `antiphon.tool.diff`; an Events tab for prompts, turn ends, compaction and truncation events; the visible
 * truncation and content-omitted markers; a note when content is off.
 */
import { Alert, Badge, Box, Code, CopyButton, ActionIcon, Group, ScrollArea, Stack, Table, Tabs, Text, Tooltip } from '@mantine/core'
import { useState, type ReactNode } from 'react'
import { TbAlertTriangle, TbCheck, TbCopy } from 'react-icons/tb'
import {
  attrText,
  cacheHitLabel,
  CONTENT_ATTRIBUTE_KEYS,
  errorDetailLine,
  EVENT_LABELS,
  EVENT_TEXT_KEYS,
  fallbackLabel,
  formatDuration,
  formatSpanTokens,
  hidesZeroUsage,
  prettyJson,
  SPAN_KIND_META,
  spanCostLabel,
  spanDurationMs,
  TRUNCATION_MARKER,
} from './traceFormat'
import type { TranscriptEvent, TranscriptSpan } from './traceModel'
import { RawButtons } from './RawButtons'
import { rawFile } from './readerDownloads'
import { useSuggestion } from '../../shared/suggestions'

const PRE = { whiteSpace: 'pre-wrap', overflowWrap: 'anywhere', fontSize: 12 } as const

function CopyText({ text, label }: { text: string; label: string }) {
  const downloads = useSuggestion('transcript-downloads')
  if (downloads) return <RawButtons file={rawFile(label, text)} label={label} download />
  return (
    <CopyButton value={text}>
      {({ copied, copy }) => (
        <Tooltip label={copied ? 'Copied' : `Copy ${label}`}>
          <ActionIcon size="sm" variant="subtle" aria-label={`Copy ${label}`} onClick={copy}>
            {copied ? <TbCheck size={14} /> : <TbCopy size={14} />}
          </ActionIcon>
        </Tooltip>
      )}
    </CopyButton>
  )
}

function TextBlock({ title, text, json }: { title: string; text: string; json?: boolean }) {
  const cut = TRUNCATION_MARKER.exec(text)
  const shown = json ? prettyJson(text) : text
  return (
    <Box>
      <Group gap={6} mb={4}>
        <Text size="xs" fw={600}>
          {title}
        </Text>
        {cut && (
          <Badge size="xs" color="warning" variant="outline" data-testid="value-truncated">
            {Number(cut[1]).toLocaleString('en-US')} characters truncated
          </Badge>
        )}
        <CopyText text={text} label={title.toLowerCase()} />
      </Group>
      <ScrollArea.Autosize mah={360} type="auto">
        <Code block style={PRE}>
          {shown}
        </Code>
      </ScrollArea.Autosize>
    </Box>
  )
}

function ErrorCallout({ span, quiet }: { span: TranscriptSpan; quiet: boolean }) {
  const meta = span.metadata
  if (!meta.isError && meta.descendantErrors === 0) return null
  if (quiet) return meta.isError ? <Text size="xs" c="red.4" fw={600} data-testid="span-error-detail">Failed: {errorDetailLine(meta).replaceAll('_', ' ')}</Text> : null
  return (
    <Alert color="danger" variant="light" icon={<TbAlertTriangle size={16} />} title={meta.isError ? 'This span failed' : 'Failures below'} p="xs">
      <Stack gap={2}>
        {meta.isError && (
          <Text size="xs" data-testid="span-error-detail">
            {errorDetailLine(meta)}
          </Text>
        )}
        {meta.descendantErrors > 0 && (
          <Text size="xs">
            {meta.descendantErrors} failed span{meta.descendantErrors === 1 ? '' : 's'} below
            {meta.toolErrors > 0 ? `, ${meta.toolErrors} of them tool call${meta.toolErrors === 1 ? '' : 's'}` : ''}.
          </Text>
        )}
      </Stack>
    </Alert>
  )
}

function InputOutputTab({ span, contentEnabled, extras, quiet }: { span: TranscriptSpan; contentEnabled: boolean; extras?: ReactNode; quiet: boolean }) {
  const attrs = span.metadata.attributes
  const inputJson = attrs['input.mime_type'] === 'application/json' || span.metadata.kind === 'tool'
  const outputJson = attrs['output.mime_type'] === 'application/json'
  const stderr = typeof attrs['antiphon.stderr'] === 'string' ? attrs['antiphon.stderr'] : null
  const error = typeof attrs['antiphon.error'] === 'string' ? attrs['antiphon.error'] : null
  const body = typeof attrs['antiphon.http.body'] === 'string' ? attrs['antiphon.http.body'] : null
  const fallback = fallbackLabel(attrs)
  const none = !span.input && !span.output && !stderr && !error && !body && !extras && !fallback
  return (
    <Stack gap="sm">
      <ErrorCallout span={span} quiet={quiet} />
      {fallback && (
        <Alert color="warning" variant="light" p="xs" title={`Fallback: ${fallback}`} data-testid="span-fallback">
          <Text size="xs" style={PRE}>
            {attrText(attrs['antiphon.fallback.reason'] ?? null)}
          </Text>
        </Alert>
      )}
      {extras}
      {span.metadata.contentOmitted && (
        <Alert color="warning" variant="light" p="xs" data-testid="content-omitted">
          This span's content was dropped: the trace passed its content budget.
        </Alert>
      )}
      {span.input && <TextBlock title="Input" text={span.input} json={inputJson} />}
      {span.output && <TextBlock title="Output" text={span.output} json={outputJson} />}
      {error && <TextBlock title="Error" text={error} />}
      {stderr && <TextBlock title="Stderr" text={stderr} />}
      {body && <TextBlock title="HTTP body" text={body} />}
      {none && !span.metadata.contentOmitted && (
        <Text size="xs" c="dimmed" data-testid="no-content">
          {contentEnabled
            ? 'No input or output recorded for this span.'
            : 'Content is off: turn on "Show content" to load prompts, answers and tool input and output.'}
        </Text>
      )}
    </Stack>
  )
}

function ThinkingTab({ span }: { span: TranscriptSpan }) {
  const { thinkingText, thinkingChars } = span.metadata
  return thinkingText ? (
    <TextBlock title="Thinking" text={thinkingText} />
  ) : (
    <Text size="xs" c="dimmed">
      {thinkingChars ? `${thinkingChars.toLocaleString('en-US')} characters of thinking; turn on "Show content" to read it.` : ''}
      {span.reasoning?.tokens ? ` ${span.reasoning.tokens.toLocaleString('en-US')} reasoning tokens.` : ''}
    </Text>
  )
}

function lineColor(line: string): string | undefined {
  if (line.startsWith('+++') || line.startsWith('---')) return 'var(--mantine-color-dimmed)'
  if (line.startsWith('+')) return 'var(--mantine-color-success-4)'
  if (line.startsWith('-')) return 'var(--mantine-color-danger-4)'
  if (line.startsWith('@@')) return 'var(--mantine-color-blue-4)'
  return undefined
}

function DiffTab({ span }: { span: TranscriptSpan }) {
  const { diff, diffHunks } = span.metadata
  if (!diff)
    return (
      <Text size="xs" c="dimmed">
        {diffHunks ? `${diffHunks} hunk${diffHunks === 1 ? '' : 's'}; turn on "Show content" to read the diff.` : 'No diff.'}
      </Text>
    )
  return (
    <Box>
      <Group gap={6} mb={4}>
        <Text size="xs" fw={600}>
          Diff
        </Text>
        <CopyText text={diff} label="diff" />
      </Group>
      <ScrollArea.Autosize mah={420} type="auto">
        <Code block style={PRE} data-testid="span-diff">
          {diff.split('\n').map((line, index) => (
            <Box key={index} component="span" style={{ display: 'block', color: lineColor(line) }}>
              {line || ' '}
            </Box>
          ))}
        </Code>
      </ScrollArea.Autosize>
    </Box>
  )
}

function EventRow({ event }: { event: TranscriptEvent }) {
  const texts = EVENT_TEXT_KEYS.map((key) => [key, event.attributes[key]] as const).filter(
    (entry): entry is readonly [(typeof EVENT_TEXT_KEYS)[number], string] => typeof entry[1] === 'string',
  )
  const rest = Object.entries(event.attributes).filter(([key]) => !texts.some(([textKey]) => textKey === key))
  const marker = event.name.startsWith('antiphon.compaction')
    ? 'grape'
    : event.name.includes('truncated') || event.name.includes('gap') || event.name === 'antiphon.fallback'
      ? 'warning'
      : 'gray'
  return (
    <Box py={4} style={{ borderBottom: '1px solid var(--mantine-color-default-border)' }}>
      <Group gap={6}>
        <Badge size="xs" color={marker} variant="light">
          {EVENT_LABELS[event.name] ?? event.name}
        </Badge>
        {event.time > 0 && (
          <Text size="xs" c="dimmed">
            {new Date(event.time).toLocaleTimeString()}
          </Text>
        )}
        {rest.map(([key, value]) => (
          <Text key={key} size="xs" c="dimmed">
            {key.replace(/^antiphon\./, '')}: {attrText(value)}
          </Text>
        ))}
      </Group>
      {texts.map(([key, value]) => (
        <Code key={key} block mt={4} style={PRE}>
          {value}
        </Code>
      ))}
    </Box>
  )
}

function AttributesTab({ span }: { span: TranscriptSpan }) {
  const entries = Object.entries(span.metadata.attributes).filter(([key]) => !CONTENT_ATTRIBUTE_KEYS.has(key))
  if (!entries.length)
    return (
      <Text size="xs" c="dimmed">
        No attributes.
      </Text>
    )
  return (
    <Table fz="xs" verticalSpacing={2} withRowBorders={false} style={{ tableLayout: 'fixed' }} aria-label="Span attributes">
      <Table.Tbody>
        {entries.map(([key, value]) => (
          <Table.Tr key={key}>
            <Table.Td w="40%" c="dimmed" style={{ overflowWrap: 'anywhere' }}>
              {key}
            </Table.Td>
            <Table.Td style={{ overflowWrap: 'anywhere' }}>{attrText(value)}</Table.Td>
          </Table.Tr>
        ))}
      </Table.Tbody>
    </Table>
  )
}

function DetailsHeader({ span, name }: { span: TranscriptSpan; name?: string }) {
  const meta = span.metadata
  const hideUsage = hidesZeroUsage(meta)
  const tokens = hideUsage ? null : formatSpanTokens(span)
  const cost = hideUsage ? null : spanCostLabel(meta)
  const cacheHit = cacheHitLabel(meta)
  return (
    <Group gap={6} wrap="wrap">
      <Text size="sm" fw={600} style={{ overflowWrap: 'anywhere' }}>
        {name ?? span.title}
      </Text>
      <Badge size="xs" variant="light" color={SPAN_KIND_META[meta.kind].color}>
        {meta.subagent ? 'Sub-agent' : SPAN_KIND_META[meta.kind].label}
      </Badge>
      {meta.isError && (
        <Badge size="xs" color="danger">
          error
        </Badge>
      )}
      {meta.model && (
        <Text size="xs" c="dimmed">
          {meta.model}
        </Text>
      )}
      {tokens && (
        <Text size="xs" c="dimmed">
          {tokens}
        </Text>
      )}
      {cost && (
        <Text size="xs" c="dimmed" title={cost.title}>
          {cost.text}
        </Text>
      )}
      {cacheHit && (
        <Text size="xs" c="teal" title={meta.cacheOriginRunId ? `made in run ${meta.cacheOriginRunId}` : undefined}>
          {cacheHit}
        </Text>
      )}
      <Text size="xs" c="dimmed">
        latency {formatDuration(spanDurationMs(span))}
      </Text>
      {meta.exitCode !== null && (
        <Text size="xs" c={meta.exitCode === 0 ? 'dimmed' : 'danger.4'}>
          exit {meta.exitCode}
        </Text>
      )}
    </Group>
  )
}

type DetailsTab = 'io' | 'thinking' | 'diff' | 'events' | 'attributes' | 'raw'

/**
 * One span's header and tabs; tabs without anything to show are left out. GitHub #169: `extras` is the caller's own
 * content for the In/Out tab (the run trace's retained request and response of a model call).
 */
export function TraceDetailsView({ span, contentEnabled, extras, name }: { span: TranscriptSpan; contentEnabled: boolean; extras?: ReactNode; name?: string }) {
  const [tab, setTab] = useState<DetailsTab>('io')
  const meta = span.metadata
  const available: Record<DetailsTab, boolean> = {
    io: true,
    thinking: span.reasoning !== undefined || !!meta.thinkingChars,
    diff: !!meta.diff || !!meta.diffHunks,
    events: meta.events.length > 0,
    attributes: true,
    raw: true,
  }
  const current = available[tab] ? tab : 'io'
  return (
    <Stack gap="xs" data-testid="trace-details" miw={0}>
      <DetailsHeader span={span} name={name} />
      <Tabs value={current} onChange={(value) => value && setTab(value as DetailsTab)} keepMounted={false}>
        <Tabs.List>
          <Tabs.Tab value="io">In/Out</Tabs.Tab>
          {available.thinking && <Tabs.Tab value="thinking">Thinking</Tabs.Tab>}
          {available.diff && <Tabs.Tab value="diff">Diff</Tabs.Tab>}
          {available.events && <Tabs.Tab value="events">Events ({meta.events.length})</Tabs.Tab>}
          <Tabs.Tab value="attributes">Attributes</Tabs.Tab>
          <Tabs.Tab value="raw">Raw</Tabs.Tab>
        </Tabs.List>
        <Box pt="xs">
          <Tabs.Panel value="io">
            <InputOutputTab span={span} contentEnabled={contentEnabled} extras={extras} quiet={name !== undefined} />
          </Tabs.Panel>
          <Tabs.Panel value="thinking">
            <ThinkingTab span={span} />
          </Tabs.Panel>
          <Tabs.Panel value="diff">
            <DiffTab span={span} />
          </Tabs.Panel>
          <Tabs.Panel value="events">
            <Stack gap={0}>
              {meta.events.map((event, index) => (
                <EventRow key={`${event.name}-${index}`} event={event} />
              ))}
            </Stack>
          </Tabs.Panel>
          <Tabs.Panel value="attributes">
            <AttributesTab span={span} />
          </Tabs.Panel>
          <Tabs.Panel value="raw">
            <ScrollArea.Autosize mah={420} type="auto">
              <Code block style={PRE}>
                {span.raw.join('\n')}
              </Code>
            </ScrollArea.Autosize>
          </Tabs.Panel>
        </Box>
      </Tabs>
    </Stack>
  )
}
