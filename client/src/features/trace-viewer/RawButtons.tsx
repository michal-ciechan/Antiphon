import { ActionIcon, CopyButton, Group, Menu, Tooltip } from '@mantine/core'
import { TbCheck, TbCopy, TbDownload } from 'react-icons/tb'
import { fileSize, saveFile, stepFile, type ReaderFile, type StepPart } from './readerDownloads'
import type { ReaderDoc, ReaderStep } from './readerModel'
import classes from './reader.module.css'

/** Copy, and save as a file, one raw text. */
export function RawButtons({ file, label, download = true }: { file: ReaderFile; label: string; download?: boolean }) {
  return (
    <Group gap={2} wrap="nowrap" style={{ flexShrink: 0 }}>
      <CopyButton value={file.text}>
        {({ copied, copy }) => (
          <Tooltip label={copied ? 'Copied' : `Copy ${label}`}>
            <ActionIcon size="sm" variant="subtle" color="gray" aria-label={`Copy ${label}`} onClick={copy}>
              {copied ? <TbCheck size={14} /> : <TbCopy size={14} />}
            </ActionIcon>
          </Tooltip>
        )}
      </CopyButton>
      {download && (
        <Tooltip label={`Download ${label} (${fileSize(file.text)})`}>
          <ActionIcon size="sm" variant="subtle" color="gray" aria-label={`Download ${label}`} onClick={() => saveFile(file)}>
            <TbDownload size={14} />
          </ActionIcon>
        </Tooltip>
      )}
    </Group>
  )
}

const PARTS: [StepPart, string][] = [['input', 'raw input'], ['output', 'raw output'], ['thinking', 'thinking'], ['diff', 'diff'],
  ['all', 'whole step as JSON']]

/** The small button at the end of every step: copy or save its raw input, raw output or the whole step. */
export function StepMenu({ doc, step, label }: { doc: ReaderDoc; step: ReaderStep; label: string }) {
  return (
    <Menu position="bottom-end" withinPortal shadow="md" width={250}>
      <Menu.Target>
        <ActionIcon size="sm" variant="subtle" color="gray" className={classes.menu} aria-label={`Copy or download: ${label}`}>
          <TbDownload size={13} />
        </ActionIcon>
      </Menu.Target>
      <Menu.Dropdown>
        {PARTS.map(([part, name]) => {
          const file = stepFile(doc, step, part)
          if (!file) return part === 'input' || part === 'output' ? <Menu.Item key={part} disabled fz="xs">No {name} was sent</Menu.Item>
            : null
          return (
            <Group key={part} gap={0} wrap="nowrap">
              <Menu.Item fz="xs" leftSection={<TbDownload size={13} />} onClick={() => saveFile(file)} style={{ flex: 1 }}
                rightSection={<span style={{ opacity: 0.6 }}>{fileSize(file.text)}</span>}>
                {name[0].toUpperCase() + name.slice(1)}
              </Menu.Item>
              <CopyButton value={file.text}>
                {({ copied, copy }) => (
                  <Menu.Item w={34} px={9} closeMenuOnClick={false} aria-label={`Copy ${name}`} onClick={copy}>
                    {copied ? <TbCheck size={13} /> : <TbCopy size={13} />}
                  </Menu.Item>
                )}
              </CopyButton>
            </Group>
          )
        })}
      </Menu.Dropdown>
    </Menu>
  )
}
