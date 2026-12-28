import { getApiErrorMessage } from '../../api/client'

/** What the server says about a comment or a key that failed, or `fallback` when it sent no sentence: no connection, no text, a proxy's page. */
export function deliveryErrorMessage(error: unknown, fallback: string): string {
  const message = getApiErrorMessage(error, fallback)
  const isPage = message.trimStart().startsWith('<')
  return isPage || (error instanceof Error && message === error.message) ? fallback : message
}
