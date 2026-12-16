import type { SquareCrop } from '../../shared/people/avatars'

/** GitHub #290: pictures a person may pick to upload (the page converts them to a PNG), and the largest file it reads. */
export const UPLOAD_TYPES = ['image/png', 'image/jpeg', 'image/webp', 'image/gif']
export const MAX_SOURCE_BYTES = 15 * 1024 * 1024

/** Why a picked file cannot be used, or null when it can. */
export function sourceFileError(file: Pick<File, 'type' | 'size'>): string | null {
  if (!UPLOAD_TYPES.includes(file.type)) return 'Pick a PNG, JPEG, WebP or GIF picture.'
  if (file.size > MAX_SOURCE_BYTES) return 'The picture is larger than 15 MB.'
  return null
}

/**
 * GitHub #290: the cropped square as a PNG: the first of `sides` (largest first) whose file fits `maxBytes`. Null when the browser cannot
 * draw (no canvas) or no size fits.
 */
export async function exportSquarePng(image: CanvasImageSource, crop: SquareCrop, sides: number[], maxBytes: number): Promise<Blob | null> {
  for (const side of sides) {
    const canvas = document.createElement('canvas')
    canvas.width = side
    canvas.height = side
    const context = canvas.getContext('2d')
    if (!context) return null
    context.imageSmoothingQuality = 'high'
    context.drawImage(image, crop.x, crop.y, crop.side, crop.side, 0, 0, side, side)
    const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, 'image/png'))
    if (blob && blob.size <= maxBytes) return blob
  }
  return null
}
