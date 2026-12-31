import '@fontsource-variable/inter'
import '@fontsource-variable/jetbrains-mono'
import { createBrowserSessionController, retireLegacyBrowserState } from './accountSessionBrowser.ts'
import { captureCapabilityFragment } from './capabilityFragment.ts'
import { retireWithClearSiteData, takeUpgradeReloadFlag, upgradeReloadAddress } from './clientUpgrade.ts'
import { ThemeController } from './theme.ts'
import { installViewportFit } from './viewportFit.ts'
import './styles.css'

// The page's small entry: it asks who the page is for, and then for what the application reads first (startupReads.ts),
// while the application's code (application.tsx, preloaded by index.html) is still on its way.
const application = import('./application.tsx')

// public/theme-boot.js put the stored theme on the page before its first paint; from here the controller owns it.
const theme = new ThemeController(window)
// Before anything else can observe the address or storage.
const arrivedHash = window.location.hash
const upgradeReloaded = takeUpgradeReloadFlag(window)
const capability = captureCapabilityFragment(window)
retireLegacyBrowserState()
// Before the first paint, so a short window starts in the compact layout; for the page's lifetime.
installViewportFit(window)

// No account is admitted until the upgrade entry has run; a replaced document never starts one at all.
void retireWithClearSiteData({
  storage: () => window.localStorage,
  fetch: (path, init) => window.fetch(path, init),
  reloaded: upgradeReloaded,
  // A capability link read before this goes back in the address for that one reload, or a person's first link in this
  // browser would land on the sign-in page with nothing said.
  reload: () => window.location.replace(upgradeReloadAddress(window.location, capability ? arrivedHash : window.location.hash)),
}).then((replaced) => {
  if (replaced) return
  // Nothing is rendered before the application is there, so a change has nothing to commit yet.
  let commitNow = (update: () => void) => update()
  const controller = createBrowserSessionController(capability, (update) => commitNow(update))
  void controller.start()
  application.then(({ mountApplication }) => { commitNow = mountApplication(controller, theme) }, (reason: unknown) => {
    document.getElementById('root')!.textContent = 'Harness could not load. Check the connection and reload the page.'
    throw reason
  })
})
