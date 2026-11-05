import { isRecord } from './jsonValues.ts'

// Approved remote roots (RemoteRoots.cs, docs/remote-storage.md "Approved roots"): where an account may create projects on
// NFS or SMB. An Administrator assigns them; the owner reads their own for the project form.

export type RemoteRoot = { kind: 'nfs' | 'smb'; server: string; export: string | null; share: string | null; subdirectory: string }

export const remoteRootPaths = {
  own: '/api/account/remote-roots',
  account: (id: string) => `/api/admin/accounts/${encodeURIComponent(id)}/remote-roots`,
}

const text = (value: unknown): value is string => typeof value === 'string'

export function decodeRemoteRoots(value: unknown): RemoteRoot[] {
  const rows = isRecord(value) ? value.roots : undefined
  if (!Array.isArray(rows)) throw new Error('The remote roots returned an invalid response.')
  return rows.map((row) => {
    if (!isRecord(row) || (row.kind !== 'nfs' && row.kind !== 'smb') || !text(row.server) || !text(row.subdirectory)
        || (row.kind === 'nfs' ? !text(row.export) || row.share !== null : !text(row.share) || row.export !== null))
      throw new Error('The remote roots returned an invalid response.')
    return { kind: row.kind, server: row.server, export: row.export as string | null, share: row.share as string | null, subdirectory: row.subdirectory }
  })
}

/** A root as its mount source names it: <code>server:/path</code> (NFS) or <code>//server/share/path</code> (SMB). */
export function remoteRootLine(root: RemoteRoot): string {
  const below = root.subdirectory ? `/${root.subdirectory}` : ''
  if (root.kind === 'smb') return `//${root.server}/${root.share}${below}`
  const host = root.server.includes(':') ? `[${root.server}]` : root.server
  return `${host}:${root.export === '/' && below ? '' : root.export}${below}`
}

export type RemoteRootRequest = { kind: 'nfs' | 'smb'; server: string; export?: string; share?: string; subdirectory?: string }

/**
 * One root a line, as a mount source: <code>nas.lan:/exports/alice</code> or <code>//files.lan/projects/alice</code>. Only
 * the shape is read here; the server validates and canonicalizes every part.
 */
export function parseRemoteRootLines(value: string): { roots: RemoteRootRequest[] } | { error: string } {
  const roots: RemoteRootRequest[] = []
  const lines = value.split(/\r?\n/)
  for (const [index, raw] of lines.entries()) {
    const line = raw.trim()
    if (line.length === 0) continue
    const smb = /^\/\/([^/]+)\/([^/]+)(?:\/(.+))?$/.exec(line)
    const nfs = /^(\[[^\]]+\]|[^:/[\]]+):(\/.*)$/.exec(line)
    if (smb) roots.push({ kind: 'smb', server: smb[1]!, share: smb[2]!, ...smb[3] ? { subdirectory: smb[3] } : {} })
    else if (nfs) roots.push({ kind: 'nfs', server: nfs[1]!.replace(/^\[(.*)\]$/, '$1'), export: nfs[2]! })
    else return { error: `Line ${index + 1}: write server:/export/path for NFS or //server/share/path for SMB.` }
  }
  return { roots }
}
