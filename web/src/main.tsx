import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import '@fontsource-variable/inter'
import '@fontsource-variable/jetbrains-mono'
import { AccountSessionBoundary } from './AccountSessionBoundary'
import { createBrowserSessionController, retireLegacyBrowserState } from './accountSessionBrowser.ts'
import { captureCapabilityFragment } from './capabilityFragment.ts'
import './styles.css'

// Before anything else can observe the address or storage.
const capability = captureCapabilityFragment(window)
retireLegacyBrowserState()

const controller = createBrowserSessionController(capability)
void controller.start()

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <AccountSessionBoundary controller={controller} />
  </StrictMode>,
)
