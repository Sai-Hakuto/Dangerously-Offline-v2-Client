import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
// Concept A «Кино» (concepts/A-cinematic): self-hosted fonts, the design tokens, then the launcher rules.
import './fonts/fonts.css'
import './tokens.css'
import './index.css'
import App from './App.tsx'

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
)
