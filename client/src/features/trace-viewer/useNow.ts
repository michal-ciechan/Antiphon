import { useInterval } from '@mantine/hooks'
import { useEffect, useState } from 'react'

/** The clock, ticking only while something runs. */
export function useNow(running: boolean): number {
  const [now, setNow] = useState(() => Date.now())
  const { start, stop } = useInterval(() => setNow(Date.now()), 5000)
  useEffect(() => {
    if (running) start()
    return stop
  }, [running, start, stop])
  return now
}
