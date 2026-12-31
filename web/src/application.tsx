import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { flushSync } from 'react-dom'
import { AccountSessionBoundary } from './AccountSessionBoundary'
import type { AccountSessionController } from './accountSession.ts'
import type { ThemeController } from './theme.ts'
import { ThemeContext } from './themeContext.ts'

/** Renders the page for the session that the entry (main.tsx) is already asking for. Returns how to commit a change at once. */
export function mountApplication(controller: AccountSessionController, theme: ThemeController): (update: () => void) => void {
  createRoot(document.getElementById('root')!).render(
    <StrictMode>
      <ThemeContext value={theme}>
        <AccountSessionBoundary controller={controller} />
      </ThemeContext>
    </StrictMode>,
  )
  return flushSync
}
