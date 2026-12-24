// Files dragged from outside the browser, as Chromium itself delivers them: the drop, the drop effect and what the
// browser does with a drop no page takes are its own, which events made in the page would not show.
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'

/** A drag of new files (name -> text) or folders (name -> null) over a page, or of other `items` ({ mimeType, data }).
 * `over` and `drop` take a locator, whose middle they use. */
export async function dragFiles(page, entries, items = []) {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'harness-drag-'))
  const files = []
  for (const [name, text] of Object.entries(entries)) {
    const target = path.join(directory, name)
    if (text === null) await fs.mkdir(target)
    else await fs.writeFile(target, text)
    files.push(target)
  }
  const session = await page.context().newCDPSession(page)
  const data = { items, files, dragOperationsMask: 1 }
  const send = async (type, locator) => {
    const box = locator ? await locator.boundingBox() : { x: 0, y: 0, width: 0, height: 0 }
    await session.send('Input.dispatchDragEvent', { type, x: box.x + box.width / 2, y: box.y + box.height / 2, data })
  }
  // The browser is told once that a drag entered the page, then only where it moves.
  let entered = false
  const over = async (locator) => {
    if (!entered) await send('dragEnter', locator)
    entered = true
    await send('dragOver', locator)
  }
  return {
    over,
    drop: async (locator) => { await over(locator); entered = false; await send('drop', locator) },
    // Chromium's protocol tells the page nothing here, so this is a drag whose end the browser did not report.
    cancel: async () => { entered = false; await send('dragCancel'); await page.mouse.move(1, 1) },
    end: async () => { await session.detach(); await fs.rm(directory, { recursive: true, force: true }) },
  }
}
