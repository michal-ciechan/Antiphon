/**
 * GitHub #113: the BYOA (bring your own agent) icon: a robot with a question mark. One icon, one meaning everywhere:
 * click it to get a prompt for your own AI agent. (The Storybook proposal draws the same mark.)
 */
export function ByoaIcon({ size = 18 }: { size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 24 24" fill="none" role="img" aria-label="BYOA" style={{ verticalAlign: 'middle', flexShrink: 0 }}>
      <path d="M9.5 8V5.2" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" />
      <circle cx="9.5" cy="4" r="1.3" fill="currentColor" />
      <rect x="2.2" y="8" width="14.6" height="12" rx="3" stroke="currentColor" strokeWidth="1.7" />
      <circle cx="7" cy="13.2" r="1.35" fill="currentColor" />
      <circle cx="12" cy="13.2" r="1.35" fill="currentColor" />
      <path d="M7 16.9h5" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" />
      <circle cx="17.6" cy="6.4" r="6" fill="var(--mantine-color-active-5)" stroke="#1a1b1e" strokeWidth="1.2" />
      <path d="M15.7 4.9a1.95 1.95 0 1 1 2.9 1.7c-.6.35-1 .8-1 1.5" stroke="#fff" strokeWidth="1.5" strokeLinecap="round" fill="none" />
      <circle cx="17.6" cy="10" r="0.95" fill="#fff" />
    </svg>
  )
}
