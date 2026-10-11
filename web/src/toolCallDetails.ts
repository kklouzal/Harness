export type ToolCallDetail = {
  id: string
  providerToolName: string | null
  providerArgumentsJson: string | null
  providerReceivedToolName: string | null
  providerReceivedArgumentsJson: string | null
  providerCorrectionNote: string | null
  rawPayloadRetiredAt: string | null
}

/** Received strings remain verbatim: a failed call may contain malformed JSON. */
export function decodeToolCallDetail(value: unknown, expectedId: string): ToolCallDetail {
  if (value === null || typeof value !== 'object' || Array.isArray(value))
    throw new Error('Tool call details returned an invalid response.')
  const row = value as Record<string, unknown>
  if (row.id !== expectedId || ![
    'providerToolName', 'providerArgumentsJson', 'providerReceivedToolName',
    'providerReceivedArgumentsJson', 'providerCorrectionNote', 'rawPayloadRetiredAt',
  ].every((key) => row[key] === null || typeof row[key] === 'string'))
    throw new Error('Tool call details returned an invalid response.')
  if (row.rawPayloadRetiredAt !== null && !Number.isFinite(Date.parse(row.rawPayloadRetiredAt as string)))
    throw new Error('Tool call details returned an invalid retirement date.')
  return row as ToolCallDetail
}
