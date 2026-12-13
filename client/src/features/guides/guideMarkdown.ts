/**
 * GitHub #241: a guide's Markdown is written for a coding agent (`/byoa/{id}.md`). On the guide page the title and summary are already
 * shown above it, and the "How to use this guide" block speaks to the agent (the copy prompt carries it), so the page shows the rest.
 */
export function guideMarkdownForPeople(markdown: string, summary: string | null): string {
  const lines = markdown.replace(/\r\n/g, '\n').split('\n')
  let start = 0
  if (lines[0]?.startsWith('# ')) start = 1
  while (start < lines.length && lines[start].trim() === '') start++
  if (summary && lines[start]?.trim() === summary.trim()) start++
  const rest = lines.slice(start)
  const agentBlock = rest.findIndex((line) => line.trim() === '## How to use this guide')
  if (agentBlock >= 0) {
    const next = rest.findIndex((line, i) => i > agentBlock && line.startsWith('## '))
    rest.splice(agentBlock, (next < 0 ? rest.length : next) - agentBlock)
  }
  return rest.join('\n').trim() + '\n'
}
