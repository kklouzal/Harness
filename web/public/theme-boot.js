'use strict'
// Puts this browser's theme on the page before its first paint; web/src/theme.ts (ThemeController) owns it from then
// on. A classic script in <head>, loaded before the stylesheets, rather than inline: the CSP admits only same-origin
// script files. It must decide exactly as theme.ts's readThemeChoice and resolveTheme do (theme.test.ts checks that).
;(() => {
  let choice = null
  try { choice = window.localStorage.getItem('harness:theme') } catch { /* Blocked storage: System. */ }
  const light = choice === 'light' || (choice !== 'dark' && window.matchMedia('(prefers-color-scheme: light)').matches)
  document.documentElement.dataset.theme = light ? 'light' : 'dark'
})()
