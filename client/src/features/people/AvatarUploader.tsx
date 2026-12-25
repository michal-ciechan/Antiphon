import { Alert, Box, Button, FileInput, Group, Slider, Stack, Text } from '@mantine/core'
import { useEffect, useRef, useState } from 'react'
import { TbPhotoUp } from 'react-icons/tb'
import { useUploadAvatar, type AvatarConfigDto } from '../../api/people'
import { cropPreview, cropSquare, uploadSides } from '../../shared/people/avatars'
import { exportSquarePng, sourceFileError, UPLOAD_TYPES } from './avatarExport'

const PREVIEW = 128

interface Source {
  url: string
  image: HTMLImageElement
  width: number
  height: number
}

/**
 * GitHub #290: upload a picture: pick a file, zoom and move the round crop, and send a square PNG (scaled down to fit the instance's
 * limits). With approval on, it waits for an operator (an operator's own upload shows at once).
 */
export function AvatarUploader({ login, config, isOperator }: { login: string; config: AvatarConfigDto; isOperator: boolean }) {
  const upload = useUploadAvatar(login)
  const [source, setSource] = useState<Source | null>(null)
  const [zoom, setZoom] = useState(1)
  const [panX, setPanX] = useState(0.5)
  const [panY, setPanY] = useState(0.5)
  const [error, setError] = useState<string | null>(null)
  const current = useRef<string | null>(null)
  useEffect(() => () => {
    if (current.current) URL.revokeObjectURL(current.current)
  }, [])

  const clear = () => {
    if (current.current) URL.revokeObjectURL(current.current)
    current.current = null
    setSource(null)
  }

  const pick = (file: File | null) => {
    setError(null)
    upload.reset()
    clear()
    if (!file) return
    const problem = sourceFileError(file)
    if (problem) {
      setError(problem)
      return
    }
    const url = URL.createObjectURL(file)
    current.current = url
    const image = new Image()
    image.onload = () => {
      setSource({ url, image, width: image.naturalWidth, height: image.naturalHeight })
      setZoom(1)
      setPanX(0.5)
      setPanY(0.5)
    }
    image.onerror = () => setError('The browser could not read that picture.')
    image.src = url
  }

  const crop = source ? cropSquare(source.width, source.height, zoom, panX, panY) : null
  const send = async () => {
    if (!source || !crop) return
    setError(null)
    const png = await exportSquarePng(source.image, crop, uploadSides(config.maxUploadPixels), config.maxUploadBytes)
    if (!png) {
      setError('The picture could not be made small enough to upload.')
      return
    }
    upload.mutate(png, { onSuccess: clear })
  }

  return (
    <Stack gap="xs" data-testid="person-avatar-uploader">
      <FileInput label="Picture" placeholder="Pick a picture" accept={UPLOAD_TYPES.join(',')} leftSection={<TbPhotoUp size={14} />}
        clearable onChange={pick} data-testid="person-avatar-file"
        description={config.uploadsNeedApproval && !isOperator ? 'An operator approves a new picture before others see it.' : undefined} />
      {source && crop && (
        <Group align="flex-start" gap="lg">
          <Box w={PREVIEW} h={PREVIEW} data-testid="person-avatar-crop"
            style={{ borderRadius: '50%', backgroundImage: `url(${source.url})`, backgroundRepeat: 'no-repeat',
              ...cropPreview(source.width, source.height, crop, PREVIEW) }} />
          <Stack gap={6} style={{ flex: 1, minWidth: 180 }}>
            <Text size="xs">Zoom</Text>
            <Slider min={1} max={4} step={0.05} value={zoom} onChange={setZoom} label={(v) => `${v.toFixed(1)}x`} aria-label="Zoom" />
            {source.width !== source.height || zoom > 1 ? (
              <>
                <Text size="xs">Left and right</Text>
                <Slider min={0} max={1} step={0.01} value={panX} onChange={setPanX} label={null} aria-label="Left and right" />
                <Text size="xs">Up and down</Text>
                <Slider min={0} max={1} step={0.01} value={panY} onChange={setPanY} label={null} aria-label="Up and down" />
              </>
            ) : null}
            <Group>
              <Button onClick={() => void send()} loading={upload.isPending} data-testid="person-avatar-upload">
                Upload picture
              </Button>
            </Group>
          </Stack>
        </Group>
      )}
      {(error || upload.isError) && (
        <Alert color="red">{error ?? (upload.error instanceof Error ? upload.error.message : 'Could not upload the picture')}</Alert>
      )}
      {upload.isSuccess && (
        <Text size="sm" c="dimmed">
          {upload.data.pendingUploadUrl ? 'Uploaded: it shows once an operator approves it.' : 'Uploaded.'}
        </Text>
      )}
    </Stack>
  )
}
