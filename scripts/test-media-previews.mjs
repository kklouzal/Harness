import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import { spawnSync } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import { fileURLToPath } from 'node:url'
const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const htmlName = `.media-preview-check-${randomUUID()}.html`
const htmlPath = root + '/web/' + htmlName
const html = `<!doctype html><html><head><link rel="stylesheet" href="/src/styles.css"></head><body>
<button id="toggle">Expand/collapse</button><button id="image">Image</button><button id="video">Video</button><button id="audio">Audio</button><button id="old">Old</button><button id="broken">Broken</button><button id="slow">Slow</button><button id="slow-switch">Slow switch</button><main id="root"></main>
<script type="module">
import { sessionTransport } from '/src/sessionTransport.ts'
sessionTransport.bind({ sessionContext: 'fixture-context', userId: 'fixture-user' })
import {createElement} from 'react';import{createRoot}from'react-dom/client';import{ToolMediaPreview}from'/src/toolMediaPreview.ts';
const root=createRoot(document.getElementById('root'));let expanded=false;let id='image';
function render(){root.render(createElement(ToolMediaPreview,{tool:{id,providerToolName:id==='audio'?'cloak_capture':'media_view',status:'succeeded'},expanded}));}
document.getElementById('toggle').onclick=()=>{expanded=!expanded;render()};for(const name of ['image','video','audio','old','broken','slow','slow-switch'])document.getElementById(name).onclick=()=>{id=name;render()};render();window.ready=true;
</script></body></html>`
let server, browser, ownsHtml = false
const failuresToReport = []
const gates = new Map()
try {
  await fs.writeFile(htmlPath, html, { flag: 'wx' })
  ownsHtml = true
  const png = spawnSync('ffmpeg', ['-nostdin','-v','error','-i',root+'/tests/Harness.Server.Tests/Fixtures/video-view.mp4','-frames:v','1','-f','image2pipe','-vcodec','png','pipe:1'], { maxBuffer: 1024*1024, timeout: 10_000, killSignal: 'SIGKILL' })
  if (png.error) throw png.error
  assert.equal(png.status, 0, png.stderr.toString())
  const video = await fs.readFile(root+'/tests/Harness.Server.Tests/Fixtures/video-view.webm')
  const wav = spawnSync('ffmpeg', ['-nostdin','-v','error','-f','lavfi','-i','sine=frequency=440:duration=0.25',
    '-ar','48000','-ac','2','-c:a','pcm_s16le','-f','wav','pipe:1'], { maxBuffer: 1024*1024, timeout: 10_000, killSignal: 'SIGKILL' })
  if (wav.error) throw wav.error
  assert.equal(wav.status, 0, wav.stderr.toString())
  server = await createServer({ root: root+'/web', server: { host:'127.0.0.1', port:0 }, logLevel:'error' })
  await server.listen()
  browser = await chromium.launch({ headless:true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const page = await browser.newPage()
  page.setDefaultTimeout(15_000)
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const requests=[];const errors=[]
  page.on('pageerror', error=>errors.push(error.message))
  await page.route('**/*', async route=>{
    const url=new URL(route.request().url())
    if (url.origin !== origin) {
      errors.push(`Unexpected external request: ${url.origin}`)
      return route.abort()
    }
    if (!url.pathname.startsWith('/api/tool-executions/')) return route.continue()
    requests.push(url.pathname)
    const id=url.pathname.split('/')[3]
    if(!url.pathname.endsWith('/content')) {
      if(id.startsWith('slow')) await gates.get(id).promise
      if(id==='old') return route.fulfill({status:404})
      return route.fulfill({json:{kind:id==='video'?'video':id==='audio'?'audio':'image',mediaType:id==='video'?'video/x-matroska':id==='audio'?'audio/wav':'image/png',byteLength:100}})
    }
    return route.fulfill({contentType:id==='video'?'video/x-matroska':id==='audio'?'audio/wav':'image/png',body:id==='video'?video:id==='audio'?wav.stdout:id==='broken'?Buffer.from('bad'):png.stdout})
  })
  await page.goto(origin + '/' + htmlName)
  await page.waitForFunction(()=>window.ready)
  assert.equal(requests.length,0)
  await page.locator('#toggle').click()
  await page.waitForFunction(()=>document.querySelector('img')?.naturalWidth===64)
  assert.equal(requests.filter(path=>path==='/api/tool-executions/image/media').length,1)
  await page.locator('#toggle').click()
  assert.equal(await page.locator('img').count(),0)
  await page.locator('#video').click()
  assert.equal(requests.some(path=>path.includes('/video/')),false)
  await page.locator('#toggle').click()
  await page.waitForFunction(()=>document.querySelector('video')?.readyState>=1)
  assert.equal(await page.locator('video').evaluate(video=>video.controls&&video.paused&&!video.autoplay),true)
  await page.locator('#audio').click()
  await page.waitForFunction(()=>document.querySelector('audio')?.readyState>=1)
  assert.equal(await page.locator('audio').evaluate(audio=>audio.controls&&audio.paused&&!audio.autoplay&&audio.duration>0),true)
  await page.locator('#old').click()
  await page.getByText('No saved preview is available for this call.').waitFor()
  await page.locator('#broken').click()
  await page.getByText('Your browser could not display this media. You can download the saved file.').waitFor()
  assert.ok(await page.getByText('Download viewed media').getAttribute('href'))
  async function cancelPending(id, action) {
    let release
    const promise = new Promise(resolve => { release = resolve })
    gates.set(id, { promise, release })
    const [request] = await Promise.all([
      page.waitForRequest(request => new URL(request.url()).pathname === `/api/tool-executions/${id}/media`),
      page.locator('#' + id).click(),
    ])
    // Install the event waiter before unmounting; do not infer cancellation from a delay.
    await Promise.all([
      page.waitForEvent('requestfailed', { predicate: candidate => candidate === request }),
      action().then(() => {
        // Interception can delay the cancellation notification until the route resolves.
        release()
      }),
    ])
  }
  await cancelPending('slow', () => page.locator('#toggle').click())
  await page.waitForFunction(()=>document.querySelector('#root').childElementCount===0)
  await page.locator('#image').click()
  await page.locator('#toggle').click()
  await page.waitForFunction(()=>document.querySelector('img')?.naturalWidth===64)
  await cancelPending('slow-switch', () => page.locator('#image').click())
  await page.waitForFunction(()=>document.querySelector('img')?.naturalWidth===64)
  assert.equal(await page.locator('img').getAttribute('src'), '/api/tool-executions/image/media/content?sessionContext=fixture-context')
  assert.deepEqual(errors,[])
  console.log('Chromium preview smoke passed: collapsed lazy loading; exact image; playable WebM video and captured WAV without autoplay; old snapshot state; decode fallback; cancellation on collapse and keyed switch.')
} catch (error) {
  failuresToReport.push(error)
} finally {
  for (const gate of gates.values()) gate.release()
  // Run every cleanup even if another cleanup fails, retaining the original failure.
  const cleanup = await Promise.allSettled([
    browser?.close(),
    server?.close(),
    ownsHtml ? fs.unlink(htmlPath) : undefined,
  ])
  for (const result of cleanup) if (result.status === 'rejected') failuresToReport.push(result.reason)
}
if (failuresToReport.length) throw new AggregateError(failuresToReport, 'Media preview regression check failed.')
