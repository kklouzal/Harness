import type { CodingSnapshot } from './codingApi.ts'
import type { SubagentList } from './subagents.ts'
import type { DeviceConfirmation } from './deviceProtections.ts'
import type { McpElicitation } from './mcp.ts'
import type { CurationFailureCount } from './curationRecovery.ts'
import type { ProviderMetrics } from './providerTelemetry.ts'

export type Health = 'checking' | 'ready' | 'unavailable'

export type ProviderStatus = {
  /** The provider's type (its kind), not its name. */
  provider: string
  /** The registered provider's id; null from a server that does not send it. */
  providerId: string | null
  model: string
  status: 'reachable' | 'unavailable' | 'unknown' | 'signed_in' | 'sign_in_required'
  /** The page's own, never sent: the read answered that no provider is chosen for the account's new conversations (chatSetup.ts). */
  notConfigured?: true
  contextMaximum: number | null
  contextCapabilityStatus: string
  compatibilityStatus: string
  reservedCompletionTokens: number
  exactPromptCountingStatus: string
  /** TensorFold's live server view; null for other providers and older servers. */
  providerRuntime: ProviderRuntime | null
}

/** Volatile, advisory server statistics read when the status was requested. */
export type ProviderRuntime = {
  status: 'available' | 'unsupported' | 'unavailable' | 'invalid'
  observedAt: string
  serverVersion: string | null
  backend: string | null
  instanceId: string | null
  startedAt: string | null
  lanes: number | null
  requestsInFlight: number | null
  requestsRunning: number | null
  requestsWaiting: number | null
  heldForMemory: boolean | null
  kvUsageRatio: number | null
  kvFreeTokensEstimate: number | null
  prefixCacheEntries: number | null
  prefixCacheCapacity: number | null
  prefixCacheTokens: number | null
  /** Why background work would be deferred now; null admits it. */
  backgroundDeferral: string | null
}

export type CurrentUser = { id: string; displayName: string }

export type RuntimeSettings = {
  reservedCompletionTokens: number
  foregroundExecTimeoutSeconds: number
  backgroundExecTimeoutSeconds: number
  interactiveSessionLimit: number
  archiveSummaryTargetCharacters: number
  compactionEnableThinking: boolean
  compactionPromptCaching: boolean
  memoryPromptCaching: boolean
  skillLearningPromptCaching: boolean
  recentSummaryTargetCharacters: number
  /** Days device captures are kept; absent from a server that predates the setting. */
  deviceCaptureRetentionDays?: number
  /** Whether agents keep a Task Ledger (taskLedger.ts). */
  taskLedgerEnabled: boolean
  /** How often in a row, without progress, Harness sends a lead back to work; 0 never lets an agent go on by itself. */
  taskLedgerMaximumContinuations: number
  /** Times the agent of a conversation with a goal is sent on until the goal pauses (goal.ts). */
  goalMaximumFollowUps: number
  revision: number
}

export type HttpsAutomationStatus = {
  supported: boolean
  configured: boolean
  hostname: string | null
  state: 'unavailable' | 'disabled' | 'provisioning' | 'ready'
  message: string | null
  httpsUrl: string | null
  externalAddress: string | null
  notBefore: string | null
  notAfter: string | null
  renewAt: string | null
  caCertificateAvailable: boolean
  caNotAfter: string | null
  certificateDurationDays: number
  certificateRenewBeforeDays: number
  companion?: HttpsCompanionStatus | null
  trust?: HttpsTrustStatus | null
}

export type HttpsCompanionStatus = {
  hostname: string | null
  previousHostname: string | null
  url: string | null
  state: 'disabled' | 'provisioning' | 'ready'
  message: string | null
  /** The address the companion hostname's DNS record must point to. */
  externalAddress: string | null
  notAfter: string | null
  deviceCaReady: boolean
  deviceCaNotAfter: string | null
  proxyCertificateStale: boolean
}

export type HttpsTrustStatus = {
  generation: number
  phase: 'stable' | 'staging' | 'cutover' | 'cleanup' | 'blocked'
  transitionGeneration: number | null
  transitionStartedAt: string | null
  transitionCutoverAt: string | null
  failure: string | null
  rotatorFailure: string | null
  rotatorLastRunAt: string | null
  rootNotAfter: string | null
  rootExpiryWarning: boolean
  downloadableGenerations: number[]
}

export type StorageGovernanceStatus = {
  minimumAgeDays: number
  eligibleBefore: string
  /** The whole database, every account: null unless the reader is an Administrator. */
  databaseBytes: number | null
  messageCount: number
  messageBytes: number
  attachedFileCount: number
  attachedFileBytes: number
  stagedFileCount: number
  stagedFileBytes: number
  eligibleStagedFileCount: number
  eligibleStagedFileBytes: number
  semanticIndexCount: number
  semanticIndexBytes: number
  eligibleSemanticIndexCount: number
  retiredSemanticIndexCount: number
  wikiPageCount: number
  wikiBytes: number
  dreamBacklog: number
  channelPayloadCount: number
  channelPayloadBytes: number
  eligibleChannelPayloadCount: number
  canonicalHistoryAutomaticDeletion: boolean
  pendingManagedCopyRetirements?: number
  blockedManagedCopyRetirements?: number
  /** The last housekeeping pass over every account: null unless the reader is an Administrator. */
  housekeeping?: StorageHousekeeping | null
}

export type StorageHousekeeping = {
  intervalHours: number
  lastCompletedAt: string | null
  lastRemoved: number | null
  lastFailedSteps: string[]
  nextRunAt: string | null
}

export type Agent = {
  id: string
  ownerUserId: string
  name: string
  systemPrompt: string
  /** Maximum provider calls per run (deferred-tool providers); null is unlimited. */
  stepLimit: number | null
  /** Seconds after which a running command moves to the background by itself; null is never. */
  backgroundAfterSeconds: number | null
  /** How many subagents its conversations may have at work at the same time, unless one sets its own (subagentNumber.ts). */
  subagentNumber: number
  /** Pronouns used to identify third-person references in voice; null when unset. */
  gender: 'female' | 'male' | null
}

export type MemoryWikiPageSummary = {
  id: string
  path: string
  title: string
  createdAt: string
  updatedAt: string
}

export type MemoryWikiPage = MemoryWikiPageSummary & { markdown: string }

type MemoryMaintenanceRoutine = {
  status: 'pending' | 'processing' | 'succeeded' | 'failed'
  cutoffAt: string
  conversationId: string | null
  providerCalls: number
  callLimit: number | null
  processedCount: number
  skippedCount: number
  targetRevision: number | null
  targetPageCount: number
  databasePages: number
  databasePageLimit: number | null
  candidateCount: number
  ambiguousCount: number
  chunkCount: number
  consolidationComplete: boolean
  embeddingUnavailable: boolean
  attempts: number
  lastError: string | null
  completedAt: string | null
  lastSucceededAt: string | null
  nextDueAt: string
}

export type DreamRunState = 'running' | 'queued' | 'due' | 'after_failure' | 'next_midnight' | 'next_stage' | 'none'

export type MemoryMaintenanceStatus = {
  curation?: {
    readyExplicit: number; readyDream: number; delayed: number; processing: number; failed: number;
    oldestReadyAt: string | null; nextRetryAt: string | null; state: string;
    completed: number; applied: number; alreadyRepresented: number; notRetained: number;
    // Coarse persisted categories (null: unrecognized); optional for older servers.
    headLastError?: string | null; failedErrors?: CurationFailureCount[];
    /** Of `failed`, the requests a requeue would schedule; the rest were replaced by a later request. Absent from older servers. */
    requeueableFailed?: number;
    /** Dream notes waiting for (or in) their change review; outcomes that changed or withdrew knowledge. Absent from older servers. */
    changeReviewWaiting?: number; updated?: number; removed?: number;
  }
  pageCount: number
  dreamBacklog: number
  pendingDreamPages: number
  delayedDreamPages: number
  /** Open batches in the memory review (Dreaming's stage 1). */
  stageOnePages: number
  /** Open batches waiting for the skill review (Dreaming's stage 2). */
  stageTwoPages: number
  activeDreamTranscripts: number
  unprocessableDreamMessages: number
  /** A conversation's unfinished tail is dreamed once it has been idle this long at midnight; full pages always. */
  idleHours: number
  /** The server's local time zone: Dreaming and consolidation start after its midnight. Absent from older servers. */
  maintenanceTimeZone?: string
  consolidationAssuranceDays: number
  consolidationTargetCatchUpDays: number
  consolidationHardCallLimit: number
  consolidationProgress: {
    currentRevision: number
    lastConsolidatedRevision: number
    lastFullSweepAt: string | null
    dirtyIndexPages: number
    pendingReviewPages: number
    embeddedPages: number
    activeChunkPages: number
    oldestUnreviewedAt: string | null
    wikiChangesLastSevenDays: number
    pagesReviewedLastSevenDays: number
    estimatedCatchUpDays: number
    throughputWarning: boolean
  } | null
  transcripts: Array<{
    conversationId: string
    title: string
    backlogMessages: number
    openPages: number
    stageOnePages: number
    stageTwoPages: number
    nextEligibleAt: string | null
    lastDreamedAt: string | null
    activeStatus: 'pending' | 'processing' | null
    /** Finished messages no review holds yet, and when the first of them is old enough. Absent from older servers, like the fields below. */
    newMessages?: number
    newMessagesEligibleAt?: string | null
    /** The conversation's latest Dream run. */
    lastRunStatus?: 'pending' | 'processing' | 'succeeded' | 'failed' | null
    lastRunError?: string | null
    lastRunAt?: string | null
    /** Why the next Dream run is when it is (server: MemoryDreamForecast); nextRunAt is null while running, queued, due or none. */
    nextRunState?: DreamRunState
    nextRunAt?: string | null
  }>
  /** More conversations have Dream work than the list shows. */
  transcriptsTruncated?: boolean
  /** The next local midnight of the server, when the next daily cycle starts. */
  nextCycleAt?: string
  /** Queued Dream runs wait while this many memory requests are uncurated. */
  dreamHeldForCuration?: boolean
  dreamCandidateHoldLimit?: number
  /** Conversation-index sources waiting for explicit recovery. */
  quarantinedIndexSources?: number
  dream: MemoryMaintenanceRoutine | null
  consolidation: MemoryMaintenanceRoutine | null
}

export type Conversation = {
  id: string
  ownerUserId: string
  agentId: string
  title: string
  providerId: string
  providerName: string
  selectedModel: string
  reasoningEffort: string | null
  /** The coding project of a coding conversation; null for a chat. */
  projectId: string | null
  /** The delegating conversation of a subagent child, which is shown only inside it (SubagentViews.tsx); null otherwise. */
  parentConversationId: string | null
  /** The conversation it was branched from (conversationBranch.ts), while that one exists. */
  branchedFrom?: { id: string; title: string } | null
  /** When it was last active (its newest turn's start, else its creation), from the conversation list and
   * the create response; absent on other reads, and for a conversation without a turn that predates creation times. */
  lastActivityAt?: string | null
  /** When it was created, from the same reads; absent for a conversation that predates creation times. */
  createdAt?: string | null
  /** Its place among the chats while they have the person's own order (listOrder.ts); null in a list read otherwise, and absent
   * in every other answer. */
  position?: number | null
  /** A multi-user conversation bound to a Cloak channel, which has channel chatter (channelChatter.ts). */
  channelChatter?: boolean
  /** The scheduled job whose conversation it is, from a read by ID: Cron shows it, never Chat. */
  cronJobId?: string
}

/** Canonical context choices for one owned conversation, read independently
 * from its transcript. A missing read is not an empty or ordinary scope. */
export type ExecutionScopes = {
  conversationId: string
  selectionRequired: boolean
  scopes: { resumeRunId: string; createdAt: string; kind: 'ordinary' | 'isolated' }[]
}

export type Attachment = {
  id: string
  fileName: string
  kind: 'file' | 'image' | 'video' | 'audio'
  mediaType: string | null
  previewable: boolean
  byteLength: number
  sha256: string
  workspacePath: string
  createdAt: string
  /** The tool call that made the file; null for uploads. A generate_audio clip is shown at that call, not on its message. */
  sourceToolExecutionId?: string | null
}

export type Message = {
  id: string
  conversationId: string
  runId: string | null
  runSequence: number | null
  role: 'user' | 'assistant'
  content: string
  createdAt: string
  attachments?: Attachment[]
  completionTokens?: number | null
  /** Hidden by an applied files-and-conversation rewind; shown collapsed. */
  rewound?: boolean
  /** Skills the person attached to this user message; absent when none. */
  skills?: SkillChip[]
  /** Set on what reached the agent while it worked on the run: it stands after the work done until then. `user_steering`
   * is a person's message, anything else Harness's own; `offset` orders what the run was given. */
  delivered?: { origin: string; offset: number }
}

/** A skill attached to a message (or staged in the composer): its id, title and whether it is the person's own. */
export type SkillChip = { id: string; title: string; origin: 'user' | 'learned'
  /** What one delivery occupies of the run's delivery window, when known (staged from the picker). */
  bytes?: number
  /** False once the skill was retired in the Skill Library (a message's chip); absent or true while it can be attached. */
  attachable?: boolean }

/** One durable reasoning row. Live snapshots (and servers without content-less listing)
 * carry its text; the REST list read with `includeContent=false` carries only the UTF-8
 * octet count, and the text is read on demand (reasoningContent.ts). Rows are insert-only,
 * so known text never changes. */
export type ReasoningMessage = {
  id: string
  conversationId: string
  runId: string
  runSequence: number
  createdAt: string
  rewound?: boolean
} & ({ content: string; contentBytes?: undefined } | { content?: undefined; contentBytes: number })

export type Run = {
  id: string
  ownerUserId: string
  conversationId: string
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled'
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  error: string | null
  /** Why Harness ended the run early beyond its status; absent from older servers. */
  stopReason?: 'step_limit' | null
  promptTokens: number | null
  completionTokens: number | null
  totalTokens: number | null
  cachedPromptTokens: number | null
  cacheWritePromptTokens: number | null
  providerMetrics: ProviderMetrics | null
  providerId: string
  providerName: string
  providerModel: string
  providerReasoningEffort: string | null
  /** Present only while the run is paused for its provider (docs/providers.md#provider-outages); it stays `running`. */
  providerWait?: RunProviderWait
  /** True only for a turn Harness started itself (a timer, a background job's notice, a subagent's report): its
   * opening user message is Harness's notice, not something a person typed. */
  wake?: boolean
}

/** Messages for the active run that it has not got yet, as the conversation's live state lists them: how many wait and the
 * newest of them (at most eight, in acceptance order), each with the start of its text. */
export type PendingSteering = {
  runId: string
  count: number
  requests: {
    id: string; requestId: string; preview: string; acceptedAt: string
    /** The text is longer than the preview. */
    shortened: boolean
    /** It came through a channel, from `sender` when that is known: it cannot be taken back here. */
    channel?: true
    sender?: string
    skills?: SkillChip[]
  }[]
}

/** A run paused for its provider: the outage's schedule and the reply received before the disconnect. */
export type RunProviderWait = {
  /** When this run paused. */
  since: string
  /** The provider answered and the run can continue after execution cleanup. */
  resuming: boolean
  /** The previous attempt is still settling, or its execution environment must be retired. */
  executionCleanup?: 'pending' | 'blocked'
  /** The provider outage's start; null once resuming. */
  outageSince: string | null
  /** The next probe; null once resuming. */
  nextAttemptAt: string | null
  /** The outage's failure, such as "HTTP 503" or "connection failure". */
  failure: string | null
  /** Reply text received before the disconnect, kept for the resumed call. */
  partialContent: string | null
  partialReasoning: string | null
}

/** GET /api/provider-outages: a shared provider that is down now and the caller's conversations waiting for it. */
export type ProviderOutage = {
  providerId: string
  providerName: string
  since: string
  nextAttemptAt: string
  failedAttempts: number
  failure: string
  pausedConversationIds: string[]
}

export type RegistryProviderStatus = {
  providerId: string
  status: 'reachable' | 'unavailable' | 'unknown' | 'signed_in' | 'sign_in_required'
  /** The page's own, never sent: the read answered that no provider is chosen for the account's new conversations (chatSetup.ts). */
  notConfigured?: true
  /** Why the provider is not reachable, in the server's fixed wording; absent when reachable or not reported. */
  detail?: string | null
  metadata: {
    capability: { status: string; contextMaximum: number | null }
    compatibility: { status: string; detail: string | null }
  } | null
  /** One tiny real request per purpose besides conversations, when an Administrator asks and the server is reachable. */
  purposes: ProviderPurposeCheck[]
}

export type ProviderPurposeCheck = {
  purpose: 'embedding' | 'reranking'
  /** The model that was asked. */
  model: string
  /** `refused`: the server says it does not do this. `unavailable`: no answer now. */
  status: 'ready' | 'refused' | 'unavailable'
  detail: string | null
  /** Embeddings only: the vector's length, also one found earlier. */
  dimensions: number | null
}

export type Turn = { message: Message; run: Run }

type UserQuestionChoice = {
  id: string
  label: string
  description: string | null
}

export type UserQuestion = {
  id: string
  prompt: string
  /** Empty for a question that is answered in the user's own words only. */
  choices: UserQuestionChoice[]
  allowMultiple: boolean
  allowCustomResponse: boolean
}

export type ToolExecution = {
  id: string
  ownerUserId: string
  agentId: string
  conversationId: string
  runId: string
  sequence: number
  runSequence: number
  providerCallId: string
  providerTurnId: string | null
  providerToolName: string | null
  command: string | null
  status: 'pending' | 'running' | 'succeeded' | 'failed' | 'timed_out' | 'malformed_arguments' | 'execution_failed'
  error: string | null
  exitCode: number | null
  requestedAt: string
  startedAt: string | null
  completedAt: string | null
  /** What a succeeded ask_user call asked, one to 96 questions; absent on every other row. */
  questions?: UserQuestion[]
  rewound?: boolean
  /** Only on a command that moved to the background while it ran; its job has this call's ID. */
  background?: import('./backgroundCommand.ts').MovedCommand
} & (
  /** Output inline: live snapshots, every non-succeeded row, and recent completions. */
  | { stdout: string; stderr: string; stdoutBytes?: undefined; stderrBytes?: undefined }
  /** A succeeded row listed with `includeOutput=false`: UTF-8 sizes; output is read on demand (toolOutput.ts). */
  | { stdout?: undefined; stderr?: undefined; stdoutBytes: number; stderrBytes: number }
)

export type ExecJobStatus =
  | 'queued'
  | 'running'
  | 'succeeded'
  | 'failed'
  | 'timed_out'
  | 'cancelled'
  | 'execution_failed'
  | 'interrupted'

export type ExecJobScheduling = {
  lane: 'finite' | 'service'
  state: 'queued' | 'dispatched' | 'terminal'
  started: boolean
  serviceReady: null
  readiness: 'not_started' | 'application_check_required' | 'terminal'
  waitingReason: 'finite_capacity' | 'service_capacity' | 'fair_queue' | null
  leaseHeld?: boolean
  settlement?: 'not_dispatched' | 'pending' | 'confirmed' | 'unconfirmed'
  capacity: {
    finiteRunning: number
    finiteLimit: number
    serviceRunning: number
    serviceLimit: number
    serviceOutstanding: number
    queued: number
    queuedLimit: number
    ownerOutstanding: number
    ownerLimit: number
    finiteOccupied?: number
    serviceOccupied?: number
    finiteQuarantined?: number
    serviceQuarantined?: number
  }
}

export type ExecJob = {
  id: string
  command: string
  /** The device this job runs on; absent or null on Harness. */
  nodeLabel?: string | null
  status: ExecJobStatus
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  exitCode: number | null
  error: string | null
  stdoutBytes: number
  stderrBytes: number
  stdoutPath: string | null
  stderrPath: string | null
  /** Optional on older server snapshots; dispatch never establishes application readiness. */
  scheduling?: ExecJobScheduling | null
}

export type InteractiveSession = {
  sessionId: string
  agentId: string
  runId: string
  command: string
  status:
    | 'running'
    | 'succeeded'
    | 'failed'
    | 'terminated'
    | 'timed_out'
    | 'output_limit_exceeded'
    | 'execution_failed'
  exitCode: number | null
  outputBytes: number
  rows: number
  columns: number
  startedAt: string
  completedAt: string | null
  error: string | null
  /** The device this session runs on; absent on Harness. */
  nodeLabel?: string | null
}

export type ConversationCompaction = {
  id: string
  conversationId: string
  parentCompactionId: string | null
  triggerRunId: string | null
  status: 'pending' | 'succeeded' | 'failed'
  /** `tool_results`: single tool results were summarized, not the conversation; its usage is their size. */
  cutoffKind: 'ordinary_turn' | 'run' | 'provider_turn' | 'tool_results'
  cutoffSourceId: string
  sourceUnitCount: number
  sourceUsage: number
  outputUsage: number | null
  contextUsageBefore: number | null
  contextUsageAfter: number | null
  contextUsageMaximum: number | null
  contextUsageUnit: 'tokens' | 'utf8_bytes'
  /** Size of the summary, whose text is read when it is opened (compactionText.ts); null without one, 0 when it was cleared. */
  summaryBytes: number | null
  error: string | null
  createdAt: string
  completedAt: string | null
  /** Empty for `tool_results`. */
  providerName: string
  providerModel: string
  active: boolean
  /** Browser-local certainty; API values omit this and are known at read time. */
  activeKnown?: boolean
}

export type MaintenanceFailure = {
  /** Absent on snapshots from servers predating conditional dismissal. */
  failureId?: string
  executionScopeId: string
  kind: 'conversation' | 'toolPair'
  state: 'failed' | 'resolved'
  phase: 'measurement' | 'preparation' | 'summarization' | 'persistence'
  providerId: string | null
  providerName: string | null
  providerModel: string | null
  diagnostic: string
  firstFailedAt: string
  lastFailedAt: string
  failureCount: number
  resolvedAt: string | null
}

/** Every listed collection is a complete conversation or an explicitly bounded suffix.
 * Partial history is reconciled through REST after durable invalidation. */
export type ConversationLiveCoverage = {
  messagesComplete: boolean
  reasoningComplete: boolean
  runsComplete: boolean
  toolsComplete: boolean
  compactionsComplete: boolean
  historyComplete: boolean
}

export type ConversationState = {
  conversationId: string
  agentId: string
  messages: Message[]
  reasoningMessages: ReasoningMessage[]
  runs: Run[]
  toolExecutions: ToolExecution[]
  execJobs: ExecJob[]
  maintenanceFailures?: MaintenanceFailure[]
  /** Steering accepted for the active run and not yet delivered; absent when none waits. */
  pendingSteering?: PendingSteering
  /** Messages waiting in the conversation's server-side queue, in the order they will be sent; absent when none waits. */
  queuedTurns?: import('./serverQueue.ts').ServerQueuedTurn[]
  /** Present while that queue is held with no run working: behind a stopped run. */
  queueHold?: import('./serverQueue.ts').QueueHold
  interactiveSessions: InteractiveSession[]
  compactions: ConversationCompaction[]
  /** What the agent keeps of the user's requests, or the parts of a lead's task (taskLedger.ts); null without one. */
  ledger?: import('./taskLedger.ts').TaskLedger | null
  /** The conversation's own number of subagents (subagentNumber.ts); absent while its agent's applies. */
  subagentNumber?: number
  /** What the user set with /goal (goal.ts); absent without one. */
  goal?: import('./goal.ts').ConversationGoal
  coverage?: ConversationLiveCoverage
  /** The server explicitly invalidates history when a change is not covered by the live window. */
  targetedHistoryInvalidation?: true
  /** Coding conversations only (codingApi.decodeCodingSnapshot). */
  coding?: CodingSnapshot
  /** The conversation's listed subagents (subagents.ts); absent when none is listed. */
  subagents?: SubagentList
  /** Pending MCP elicitations (mcp.ts readMcpElicitations); absent when none is pending. */
  mcpElicitations?: McpElicitation[]
  /** Pending device confirmations (deviceProtections.ts readDeviceConfirmations); absent when none is pending. */
  deviceConfirmations?: DeviceConfirmation[]
}
