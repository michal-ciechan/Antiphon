import { createRoot } from 'react-dom/client'
import { GrillPack } from './GrillPack'

// The single-file build (npm run grill). Storybook uses Grill.stories.tsx instead.
const root = document.getElementById('root')
if (root) createRoot(root).render(<GrillPack />)
