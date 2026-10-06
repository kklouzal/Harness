// The supported SDK adapter seam keeps canonical identity ownership outside
// swallowed SDK write errors. Historical key maps are not copied/parsed here.
import { constants } from 'node:fs'
import * as filesystem from 'node:fs/promises'
import { randomUUID } from 'node:crypto'
import { dirname, join } from 'node:path'

export function createDurableFileKeystore(path, io = filesystem) {
  const parent = dirname(path)
  let prepared = null
  const privateEntry = (stat, directory) => {
    if ((directory ? !stat.isDirectory() : !stat.isFile()) || stat.uid !== process.getuid()
        || (stat.mode & 0o777) !== (directory ? 0o700 : 0o600) || (!directory && stat.nlink !== 1))
      throw new Error('Cloak canonical keystore ownership is invalid.')
  }
  async function openParent() {
    const handle = await io.open(parent, constants.O_RDONLY | constants.O_DIRECTORY | constants.O_NOFOLLOW)
    try { privateEntry(await handle.stat(), true); return handle }
    catch (failure) {
      try { await handle.close() } catch (cleanup) { throw new AggregateError([failure, cleanup], 'Cloak keystore parent inspection and cleanup failed.') }
      throw failure
    }
  }
  async function prepare() {
    const directory = await openParent()
    let primary = null
    try {
      const iterator = await io.opendir(parent)
      let count = 0, visited = 0
      for await (const entry of iterator) {
        if (++visited > 1040) throw new Error('Cloak private keystore directory enumeration is exhausted.')
        if (!entry.name.endsWith('.keys.tmp')) continue
        if (!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.keys\.tmp$/.test(entry.name) || ++count > 1024)
          throw new Error('Cloak owned keystore temporary cleanup is invalid or exhausted.')
        // The host lease/launcher already joined the previous account writer.
        await io.unlink(join(parent, entry.name))
      }
      if (count) await directory.sync()
    } catch (error) { primary = error; throw error }
    finally {
      try { await directory.close() }
      catch (cleanup) { throw new AggregateError(primary ? [primary, cleanup] : [cleanup], 'Cloak keystore preparation/close failed.') }
    }
  }
  return {
    describe() { return 'private canonical account keystore' },
    async read() {
      await (prepared ??= prepare())
      const directory = await openParent()
      let handle, primary = null
      try {
        try { handle = await io.open(path, constants.O_RDONLY | constants.O_NOFOLLOW) }
        catch (error) { if (error.code === 'ENOENT') return null; throw error }
        privateEntry(await handle.stat(), false)
        // A prior rename with failed parent sync is not proof of durability.
        await handle.sync()
        await directory.sync()
        return new TextDecoder('utf-8', { fatal: true }).decode(await handle.readFile())
      } catch (error) { primary = error; throw error }
      finally {
        const failures = []
        for (const owned of [handle, directory])
          try { if (owned) await owned.close() } catch (error) { failures.push(error) }
        if (failures.length) throw new AggregateError(primary ? [primary, ...failures] : failures, 'Cloak keystore read/close failed.')
      }
    },
    async write(text) {
      await (prepared ??= prepare())
      const directory = await openParent()
      const temporary = join(parent, `${randomUUID()}.keys.tmp`)
      let handle, created = false, renamed = false, primary = null
      try {
        handle = await io.open(temporary, constants.O_WRONLY | constants.O_CREAT | constants.O_EXCL | constants.O_NOFOLLOW, 0o600)
        created = true
        await handle.writeFile(text, 'utf8')
        await handle.sync()
        await handle.close()
        handle = null
        await io.rename(temporary, path)
        renamed = true
        await directory.sync()
      } catch (error) { primary = error; throw error }
      finally {
        const failures = []
        try { if (handle) await handle.close() } catch (error) { failures.push(error) }
        if (created && !renamed)
          try { await io.unlink(temporary) } catch (error) { if (error.code !== 'ENOENT') failures.push(error) }
        try { await directory.close() } catch (error) { failures.push(error) }
        if (failures.length) throw new AggregateError(primary ? [primary, ...failures] : failures, 'Cloak keystore persistence/cleanup failed.')
      }
    },
  }
}
function inspectIdentity(text) {
  if (typeof text !== 'string' || !text.isWellFormed() || text.includes('\0'))
    throw new Error('Cloak keystore contains invalid text.')
  const fields = Object.create(null)
  let depth = 0, expectsKey = false
  for (let index = 0; index < text.length; index++) {
    const char = text[index]
    if (char === '"') {
      const start = index++
      for (; index < text.length; index++) {
        if (text[index] === '\\') index++
        else if (text[index] === '"') break
      }
      if (index >= text.length) throw new Error('Cloak keystore has an unterminated string.')
      if (depth !== 1 || !expectsKey) continue
      const key = JSON.parse(text.slice(start, index + 1))
      expectsKey = false
      if (key !== 'botId' && key !== 'identity') continue
      if (Object.hasOwn(fields, key)) throw new Error('Cloak keystore has duplicate identity metadata.')
      let valueStart = index + 1
      while (/\s/.test(text[valueStart] ?? '')) valueStart++
      if (text[valueStart++] !== ':') throw new Error('Cloak keystore identity metadata is invalid.')
      while (/\s/.test(text[valueStart] ?? '')) valueStart++
      let valueEnd = valueStart
      if (text[valueStart] === '"') {
        for (valueEnd++; valueEnd < text.length; valueEnd++) {
          if (text[valueEnd] === '\\') valueEnd++
          else if (text[valueEnd] === '"') break
        }
        if (valueEnd >= text.length) throw new Error('Cloak keystore identity metadata is invalid.')
        valueEnd++
      } else {
        while (valueEnd < text.length && !/[\s,}]/.test(text[valueEnd])) valueEnd++
      }
      const value = JSON.parse(text.slice(valueStart, valueEnd))
      if (value !== null && (typeof value !== 'string' || !value || !value.isWellFormed() || value.includes('\0')))
        throw new Error('Cloak keystore identity metadata is invalid.')
      fields[key] = value
      index = valueEnd - 1
    } else if (char === '{' || char === '[') {
      depth++
      if (depth === 1) expectsKey = char === '{'
    } else if (char === '}' || char === ']') depth--
    else if (char === ',' && depth === 1) expectsKey = true
  }
  // Full historical-state JSON/schema decoding remains the pinned SDK's job,
  // before generation/publication. This scanner only enforces critical fields.
  if (!Object.hasOwn(fields, 'botId') || !Object.hasOwn(fields, 'identity'))
    throw new Error('Cloak keystore is missing identity metadata.')
  return fields
}

export function inspectKeystoreIdentity(text) {
  try { return inspectIdentity(text) }
  catch { throw new Error('Cloak keystore identity metadata is invalid; identity generation is blocked.') }
}

export function createCheckedKeystore(adapter, expectedBotId, requireIdentity = false, onFailure = () => {}) {
  const normalized = value => value.replaceAll('-', '').toLowerCase()
  let failure = null, retainedIdentity = requireIdentity, canonicalIdentity = null, heldSave = null
  const validate = text => {
    const metadata = inspectKeystoreIdentity(text)
    if (metadata.botId !== null && (metadata.botId.length > 500
        || normalized(metadata.botId) !== normalized(expectedBotId)))
      throw new Error('Cloak canonical keystore belongs to a different bot; identity generation is blocked.')
    if (metadata.botId === null || metadata.identity === null)
      throw new Error('Cloak canonical private identity is missing; restore it instead of regenerating identity.')
    if (canonicalIdentity !== null && metadata.identity !== canonicalIdentity)
      throw new Error('Cloak canonical private identity cannot be replaced.')
    canonicalIdentity = metadata.identity
    retainedIdentity = true
  }
  return {
    async read() {
      try {
        const text = await adapter.read()
        if (text === null && retainedIdentity)
          throw new Error('Cloak canonical private identity is missing.')
        if (text !== null) validate(text)
        return text
      } catch (reason) {
        failure ??= reason
        throw new Error('Cloak canonical keystore is unreadable or inconsistent; restore its identity before authentication.')
      }
    },
    async write(text) {
      if (failure) return heldSave ??= new Promise(() => {})
      try { validate(text); await adapter.write(text) }
      catch (reason) {
        failure ??= reason
        // Returning/rejecting lets SDK persistNow proceed to write-once remote
        // publication. Keep this ONE serialized save owned until the native
        // supervisor physically terminates/joins this failed process instead.
        try { onFailure() } catch (notification) { failure = new AggregateError([reason, notification], 'Cloak persistence failure reporting failed.') }
        return heldSave ??= new Promise(() => {})
      }
    },
    describe() { return adapter.describe() },
    recordPrivateFailure(reason) { failure ??= reason },
    assertHealthy() {
      if (failure) throw new Error('Cloak canonical keystore persistence failed; authentication/readiness is unconfirmed.')
    },
  }
}

export async function loginWithCanonicalKeystore(client, keystore) {
  try { return await client.login() }
  catch (reason) {
    // SDK JSON/import errors can contain private state snippets. Only the
    // verified numeric login code crosses this public error boundary.
    keystore.recordPrivateFailure(reason)
    const failure = new Error('Cloak login could not validate its canonical identity or establish an authenticated connection.')
    if (Number.isInteger(reason?.loginCode)) failure.loginCode = reason.loginCode
    throw failure
  }
}
