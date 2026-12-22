import { Anchor, Button, Divider, Group, Loader, Popover, Stack, Text } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useState, type ReactNode } from 'react'
import { TbDownload } from 'react-icons/tb'
import { RawButtons } from './RawButtons'
import {
  answerFile, callsFile, callsOf, everythingFile, fileSize, promptFile, readableFile, saveFile, type ReaderFile,
} from './readerDownloads'
import type { ReaderDoc } from './readerModel'

/** Fetches the uncut text when the page holds a cut one. */
export type LoadWhole = { prompt?: () => Promise<string>; answer?: () => Promise<string> }

function Item({ title, about, file, copy, cut = false, whole }: {
  title: string; about: string; file: ReaderFile | null; copy?: boolean; cut?: boolean; whole?: { load: () => Promise<string>; build: (
    text: string) => ReaderFile | null }
}) {
  const [busy, setBusy] = useState(false)
  const save = async () => {
    if (!whole) return file && saveFile(file)
    setBusy(true)
    try {
      const full = whole.build(await whole.load())
      if (full) saveFile(full)
    } catch {
      notifications.show({ color: 'red', message: 'Could not load the whole text. Nothing was saved.' })
    } finally {
      setBusy(false)
    }
  }
  return (
    <Group gap={6} wrap="nowrap" justify="space-between">
      <Stack gap={0} miw={0}>
        <Text size="xs" fw={600} c={file ? undefined : 'dimmed'}>{title}</Text>
        <Text size="xs" fz={11} c={cut && !whole ? 'yellow.4' : 'dimmed'}>
          {!file ? about : whole ? 'Cut short here; this fetches the whole text'
            : `${cut ? 'Cut short, and the whole text was not kept' : about} · ${fileSize(file.text)}`}
        </Text>
      </Stack>
      {file && (
        <Group gap={2} wrap="nowrap">
          {copy && !whole && <RawButtons file={file} label={title.toLowerCase()} download={false} />}
          <Button size="compact-xs" variant="default" px={6} aria-label={`Download ${title.toLowerCase()}`} loading={busy}
            onClick={() => void save()}>
            <TbDownload size={13} />
          </Button>
        </Group>
      )}
    </Group>
  )
}

/**
 * The transcript's Download menu: the original prompt, the final output, all calls, and everything. The files are made in the
 * browser from the transcript on the page; `server` adds the links to what only the server keeps.
 */
export function TranscriptDownload({ doc, loading = false, whole = {}, server, onOpen, icon = false }: {
  doc: ReaderDoc | null; loading?: boolean; whole?: LoadWhole; server?: ReactNode; onOpen?: () => void; icon?: boolean
}) {
  const [opened, setOpened] = useState(false)
  const toggle = () => {
    if (!opened) onOpen?.()
    setOpened(!opened)
  }
  return (
    <Popover opened={opened} onChange={setOpened} position="bottom-end" withArrow shadow="md" width={320} trapFocus returnFocus>
      <Popover.Target>
        <Button size="compact-xs" variant="default" leftSection={icon ? undefined : <TbDownload size={12} />} px={icon ? 5 : undefined}
          aria-expanded={opened}
          aria-label="Download transcript" onClick={toggle} data-testid="transcript-download">
          {icon ? <TbDownload size={14} /> : 'Download'}
        </Button>
      </Popover.Target>
      <Popover.Dropdown p="sm">
        <Stack gap={8} role="group" aria-label="What to download">
          {doc && opened ? <Files doc={doc} whole={whole} /> : loading ? <Loader size="xs" /> : <Text size="xs"
            c="dimmed">There is no transcript to download.</Text>}
          {server && <><Divider />{server}</>}
        </Stack>
      </Popover.Dropdown>
    </Popover>
  )
}

function Files({ doc, whole }: { doc: ReaderDoc; whole: LoadWhole }) {
  const calls = callsOf(doc).length
  return (
    <>
      <Item title="Original prompt" about={doc.prompt === null ? 'Not sent with this transcript' : 'As it was given'}
        file={promptFile(doc)} copy cut={doc.promptCut}
        whole={doc.promptCut && whole.prompt ? { load: whole.prompt, build: (t) => promptFile(doc, t) } : undefined} />
      <Item title="Final output" about={doc.answer !== null ? 'As it was written' : doc.state === 'running' ? 'Not finished yet'
        : 'There is none'} file={answerFile(doc)} copy cut={doc.answerCut}
        whole={doc.answerCut && whole.answer ? { load: whole.answer, build: (t) => answerFile(doc, t) } : undefined} />
      <Divider />
      <Item title={`All ${calls} calls`} about="Raw input and output of each, JSON" file={callsFile(doc)} />
      <Item title="Everything" about="All of it, plus the server’s own data, JSON" file={everythingFile(doc)} />
      <Item title="To read" about="Prompt, steps and answer, Markdown" file={readableFile(doc)} />
      <Text size="xs" fz={11} c={doc.gaps.length ? 'yellow.4' : 'dimmed'} data-testid="download-gaps">
        {doc.gaps.length ? doc.gaps.join(' ') : 'Nothing is cut short.'} {doc.masked
          ? 'Keys and passwords are masked by the server.'
          : 'Keys and passwords are not masked here: check before you share a file.'}
      </Text>
    </>
  )
}

/** Links to the server's zips of one execution, one kind each. */
export function ServerZips({ zips }: { zips: { label: string; href: string; title: string }[] }) {
  return (
    <Stack gap={2}>
      <Text size="xs" fw={600}>Zip from the server</Text>
      <Text size="xs" fz={11} c="dimmed">Everything it kept, longer than what a page shows</Text>
      <Group gap={10} style={{ rowGap: 0 }}>
        {zips.map((zip) => <Anchor key={zip.label} href={zip.href} download size="xs" title={zip.title}>{zip.label}</Anchor>)}
      </Group>
    </Stack>
  )
}
