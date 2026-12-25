import { useEffect } from 'react'

/** A framed story that focuses a field scrolls this page down to it. Stay at the top until the reader scrolls or clicks. */
export function useStayAtTop(key: string) {
  useEffect(() => {
    window.scrollTo(0, 0)
    const hold = () => window.scrollTo(0, 0)
    const signs = ['wheel', 'touchstart', 'pointerdown', 'keydown'] as const
    const release = () => {
      window.removeEventListener('scroll', hold)
      signs.forEach((s) => window.removeEventListener(s, release))
    }
    window.addEventListener('scroll', hold)
    signs.forEach((s) => window.addEventListener(s, release))
    const timer = window.setTimeout(release, 8000)
    return () => {
      window.clearTimeout(timer)
      release()
    }
  }, [key])
}
