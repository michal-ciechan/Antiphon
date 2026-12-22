import { useState, useCallback } from 'react'
import { Group, TextInput, Button } from '@mantine/core'
import { VscSend, VscComment } from 'react-icons/vsc'

interface PromptBarProps {
  onSendToAgent: (text: string) => void
  onAddComment: (text: string) => void
  disabled?: boolean
  /** Suggestion `phone-approve`: short button labels, on a row of its own. */
  phone?: boolean
}

export function PromptBar({ onSendToAgent, onAddComment, disabled = false, phone = false }: PromptBarProps) {
  const [text, setText] = useState('')

  const handleSendToAgent = useCallback(() => {
    const trimmed = text.trim()
    if (!trimmed) return
    onSendToAgent(trimmed)
    setText('')
  }, [text, onSendToAgent])

  const handleAddComment = useCallback(() => {
    const trimmed = text.trim()
    if (!trimmed) return
    onAddComment(trimmed)
    setText('')
  }, [text, onAddComment])

  const handleKeyDown = useCallback(
    (e: React.KeyboardEvent) => {
      if (e.key === 'Enter' && !e.shiftKey) {
        e.preventDefault()
        handleSendToAgent()
      }
    },
    [handleSendToAgent],
  )

  return (
    <Group gap="xs" style={{ flex: phone ? '1 0 100%' : 1 }} wrap="nowrap">
      <TextInput
        placeholder="Type feedback or comment..."
        value={text}
        onChange={(e) => setText(e.currentTarget.value)}
        onKeyDown={handleKeyDown}
        disabled={disabled}
        style={{ flex: 1, minWidth: phone ? 0 : undefined }}
        size={phone ? 'xs' : 'sm'}
      />
      <Button
        size={phone ? 'xs' : 'sm'}
        px={phone ? 'xs' : undefined}
        aria-label={phone ? 'Send to Agent' : undefined}
        color="active"
        leftSection={<VscSend size={14} />}
        onClick={handleSendToAgent}
        disabled={disabled || !text.trim()}
      >
        {phone ? 'Send' : 'Send to Agent'}
      </Button>
      <Button
        size={phone ? 'xs' : 'sm'}
        px={phone ? 'xs' : undefined}
        aria-label={phone ? 'Add Comment' : undefined}
        variant="default"
        leftSection={<VscComment size={14} />}
        onClick={handleAddComment}
        disabled={disabled || !text.trim()}
      >
        {phone ? 'Comment' : 'Add Comment'}
      </Button>
    </Group>
  )
}
