// Shared shape check only. Each API decoder retains its own field and limit rules.
export const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value)

/** True when `value` is one of the decoder's own enum `values`. */
export const isOneOf = <T extends string>(values: readonly T[], value: unknown): value is T =>
  typeof value === 'string' && (values as readonly string[]).includes(value)

// The server trims and blank-checks text with .NET Char.IsWhiteSpace. Unlike
// String.prototype.trim, that keeps U+FEFF and removes U+0085, so decoders of
// server-validated text use this definition rather than rejecting valid rows.
const serverWhitespace = '\t\n\v\f\r \u0085   -     　'
const surroundingServerWhitespace = new RegExp(`^[${serverWhitespace}]|[${serverWhitespace}]$`)
const serverNonWhitespace = new RegExp(`[^${serverWhitespace}]`)

/** True when .NET `value.Trim()` would return the same text. */
export const isServerTrimmed = (value: string): boolean => !surroundingServerWhitespace.test(value)

/** True when .NET `string.IsNullOrWhiteSpace(value)` is false. */
export const hasServerText = (value: string): boolean => serverNonWhitespace.test(value)
