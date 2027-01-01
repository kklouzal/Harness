import { useDiscardConfirmation, useSessionDraft } from './DiscardChangesDialog.tsx'
import { useContextInjections } from './contextInjections.ts'
import { createChatterSignals, transcriptRowTime, type ChatterChange } from './channelChatter.ts'
import { useAccountSession } from './AccountSessionContext.ts'
import { scopedStorage } from './accountStorage.ts'
import {
  memo,
  useCallback,
  useEffect,
  useImperativeHandle,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type FormEvent,
  type Ref,
} from 'react'
import {
  applyAssistantDelta,
  isAssistantDelta,
  visiblePartialText,
  type PartialAssistant,
} from './assistantDelta.ts'
import { useChatHistory } from './useChatHistory.ts'
import {
  coversChange, historyFloorAfterRead, historyFloorOfSnapshot, historyHoldsRun, historyRelease, readHistory, releasedHistoryFloor, withinHistoryWindow,
  type HistoryFloor,
} from './historyWindow.ts'
import { isRecord } from './jsonValues.ts'
import { execJobsPath, historyListPath, stagedAttachmentsPath } from './conversationPaths.ts'
import { earlyReads, pressedConversation } from './earlyReads.ts'
import { createKnownConversations } from './knownConversations.ts'
import { useNewestRowsFirst } from './useNewestRowsFirst.ts'
import { createContentLoader, type ContentLoader } from './contentLoader.ts'
import { decodeReasoningContentRow, mergeReasoningMessages, reasoningContentPath } from './reasoningContent.ts'
import { decodeToolOutputRow, toolOutputPath, type ToolOutput } from './toolOutput.ts'
import { CompactionSnapshotProtocolError, createCompactionReader, latestFailedCompaction as findLatestFailedCompaction, mergeHistoricalCompactions, reconcileCompactionSnapshot } from './compactionHistory.ts'
import { createCompactionTextLoader, type CompactionText } from './compactionText.ts'
import { decodeExecJobsScheduling } from './execJobScheduling.ts'
import { BackgroundCommandContext, withMovedCommandJobs, type BackgroundCommandActions } from './backgroundCommand.ts'
import { createExecJobActions, execJobNoticeForSelection, type ExecJobAction, type ExecJobNotice } from './execJobActions.ts'
import { stagedAttachmentRetirementConfirmed } from './attachmentRetirement.ts'
import { confirmedAttachmentPublicationId, decodeUploadedAttachment, decodeUploadInventory, MAX_UPLOAD_FILES, uploadDefiniteRefusal,
  uploadedAttachmentId, uploadFileLabel } from './attachmentUploads.ts'
import {
  appendQueuedTurn,
  insertAnswer,
  removeLocalQueuedTurn,
  transitionQueuedTurn,
  updateQueuedTurn,
  type QueuedTurn,
} from './composerQueue.ts'
import { hasArrived, sendingTurn, type SendingMessage } from './sendingMessage.ts'
import { composerDraft, setComposerDraft } from './composerDrafts.ts'
import {
  openQuestionTools,
  projectedQuestionExecutionIds,
  questionCards,
  questionTerminalMessageIds,
} from './askUser.ts'
import { prepareTranscript } from './transcriptView.ts'
import { hasRunDiagnostic } from './transcript.ts'
import {
  autoConversationTitle, conflictsWithChatCreation, createdConversationId, DEFAULT_CONVERSATION_TITLE, type MessageSearchHit,
} from './conversationCreation.ts'
import { awaitManualCompaction, manualCompactionNotice, manualCompactionPath } from './manualCompaction.ts'
import { chatAfterDelete, listedChats } from './chatSelection.ts'
import { CHATS_LIST, hasOwnOrder, PROJECTS_LIST, withMoves } from './listOrder.ts'
import { useOpenProjects } from './projectFolds.ts'
import { RailDivider } from './RailDivider.tsx'
import { useListOrder } from './RailOrder.tsx'
import { stampConversationActivity, type ConversationDirectoryView } from './conversationDirectory.ts'
import type { ComposerSessionState, QueueEdit } from './composerSession.ts'
import { decodeConversation, decodeExecutionScopes } from './workspaceContracts.ts'
import { applyAcceptedTurn, dispatchQueuedHead } from './queuedTurnDispatch.ts'
import { beginTurnEdit, isEditableTurnMessage, turnEditPath, turnEditRequest, type TurnEdit } from './turnEdit.ts'
import { branchPath, decodeBranch, filesDiffer, isBranchableConversation, type BranchPlace } from './conversationBranch.ts'
import { BranchFilesDialog } from './BranchFilesDialog.tsx'
import { retryWhileSettling } from './settlingRetry.ts'
import {
  commandExecutionPath,
  commandExecutionRequest,
  commandResultNotice,
  composerSubmission,
  createCommandCatalog,
  decodeCommandResult,
  type CommandListing,
  type CommandNotice,
  type CommandResult,
  type SlashCommandInvocation,
} from './slashCommands.ts'
import { SlashCommandNotice } from './SlashCommandMenu.tsx'
import {
  canDeleteConversation,
  conversationQueueDeletionNote,
  describeLocalUnsentWork,
  removeConversationsFromComposerSession,
  summarizeConversationUnsentWork,
  type PendingAttachmentWork,
} from './unsentWork.ts'
import {
  candidateMessageLabel,
  captureContextEstimateSource,
  composerContextStatus,
  contextEstimateDurableSubjectMatches,
  contextEstimateIdentityMatches,
  contextEstimateSubjectMatches,
  contextEstimateSourcesEqual,
  decodeContextEstimate,
  normalizeCandidateMessage,
  type ContextEstimate,
  type ContextEstimateIdentity,
  type ContextSettings,
} from './contextEstimate.ts'
import { conciseTerminalRunStatus, reconcileRuns } from './runStatus.ts'
import { openReconnectingEventSource } from './reconnectingEventSource.ts'
import { sessionEventSource, streamRefusal } from './sessionEventStream.ts'
import { sessionResourceUrl } from './sessionTransport.ts'
import { createLinkedReadCancellation } from './readCancellation.ts'
import type { AttentionView } from './ConversationRail.tsx'
import { attentionSummary } from './notifications.ts'
import { isProviderProgress, workingActivity, type ProviderProgress } from './providerTelemetry.ts'
import {
  RuntimeInspector,
  RuntimeInspectorBody,
  decodeExecJobDetail,
  execJobDetailRequestMatches,
  execJobDetailPath,
  execJobDetailRevision,
  reconcileExecJobs,
  type ExecJob,
  type ExecJobDetail,
  type ExecJobDetailRequest,
  type InteractiveSession,
} from './execJobs.ts'
import { isEnabledChatProvider, type ProviderPluginDescriptor, type ProviderRecord } from './providerRegistry.ts'
import {
  canonicalReasoningEffort,
  conversationSelectionLockedNote,
  decodeProviderModelCatalog,
  deriveProviderSelection,
  providerModelLabel,
  providerSelectionRequest,
  providerSelectionRequestIsCurrent,
  selectionForModel,
  type ConversationProviderSelection,
  type ProviderModelCatalog,
  type ProviderSelectionRequestIdentity,
} from './providerSelection.ts'
import { AcknowledgedResponseError, ApiError, api, createRequestId, failureText, jsonRequest, mergeOrdered, type ApiResponseAcknowledgement } from './appApi.ts'
import { JumpToLatest, WorkspaceContent, WorkspaceEmptyState, WorkspaceFrame, WorkspaceHeader } from './AppPrimitives.tsx'
import { compactByteCount } from './byteCount.ts'
import { McpConversationControl } from './McpConversationPanel.tsx'
import type { McpResourceLinkActions } from './McpResourceLinks.tsx'
import { isMcpToolProgress, mcpPaths, mcpServerInUse, readMcpAttachResult, type McpConversationSelection, type McpElicitation } from './mcp.ts'
import type { DeviceConfirmation } from './deviceProtections.ts'
import { McpLiveContext, createMcpLiveStore, hostedToolExecutionIds } from './mcpLiveActivity.ts'
import { LiveToolCallContext, createLiveToolCallStore, isToolCallPiece } from './liveToolCalls.ts'
import { AnswerClock } from './answerDeadline.ts'
import type {
  Agent,
  Attachment,
  Conversation,
  ConversationCompaction,
  MaintenanceFailure,
  ConversationState,
  ExecutionScopes,
  Message,
  PendingSteering,
  ReasoningMessage,
  Run,
  SkillChip,
  ToolExecution,
} from './appTypes.ts'
import { editedTurnSkills, skillRefusalText, withSkill } from './skillChips.ts'
import {
  acquireRequest,
  applyToolCallPiece,
  applyToolCallStart,
  conversationSelectionMatches,
  decodeRunProviderMetrics,
  decodeConversationMessages,
  decodePendingQuestionReceipts,
  decodeQueueDeletion,
  decodeServerQueuedTurn,
  decodeStagedAttachments,
  decodeSteerRunResponse,
  initialConversationLoad,
  isConversationState,
  isConversationInteractiveSessions,
  reconcileReadMembership,
  snapshotNeedsHistoryReconciliation,
  isToolCallStart,
  reconcileToolCallStarts,
  reconcileToolExecutions,
  releaseRequest,
  RunProviderMetricsDecodeError,
  settleToolCallStarts,
  transitionConversationLoad,
  type LiveToolCallStart,
  type RequestGuard,
} from './appState.ts'
import { TurnTimer } from './TurnTimer.tsx'
import { decodeServerTime, nextServerClockOffset } from './serverClock.ts'
import { waitingMessages, withoutWaiting, type LocalPendingSteering } from './pendingSteering.ts'
import { QUEUE_ENTRY_GONE, applyQueueEdit, composeQueueList, sameServerQueue, serverQueuePath, serverQueuedAttachmentCount, withServerEntry, type QueueHold, type ServerQueuedTurn } from './serverQueue.ts'
import { ChatComposer, TranscriptViewToggles } from './ChatComposer.tsx'
import { ConversationFileDrop } from './ConversationFileDrop.tsx'
import { MessageAttachingContext, type AttachableFile } from './attachableFile.ts'
import { composerLimitsText, composerMediaLimits, stagedMediaNotice, uploadRefusal, type ComposerMediaLimits } from './mediaLimits.ts'
import { ConversationNodeField, ConversationNodeNotes, useConversationNode } from './NodeControls.tsx'
import { ChatLiveTail } from './ChatLiveTail.tsx'
import { TaskLedgerPanel } from './TaskLedger.tsx'
import { isClosedPart, type TaskLedger } from './taskLedger.ts'
import { OpenQuestions, useQuestionStorage, type QuestionAction } from './QuestionPicker.tsx'
import { removeQuestionDraft } from './questionDrafts.ts'
import type { ConversationGoal } from './goal.ts'
import { liveOrKeptPartial } from './providerWait.ts'
import { useEscapeStop } from './escapeStop.ts'
import { useTypeToMessage } from './typeToMessage.ts'
import { ChatTranscript } from './ChatTranscript.tsx'
import { ChatSetupNotice, CONVERSATION_RAIL_ID, ConversationManageControls, ConversationRail } from './ConversationRail.tsx'
import { NewConversationDialog } from './NewConversationDialog.tsx'
import type { ChatSetupNeed, ChatSetupTarget } from './chatSetup.ts'
import { channelConversationNote, useChannelConversations } from './channelConversations.ts'
import { useViewSwitch } from './viewSwitches.ts'
import { useStableCallback, type WorkspaceControls } from './workspaceControls.ts'
import { decodeCodingSnapshot, type InvariantViolation, type ParkedBranch, type CodingCheckpoint, type CodingConversation, type CodingConversationCreated, type CodingProject, type CodingSnapshot } from './codingApi.ts'
import { preparesFiles, rewindSummary, treeWait, withPreparedMessage } from './codingModel.ts'
import { STORAGE_RECOVERY_POLL_MS, useCodingConversation, useCodingExecution, useCodingProjects } from './codingHooks.ts'
import type { ProjectSettingsTab } from './CodingBar.tsx'
import type { CodingInspectorTab } from './CodingInspector.tsx'
import { LazyView, splitView } from './ViewLoading.tsx'
import { ConversationSubagentsField, useConversationSubagentNumber } from './SubagentNumberControls.tsx'
import { SubagentList, SubagentReadOnlyNote, SubagentTranscript } from './SubagentViews.tsx'
import { useStopAll } from './conversationStop.ts'
import { PendingWakeNotice } from './PendingWakeNotice.tsx'
import type { SubagentLinks } from './SubagentLink.tsx'
import { decodeLinkedSubagents, isWorkingSubagent, mainStatus, stillWorkingText, subagentConversationTitle, type Subagent, type SubagentList as ListedSubagents } from './subagents.ts'
import { Icon } from './icons.tsx'

const EMPTY_EXEC_JOBS: ExecJob[] = []
const EMPTY_QUEUED_TURNS: QueuedTurn[] = []
const EMPTY_SERVER_QUEUE: { conversationId: string | null; entries: ServerQueuedTurn[]; hold: QueueHold | null } = { conversationId: null, entries: [], hold: null }
const EMPTY_SERVER_QUEUE_BUSY: ReadonlyMap<string, string> = new Map()
const EMPTY_ATTACHMENTS: Attachment[] = []
const EMPTY_SKILLS: SkillChip[] = []
const EMPTY_STAGED_SKILLS: Record<string, SkillChip[]> = {}
const EMPTY_VIOLATIONS: InvariantViolation[] = []
const EMPTY_PARKED_BRANCHES: readonly ParkedBranch[] = []
const EMPTY_SUBAGENTS: Subagent[] = []
const EMPTY_PENDING_CARDS = { elicitations: [] as McpElicitation[], deviceConfirmations: [] as DeviceConfirmation[] }
const ChatRuntimeInspector = memo(RuntimeInspector)
// A coding conversation's views and the project dialogs are one lazily loaded chunk (CodingViews.tsx).
const codingViews = () => import('./CodingViews.tsx')
const CodingBar = splitView(() => codingViews().then(module => module.CodingBar))
const CodingInspector = splitView(() => codingViews().then(module => module.CodingInspector))
const NewProjectDialog = splitView(() => codingViews().then(module => module.NewProjectDialog))
const CodingConversationDialog = splitView(() => codingViews().then(module => module.CodingConversationDialog))
const ProjectSettingsDialog = splitView(() => codingViews().then(module => module.ProjectSettingsDialog))
/** Consecutive invalid conversation snapshots tolerated before live updates stop. */
const INVALID_SNAPSHOT_RECONNECTS = 3
/** First reconnect delay after an invalid snapshot; doubles per consecutive one. */
const INVALID_SNAPSHOT_BACKOFF_MS = 2_000

export type ChatWorkspaceHandle = {
  reloadConversation(): void
  providerEdited(providerId: string): void
  revealConversation(focusComposerFor?: string): void
  resetConversationState(): void
  /** Shows a subagent child inside its parent, the conversation being (or about to be) selected. */
  showSubagent(parentConversationId: string, conversationId: string): void
  setContextEstimate(value: null): void
  /** Conversations that were deleted elsewhere (another tab or device, a command) and left the list: their drafts go
   * too, and when the shown one is among them the chat moves on as after its own Delete. */
  conversationsDeletedElsewhere(conversationIds: readonly string[]): void
  /** The project and title a loaded project list shows for the conversation; null when none lists it. */
  listedCodingConversation(conversationId: string): { projectId: string; title: string } | null
  /** Coding conversations of these projects (null: maybe of any) were created, renamed or deleted elsewhere: the
   * projects are read again, and so is the conversation list of each that has one loaded. */
  projectsChangedElsewhere(projectIds: readonly string[] | null): void
  /** A turn started in a conversation of the project; `started` names it when that was just now. */
  projectActivity(projectId: string, at: string, started: string | null): void
  /** The order of the projects, or of the conversations of the project with this ID, changed: one row's place, or (null) all. */
  projectOrderChanged(list: string, placed: { id: string; position: number } | null): void
  /** A turn of the conversation ended, or its question still waits: its project's row is read again. */
  turnEnded(conversationId: string): void
  discardPendingAttachments(conversationId: string): void
  /** Asks which agent to chat with, that one (or the one used last) chosen; with one agent it is created at once. */
  newConversation(agentId?: string): void
  newProject(): void
  /** A `channel-chatter` user event, or null when such events may have been missed (the user stream reconnected). */
  channelChatterChanged(change: ChatterChange): void
}

type PendingUploadIdentity = { id: string; label: string; byteLength: number; attempt: number; warning: string }
type AttachmentUploadBatch = {
  agentId: string
  conversationId: string
  title: string
  pending: File[]
  selectedIds: string[]
  started: boolean
  paused: boolean
  attempted: number
  notices: string[]
  problem: string | null
  unresolved: PendingUploadIdentity | null
}
type AttachmentUploadOperation = {
  batch: AttachmentUploadBatch
  controller: AbortController
  scopeEpoch: number
  attachmentId: string | null
  selectionChangedBeforeIdentity: boolean
  excluded: boolean
  current: { label: string; byteLength: number; attempt: number } | null
  acknowledgement: ApiResponseAcknowledgement | null
  resolved: boolean
}
type AttachmentUploadView = PendingAttachmentWork & {
  remainingNames: string[]
  active: boolean
  problem: string | null
  unresolved: boolean
}
type StagedUploadReview = { token: number; scopeEpoch: number; rows: Attachment[] | null; loading: boolean; error: string | null; visibleCount: number }

type ChatWorkspaceProps = {
  /** Whether the chat view is shown. The owner stays mounted while hidden: a
   * conversation loads once shown (or when it has queued turns) and its live
   * state, queue dispatch and estimates then continue in other views. */
  active: boolean
  controls: WorkspaceControls
  agents: Agent[]
  selectedAgent: Agent | null
  selectedAgentId: string | null
  /** The conversations this page holds, across all agents. */
  directory: ConversationDirectoryView<Conversation>
  selectedConversationId: string | null
  loadingAgents: boolean
  loadingConversations: boolean
  /** A conversation this page does not hold is being read before it opens. */
  openingConversation: boolean
  providers: ProviderRecord[]
  /** False until the provider list has been read: a provider that is not in it says nothing before that. */
  providersLoaded: boolean
  providerPlugins: ProviderPluginDescriptor[]
  contextSettings: ContextSettings | null
  contextControlRevision: number
  composerDrafts: Record<string, string>
  queuedTurnsByConversation: Record<string, QueuedTurn[]>
  composerSession: ComposerSessionState
  editingQueuedTurn: QueueEdit | null
  /** The agent list could not be read (as opposed to being empty). */
  agentsLoadFailed: boolean
  /** What a conversation still needs before it can start (chatSetup.ts), and the way to it. */
  setup: ChatSetupNeed | null
  administrator: boolean
  openSetup: (target: ChatSetupTarget) => void
  attention: AttentionView
  /** The conversation that this tab showed last, before a reload. */
  restoredConversationId: string | null
  agentMutations: RequestGuard
  ref?: Ref<ChatWorkspaceHandle>
}

/** What a conversation left keeps beside its rows (knownConversations.ts): sections of the live state that move the page when they appear. */
type KnownSections = {
  compactions: ConversationCompaction[]
  maintenanceFailures: MaintenanceFailure[]
  taskLedger: TaskLedger | null
  goal: ConversationGoal | null
  codingSnapshot: { conversationId: string; value: CodingSnapshot } | null
  subagentSnapshot: { conversationId: string; value: ListedSubagents | null } | null
}

type ChatDialog =
  | { kind: 'new-chat'; agentId: string }
  | { kind: 'create-project' }
  | { kind: 'new-conversation'; project: CodingProject; fork: { checkpoint: CodingCheckpoint; conversationTitle: string } | null }
  | { kind: 'settings'; projectId: string; tab: ProjectSettingsTab }

/**
 * Owner of the selected conversation: its durable/live state, SSE lifecycle,
 * local turn dispatch, context estimates and chat view. Selection, the composer
 * session and cross-view navigation stay with the shell (WorkspaceControls).
 */
export const ChatWorkspace = memo(function ChatWorkspace({
  active, controls, agents, selectedAgent, selectedAgentId, directory: directoryView, selectedConversationId,
  loadingAgents, loadingConversations, openingConversation, providers, providersLoaded, providerPlugins, contextSettings, contextControlRevision, composerDrafts,
  queuedTurnsByConversation, composerSession, editingQueuedTurn, agentsLoadFailed, setup, administrator, openSetup, attention, restoredConversationId, agentMutations, ref,
}: ChatWorkspaceProps) {
  const {
    selectedAgentIdRef, selectedConversationIdRef, composerSessionRef, explicitNavigationGenerationRef,
    directory, setSelectedConversationId, setSelectedAgentId, setComposerDrafts, setQueuedTurnsByConversation, setEditingQueuedTurn, setEditingTurn,
    setComposerConversations, invalidateAttention, setPendingAttachmentWork, setChannelError, tryAcquireAgentMutation,
    releaseAgentMutation, agentMutationsRef, selectView, openConversation, openProjectRules, openMemoryStatus,
  } = controls
  const { conversations } = directoryView
  const codingProjects = useCodingProjects(active)
  const listOrder = useListOrder(directory, codingProjects)
  const movedChats = listOrder.moves[CHATS_LIST]
  const shownChats = useMemo(() => withMoves(listedChats(conversations, directoryView.reachesBackTo, selectedConversationId, directoryView.ownOrder),
    movedChats, (conversation) => conversation.id), [conversations, directoryView.ownOrder, directoryView.reachesBackTo, movedChats, selectedConversationId])
  // Bindings are an Administrator's (the same role that gets openProjectRules); nobody else has channel conversations.
  const conversationListSignal = useMemo(() => shownChats.map((conversation) => conversation.id).sort().join(','), [shownChats])
  const channelConversations = useChannelConversations(active && openProjectRules !== null && directoryView.status !== 'loading', conversationListSignal, api)
  const [switchingProvider, setSwitchingProvider] = useState(false)
  const [conversationProviderError, setConversationProviderError] = useState<string | null>(null)
  const [catalogRevision, setCatalogRevision] = useState(0)
  const [conversationModelCatalog, setConversationModelCatalog] = useState<ProviderModelCatalog | null>(null)
  const [conversationModelCatalogLoading, setConversationModelCatalogLoading] = useState(false)
  const conversationCatalogGenerationRef = useRef(0)
  const conversationCatalogRequestRef = useRef<ProviderSelectionRequestIdentity | null>(null)
  const conversationCatalogAbortRef = useRef<AbortController | null>(null)
  const conversationSelectionGenerationRef = useRef(0)
  const conversationSelectionRequestRef = useRef<ProviderSelectionRequestIdentity | null>(null)
  const conversationSelectionAbortRef = useRef<AbortController | null>(null)
  const [messages, setMessages] = useState<Message[]>([])
  const [stagedAttachments, setStagedAttachmentState] = useState<Attachment[]>([])
  // Skills attached in the composer, per conversation, until the message is sent (this tab only). While a sent message
  // is edited they are that message's, and the ones it replaced come back when the edit ends.
  // Kept in the composer session (composerSession.ts), so a reload restores them with the draft text.
  const stagedSkillsByConversation = composerSession.skills ?? EMPTY_STAGED_SKILLS
  // While a sent message is edited: which of its skills the edit left out (retired, or past the limit), or null.
  const [editSkillNote, setEditSkillNote] = useState<{ conversationId: string; text: string } | null>(null)
  const stagedAttachmentsRef = useRef<Attachment[]>([])
  const stagedOwnerRef = useRef<string | null>(null)
  const stagedChoiceRef = useRef<{ scope: string | null; edited: boolean; ids: string[] }>({ scope: null, edited: false, ids: [] })
  // Staging mutations include removals of rows first inserted during a read.
  // Array identity versions the whole small collection, including those absences.
  const setStagedAttachments = (update: Attachment[] | ((current: Attachment[]) => Attachment[])) => {
    const next = typeof update === 'function' ? update(stagedAttachmentsRef.current) : update
    stagedAttachmentsRef.current = next
    stagedOwnerRef.current = JSON.stringify([selectedAgentIdRef.current, selectedConversationIdRef.current])
    setStagedAttachmentState(next)
  }
  const [uploadingFiles, setUploadingAttachments] = useState(false)
  // The conversations that shown files are being attached to (attachShownFile), one entry per file.
  const [attachingTo, setAttachingTo] = useState<readonly string[]>([])
  const uploadingAttachments = uploadingFiles || attachingTo.includes(selectedConversationId ?? '')
  const [attachmentError, setAttachmentError] = useState<string | null>(null)
  const [attachmentAdmissionError, setAttachmentAdmissionError] = useState<string | null>(null)
  const [pendingUploadView, setPendingUploadView] = useState<AttachmentUploadView | null>(null)
  const attachmentUploadRef = useRef<AttachmentUploadOperation | null>(null)
  const pendingAttachmentBatchRef = useRef<AttachmentUploadBatch | null>(null)
  const pendingAttachmentRemovalsRef = useRef<string[]>([])
  const attachmentScopeEpochRef = useRef(0)
  const stagedChoiceEpochRef = useRef(0)
  const stagedReviewReadRef = useRef<AbortController | null>(null)
  const stagedReviewTokenRef = useRef(0)
  const stagedReviewRef = useRef<StagedUploadReview | null>(null)
  const [stagedReview, setStagedReviewState] = useState<StagedUploadReview | null>(null)
  const [reasoningMessages, setReasoningMessages] = useState<ReasoningMessage[]>([])
  // Reasoning text and older succeeded tool output are read on demand, per loaded
  // conversation lifecycle (see the load effect).
  const [reasoningContent, setReasoningContent] = useState<ContentLoader<string> | null>(null)
  const [toolOutput, setToolOutput] = useState<ContentLoader<ToolOutput> | null>(null)
  const [compactionText, setCompactionText] = useState<ContentLoader<CompactionText> | null>(null)
  const [runs, setRuns] = useState<Run[]>([])
  const [toolExecutions, setToolExecutions] = useState<ToolExecution[]>([])
  const conversationRowsRef = useRef({ messages, reasoningMessages, runs, toolExecutions })
  useLayoutEffect(() => { conversationRowsRef.current = { messages, reasoningMessages, runs, toolExecutions } },
    [messages, reasoningMessages, runs, toolExecutions])
  // A coalesced history read starts after the commit of the read before it (above, the rows reference has then
  // caught up). Started earlier, it would take that read's not yet committed rows as changed during it, and keep
  // a row it reports deleted.
  const historyFollowUpRef = useRef<(() => void) | null>(null)
  const [historyFollowUp, setHistoryFollowUp] = useState(0)
  useLayoutEffect(() => {
    const start = historyFollowUpRef.current
    historyFollowUpRef.current = null
    start?.()
  }, [historyFollowUp])
  // The conversations left last, shown again at once when they are opened (knownConversations.ts).
  const [knownConversations] = useState(() => createKnownConversations<KnownSections>())
  const [compactions, setCompactionState] = useState<ConversationCompaction[]>([])
  const compactionsRef = useRef<ConversationCompaction[]>([])
  // Observed receipt authority advances synchronously before React publication,
  // so deferred first SSE can be checked against the just-loaded REST receipt.
  const setCompactions = (update: ConversationCompaction[] | ((current: ConversationCompaction[]) => ConversationCompaction[])) => {
    const next = typeof update === 'function' ? update(compactionsRef.current) : update
    compactionsRef.current = next
    setCompactionState(next)
  }
  const [maintenanceFailures, setMaintenanceFailures] = useState<MaintenanceFailure[]>([])
  const [taskLedger, setTaskLedger] = useState<TaskLedger | null>(null)
  const [goal, setGoal] = useState<ConversationGoal | null>(null)
  const [toolCallStarts, setToolCallStarts] = useState<LiveToolCallStart[]>([])
  const [providerProgress, setProviderProgress] = useState<ProviderProgress | null>(null)
  // MCP tool progress (events), pending elicitations and device confirmations (snapshots) of the shown conversation; rows read them per tool.
  const [mcpLive] = useState(createMcpLiveStore)
  // What the calls being written say so far (events); only their rows read it.
  const [liveToolCalls] = useState(() => createLiveToolCallStore())
  const [pendingCards, setPendingCards] = useState<{ conversationId: string; elicitations: McpElicitation[]; deviceConfirmations: DeviceConfirmation[] } | null>(null)
  const [partialAssistant, setPartialAssistant] = useState<PartialAssistant | null>(null)
  const [partialReasoning, setPartialReasoning] = useState<PartialAssistant | null>(null)
  const [expandReasoningBlocks, setExpandReasoningBlocks] = useState(false)
  const [expandTools, setExpandTools] = useState(false)
  const [showInjections, setShowInjections] = useState(false)
  const { session: accountSession } = useAccountSession()
  const viewPreferences = useMemo(() => scopedStorage(() => window.localStorage, accountSession.scope), [accountSession.scope])
  // Offered only where the conversation has channel chatter.
  const [showChatter, setShowChatter] = useViewSwitch(viewPreferences, 'chat.show-channel-chatter.v1')
  const [showUsage, setShowUsage] = useViewSwitch(viewPreferences, 'chat.show-usage.v1')
  const [showHeaderControls, setShowHeaderControls] = useViewSwitch(viewPreferences, 'chat.show-header-controls.v1')
  const [showTaskLedger, setShowTaskLedger] = useViewSwitch(viewPreferences, 'chat.show-task-ledger.v1')
  const [showSubagents, setShowSubagents] = useViewSwitch(viewPreferences, 'chat.show-subagents.v1')
  const [chatterSignals] = useState(createChatterSignals)
  const editingTurn = composerSession.sentEdit ?? null
  const [sendingTurnEdit, setSendingTurnEdit] = useState(false)
  const sentEditPending = useRef(false)
  const replaceEdit = useDiscardConfirmation()
  useEffect(() => replaceEdit.dismiss(), [active, selectedConversationId, replaceEdit.dismiss])
  // Explicit Edit and Cancel actions move to the draft. Merely restoring a
  // session or switching conversations must never summon a phone keyboard.
  const focusEditedDraft = useRef<string | null>(null)
  useLayoutEffect(() => {
    const requested = focusEditedDraft.current
    focusEditedDraft.current = null
    if (requested && active && selectedConversationId === requested) document.getElementById('message')?.focus()
  }, [active, selectedConversationId, editingTurn, editingQueuedTurn])
  /** Stops an edit's settling retries when the conversation changes or the workspace unmounts. */
  const turnEditRetriesRef = useRef(new AbortController())
  useEffect(() => {
    const controller = new AbortController()
    turnEditRetriesRef.current = controller
    return () => controller.abort()
  }, [selectedConversationId])
  const [executionScopes, setExecutionScopes] = useState<ExecutionScopes | null>(null)
  const executionScopeReadGenerationRef = useRef(0)
  const [executionScopeReload, setExecutionScopeReload] = useState(0)
  const [executionScopeRead, setExecutionScopeRead] = useState<{
    conversationId: string; loading: boolean; error: string | null
  } | null>(null)
  const [resumeRuns, setResumeRuns] = useState<Record<string, string>>({})
  const [steeringQueuedTurnId, setSteeringQueuedTurnId] = useState<string | null>(null)
  // Messages accepted for the active run's next step, shown at the end of the transcript only while that run is still the
  // active one. The conversation's live state lists them (so a reload and other tabs show them too); the local copy only
  // bridges from an accepted request to the next live state (pendingSteering.ts).
  const [pendingSteering, setPendingSteering] = useState<LocalPendingSteering | null>(null)
  const [listedPendingSteering, setListedPendingSteering] = useState<PendingSteering | null>(null)
  // The conversation's queue as the server holds it (serverQueue.ts): the live state lists it, and an accepted
  // request's entry is added here until the next state does. `conversationId` is the conversation it was read for.
  const [serverQueue, setServerQueue] = useState(EMPTY_SERVER_QUEUE)
  const serverQueueRef = useRef(serverQueue)
  serverQueueRef.current = serverQueue
  // Entries with a change (Saving, Deleting) on its way to the server: their actions wait for the answer.
  const [serverQueueBusy, setServerQueueBusy] = useState(EMPTY_SERVER_QUEUE_BUSY)
  const queueWrites = useRef(new Set<string>())
  const [rejectedEdit, setRejectedEdit] = useState<QueueEdit | null>(null)
  if (rejectedEdit && rejectedEdit !== editingQueuedTurn) setRejectedEdit(null)
  // The server's clock minus this page's, from the conversation stream (serverClock.ts); it is the page's, not one
  // conversation's, so it is kept across conversations.
  const [serverClockOffset, setServerClockOffset] = useState<number | null>(null)
  const dispatchingConversationIdsRef = useRef(new Set<string>())
  // Slash commands: listings shared by the composer menu and submission, the
  // conversations with a command submission in flight, and the latest result.
  const [commandCatalog] = useState(() => createCommandCatalog(api))
  /** The command each conversation is running, with the handle that cancels its request. */
  const commandSubmissionsRef = useRef(new Map<string, { label: string; controller: AbortController }>())
  /** A draft submitted before the choices of its context were known (submitComposer). */
  const submitWithScopesRef = useRef<{ conversationId: string; content: string } | null>(null)
  const [sending, setSending] = useState<SendingMessage | null>(null)
  /** Each conversation's latest command reply, so a reply that arrives while another conversation is shown waits there. */
  const [commandNotices, setCommandNotices] = useState<Readonly<Record<string, CommandNotice>>>({})
  const setCommandNotice = (conversationId: string, update: (current: CommandNotice | null) => CommandNotice | null) =>
    setCommandNotices((current) => {
      const previous = Object.hasOwn(current, conversationId) ? current[conversationId]! : null
      const next = update(previous)
      if (next === previous) return current
      const { [conversationId]: _replaced, ...rest } = current
      return next ? { ...rest, [conversationId]: next } : rest
    })
  const commandNotice = selectedConversationId && Object.hasOwn(commandNotices, selectedConversationId)
    ? commandNotices[selectedConversationId]! : null
  const cancelCommand = (conversationId: string) => commandSubmissionsRef.current.get(conversationId)?.controller.abort()
  // Bumped by every /mcp result: the header's MCP control then re-reads the selection (the
  // conversation stream does not carry it).
  const [mcpRefreshKey, setMcpRefreshKey] = useState(0)
  // The selection the header control last read or saved: the composer's "Attach MCP resource" and the
  // transcript's resource links use it for the selected conversation only.
  const [mcpSelection, setMcpSelection] = useState<{ conversationId: string; selection: McpConversationSelection } | null>(null)
  const reportMcpSelection = useStableCallback((conversationId: string, selection: McpConversationSelection) =>
    setMcpSelection({ conversationId, selection }))
  const [cancellingRunId, setCancellingRunId] = useState<string | null>(null)
  const [execJobsOpen, setExecJobsOpen] = useState(false)
  const [execJobs, setExecJobs] = useState<ExecJob[]>([])
  const [interactiveSessions, setInteractiveSessions] = useState<InteractiveSession[]>([])
  const [execJobsConversationId, setExecJobsConversationId] = useState<string | null>(null)
  const [selectedExecJobId, setSelectedExecJobId] = useState<string | null>(null)
  const [execJobDetail, setExecJobDetail] = useState<ExecJobDetail | null>(null)
  const [execJobDetailLoading, setExecJobDetailLoading] = useState(false)
  const [execJobError, setExecJobError] = useState<string | null>(null)
  const [execJobNotice, setExecJobNotice] = useState<ExecJobNotice | null>(null)
  const execJobActionRef = useRef<ExecJobAction | null>(null)
  const [cancellingExecJobId, setCancellingExecJobId] = useState<string | null>(null)
  const execJobDetailRequestRef = useRef<ExecJobDetailRequest | null>(null)
  const [creatingConversation, setCreatingConversation] = useState(false)
  const creatingConversationRef = useRef(false)
  const [editConversationTitle, setEditConversationTitle] = useState('')
  const conversationTitleDraftGenerationRef = useRef(0)
  const [conversationMutations, setConversationMutations] = useState<RequestGuard>(() => new Set())
  const conversationMutationsRef = useRef<RequestGuard>(new Set())
  const [savingConversationId, setSavingConversationId] = useState<string | null>(null)
  const [deletingConversationId, setDeletingConversationId] = useState<string | null>(null)
  const [conversationEditStatus, setConversationEditStatus] = useState<string | null>(null)
  const [contextEstimate, setContextEstimate] = useState<ContextEstimate | null>(null)
  const [contextEstimateIdentity, setContextEstimateIdentity] = useState<ContextEstimateIdentity | null>(null)
  const [contextEstimateStatus, setContextEstimateStatus] = useState<'pending' | 'loading' | 'unavailable'>('pending')
  const [contextEstimateStatusIdentity, setContextEstimateStatusIdentity] = useState<ContextEstimateIdentity | null>(null)
  // Conversations whose manual compaction this tab started and has not seen end (manualCompaction.ts).
  const [manualCompactions, setManualCompactions] = useState<ReadonlySet<string>>(() => new Set())
  const manualCompacting = selectedConversationId !== null && manualCompactions.has(selectedConversationId)
  const manualCompactionWatchRef = useRef(new AbortController())
  useEffect(() => {
    const controller = new AbortController()
    manualCompactionWatchRef.current = controller
    return () => controller.abort()
  }, [])
  const [clearingContext, setClearingContext] = useState(false)
  const contextEstimateSequenceRef = useRef(0)
  const contextEstimateIdentityRef = useRef<ContextEstimateIdentity | null>(null)
  const contextEstimateWorkRef = useRef<{ controller: AbortController; timer: number } | null>(null)
  const contextEstimateQueueCountRef = useRef(-1)
  const [loadingMessages, setLoadingMessages] = useState(false)
  /** Why the last context estimate failed (the server's reason), shown with "unavailable". */
  const [contextEstimateError, setContextEstimateError] = useState<string | null>(null)
  // The conversation whose history read failed last: an empty transcript is then unknown, not "no messages".
  const [historyUnavailableFor, setHistoryUnavailableFor] = useState<string | null>(null)
  // The conversation whose live stream and history may load: one the chat view
  // has shown, or one with queued turns to dispatch. It then stays live while
  // other views are open. Selecting an agent elsewhere loads nothing yet.
  const [liveConversationId, setLiveConversationId] = useState<string | null>(null)
  // The conversation whose REST load settled or snapshot applied: its runs are
  // observed, so queue dispatch and execution-scope reads may use them.
  const [settledConversationId, setSettledConversationId] = useState<string | null>(null)
  const [conversationReload, setConversationReload] = useState(0)
  const conversationReloadingRef = useRef(false)
  const conversationLifecycleRef = useRef(0)
  const conversationSelectionVersionRef = useRef(0)
  // The held history window (historyWindow.ts): its first run while older history exists, null when it is the whole
  // history, undefined until a read of this conversation succeeds. Older windows are read as the reader scrolls up.
  const historyFloorRef = useRef<HistoryFloor | undefined>(undefined)
  const [hasOlderHistory, setHasOlderHistory] = useState(false)
  // Reads the next older window, or with a run every window back to that run's start (a search hit's position).
  // False: another older read moved the window first, so nothing was merged.
  const olderHistoryRef = useRef<((signal: AbortSignal, toRunId?: string) => Promise<boolean>) | null>(null)
  // A message-search hit being shown (openMessageHit): its conversation is opened, the history is read back to its run
  // when the held window starts after it, and the transcript then shows the message (useChatHistory reveal).
  const foundMessageRef = useRef<{ conversationId: string; messageId: string; runId: string | null; requestedAt: number
    phase: 'waiting' | 'extending' | 'extended' } | null>(null)
  const [foundMessageRequests, setFoundMessageRequests] = useState(0)
  const [foundMessageNotice, setFoundMessageNotice] = useState<{ conversationId: string; text: string } | null>(null)
  const compactionSnapshotRef = useRef<{ items: ConversationCompaction[]; complete: boolean } | null>(null)
  // Coding conversations: the snapshot's coding section, dialogs, rail notices and the inspector.
  const [codingSnapshot, setCodingSnapshot] = useState<{ conversationId: string; value: CodingSnapshot } | null>(null)
  // The snapshot's subagent list, and the child whose transcript replaces the conversation's (Main when null).
  // A new object with every parent snapshot (also without a team list): the Team messages view rereads on it.
  const [subagentSnapshot, setSubagentSnapshot] = useState<{ conversationId: string; value: ListedSubagents | null } | null>(null)
  // The conversation whose Team messages view is open under the composer (TeamMessages.tsx); it stays open while the team has no listed member.
  const [teamViewConversationId, setTeamViewConversationId] = useState<string | null>(null)
  // The sections a conversation left keeps beside its rows.
  const shownSectionsRef = useRef<Omit<KnownSections, 'compactions'>>({ maintenanceFailures, taskLedger, goal, codingSnapshot, subagentSnapshot })
  useLayoutEffect(() => { shownSectionsRef.current = { maintenanceFailures, taskLedger, goal, codingSnapshot, subagentSnapshot } },
    [maintenanceFailures, taskLedger, goal, codingSnapshot, subagentSnapshot])
  // The listed or looked-up child when known; a navigation to a child knows only its conversation.
  const [viewedSubagent, setViewedSubagent] = useState<{ parentConversationId: string; conversationId: string; subagent: Subagent | null } | null>(null)
  const [chatDialog, setChatDialog] = useState<ChatDialog | null>(null)
  // Leaving Chat unmounts these forms after the shell's discard check. Returning
  // must not resurrect an empty form or let an earlier save close a new one.
  if (!active && chatDialog) setChatDialog(null)
  const closeChatDialog = () => setChatDialog(current => current === chatDialog ? null : current)
  const [codingNotice, setCodingNotice] = useState<{ tone: 'success' | 'warning'; text: string; details: string[] } | null>(null)
  const [codingInspector, setCodingInspector] = useState<{ open: boolean; tab: CodingInspectorTab }>(() => ({
    open: typeof window.matchMedia === 'function' && window.matchMedia('(min-width: 1101px)').matches, tab: 'changes' }))

  const selectedConversation =
    conversations.find((conversation) => conversation.id === selectedConversationId) ?? null
  // The open conversation decides whether the page shows the coding controls.
  const codingOpen = Boolean(selectedConversation?.projectId)
  // The transcript's agent is the conversation's own: across an agent switch the old
  // transcript is still rendered once before the conversation state resets.
  const selectedChannelConversation = selectedConversation ? channelConversations.get(selectedConversation.id) ?? null : null
  const conversationAgent = selectedConversation ? agents.find((agent) => agent.id === selectedConversation.agentId) ?? null : null
  const conversationAgentName = conversationAgent?.name ?? null
  const selectedConversationModel = selectedConversation && conversationModelCatalog?.providerId === selectedConversation.providerId
    ? conversationModelCatalog.models.find((model) => model.id === selectedConversation.selectedModel) ?? null
    : null
  const selectedReasoningEfforts = selectedConversationModel?.supportedReasoningEfforts ?? null
  // The phone sheet that holds the selection controls: opening moves focus into it, closing returns it to the button.
  const [conversationSettingsOpen, setConversationSettingsOpen] = useState(false)
  const conversationSettingsRef = useRef<HTMLDivElement>(null)
  const conversationSettingsToggleRef = useRef<HTMLButtonElement>(null)
  const closeConversationSettings = () => {
    setConversationSettingsOpen(false)
    conversationSettingsToggleRef.current?.focus()
  }
  useEffect(() => {
    const panel = conversationSettingsRef.current
    if (!conversationSettingsOpen || !panel) return
    const first = panel.querySelector<HTMLElement>('select:not(:disabled)') ?? panel.querySelector('button')
    first?.focus()
  }, [conversationSettingsOpen])
  useEffect(() => setConversationSettingsOpen(false), [selectedConversationId])
  // Why the Thinking menu offers nothing, said in the menu and its tooltip.
  const thinkingUnavailableLabel = conversationModelCatalogLoading ? 'Loading…'
    : !selectedConversationModel ? 'Unavailable (model not in the catalog)' : 'Provider default (no levels reported)'
  const thinkingUnavailableReason = conversationModelCatalogLoading ? 'The model catalog is loading.'
    : !selectedConversationModel ? 'The saved model is not in the provider’s catalog, so its thinking levels are unknown. Choose a listed model.'
      : null
  const selectedReasoningEffort = canonicalReasoningEffort(
    selectedConversationModel, selectedConversation?.reasoningEffort ?? null)
  const visibleExecJobs = execJobsConversationId === selectedConversationId
    ? execJobs
    : EMPTY_EXEC_JOBS
  const selectedExecJob = visibleExecJobs.find((job) => job.id === selectedExecJobId) ?? null
  const selectedExecJobRevision = execJobDetailRevision(selectedExecJob)
  const shownJobNotice = useMemo(() => execJobNoticeForSelection(execJobNotice, selectedConversationId, selectedExecJobId, visibleExecJobs),
    [execJobNotice, selectedConversationId, selectedExecJobId, visibleExecJobs])
  const enabledProviders = providers.filter(provider => isEnabledChatProvider(provider, providerPlugins))
  const activeRun = runs.find((run) => run.status === 'queued' || run.status === 'running') ?? null
  const pendingCompaction = compactions.find((compaction) => compaction.status === 'pending') ?? null
  const successfulCompactions = useMemo(() => compactions.filter((item) => item.status === 'succeeded'), [compactions])
  const latestRun = runs.at(-1) ?? null
  const timerRun = activeRun ?? latestRun
  const latestFailedCompaction = findLatestFailedCompaction(compactions, activeRun?.id ?? null, latestRun?.id ?? null)
  // A run paused for its provider keeps showing the reply received before the disconnect (liveOrKeptPartial).
  const pausedRun = activeRun?.providerWait ? activeRun : null
  const waitingSteering = useMemo(() => waitingMessages(listedPendingSteering, pendingSteering, activeRun?.id ?? null),
    [activeRun?.id, listedPendingSteering, pendingSteering])
  const visiblePartialAssistant = liveOrKeptPartial(partialAssistant, visiblePartialText(partialAssistant, messages, runs),
    pausedRun?.id ?? null, pausedRun?.providerWait?.partialContent ?? null)
  const reasoningRunMessages = useMemo(
    () => reasoningMessages.map((message) => ({
      role: 'assistant' as const,
      runId: message.runId,
    })),
    [reasoningMessages],
  )
  const visiblePartialReasoning = liveOrKeptPartial(partialReasoning, visiblePartialText(
    partialReasoning, reasoningRunMessages, runs), pausedRun?.id ?? null, pausedRun?.providerWait?.partialReasoning ?? null)
  const visibleToolCallStarts = useMemo(
    () => reconcileToolCallStarts(toolCallStarts, toolExecutions, runs),
    [runs, toolCallStarts, toolExecutions],
  )
  const visibleProviderProgress = providerProgress?.runId === activeRun?.id
    ? providerProgress
    : null
  const toolsRunning = !activeRun ? 0 : toolExecutions.filter((tool) =>
    tool.runId === activeRun.id && (tool.status === 'pending' || tool.status === 'running')).length
  // What this tab still holds itself (composerQueue.ts): sent from here, and kept across a reload.
  const localQueuedTurns = selectedConversationId
    ? queuedTurnsByConversation[selectedConversationId] ?? EMPTY_QUEUED_TURNS
    : EMPTY_QUEUED_TURNS
  const serverQueuedTurns = selectedConversationId !== null && serverQueue.conversationId === selectedConversationId
    ? serverQueue.entries : EMPTY_SERVER_QUEUE.entries
  // Why the server is not sending them although nothing is working (a run stopped before them).
  const queueHold = serverQueuedTurns.length > 0 && !activeRun ? serverQueue.hold : null
  // What an idle conversation offers (edit and resend, Clear, Compact) waits while messages are about to be sent. A
  // held queue is not about to be sent: nothing works, and the server sends it only after the person's next
  // turn. Those actions then work as on any idle conversation: Clear and Compact leave the held messages as
  // they are, and an edited message is that next turn, which they follow.
  const queueBlocksIdleActions = localQueuedTurns.length > 0 || (serverQueuedTurns.length > 0 && queueHold === null)
  // Bind Update to the original snapshot, even if the same entry is edited
  // elsewhere. A reload or navigation may precede the first live queue read.
  const editedQueuedTurn = editingQueuedTurn?.conversationId === selectedConversationId ? editingQueuedTurn.original : null
  const editingServerEntryId = editedQueuedTurn?.serverEntryId
  const editingEntry = editingServerEntryId ? serverQueuedTurns.find(entry => entry.id === editingServerEntryId) : null
  const queuedEditBusy = editingServerEntryId ? serverQueueBusy.get(editingServerEntryId) ?? null : null
  const queuedEditProblem = !editingServerEntryId || queuedEditBusy ? null
    : serverQueue.conversationId !== selectedConversationId ? { message: 'Waiting for the current queue…' }
    : !editingEntry ? { message: QUEUE_ENTRY_GONE }
    : editingEntry.queueVersion !== editedQueuedTurn?.queueVersion || editingEntry.requestId !== editedQueuedTurn.id
      ? { message: 'This message changed elsewhere. Your edit is still here.', latest: editingEntry }
    : rejectedEdit === editingQueuedTurn ? { message: 'This message changed elsewhere. Waiting for the latest version…' } : null
  // The composer's list: the server's entries, then this tab's.
  const queuedTurns = useMemo(
    () => composeQueueList(serverQueuedTurns, localQueuedTurns, editingServerEntryId ?? null, serverQueueBusy),
    [serverQueuedTurns, localQueuedTurns, editingServerEntryId, serverQueueBusy])
  // The message on its way as the next turn stands in the transcript instead.
  const sentTurn = sendingTurn(sending, localQueuedTurns)
  const shownSentTurn = sending && sentTurn && !hasArrived(sentTurn, sending, messages) ? sentTurn : null
  const listedQueuedTurns = useMemo(() => sentTurn ? queuedTurns.filter((turn) => turn.id !== sentTurn.id) : queuedTurns, [queuedTurns, sentTurn])
  if (selectedConversationId && liveConversationId !== selectedConversationId && (active || localQueuedTurns.length > 0))
    setLiveConversationId(selectedConversationId)
  const conversationLoadEnabled = selectedConversationId !== null && liveConversationId === selectedConversationId
  const conversationObserved = selectedConversationId !== null && settledConversationId === selectedConversationId
  const currentExecutionScopes = executionScopes?.conversationId === selectedConversationId ? executionScopes : null
  const currentExecutionScopeRead = executionScopeRead?.conversationId === selectedConversationId ? executionScopeRead : null
  const attachmentScope = JSON.stringify([selectedAgentId, selectedConversationId])
  const visibleStagedAttachments = stagedOwnerRef.current === attachmentScope ? stagedAttachments : EMPTY_ATTACHMENTS
  // The session summary already counts text, staged skills, message edits and the queue.
  useSessionDraft('Chat', () => selectedConversation !== null && editConversationTitle !== selectedConversation.title)
  const stagedSkills = (selectedConversationId ? stagedSkillsByConversation[selectedConversationId] : undefined) ?? EMPTY_SKILLS
  const setStagedSkills = (conversationId: string, skills: SkillChip[]) =>
    controls.setComposerSkills((current) => {
      const { [conversationId]: _replaced, ...rest } = current
      return skills.length > 0 ? { ...rest, [conversationId]: skills } : rest
    })
  /** The skills of an edit that ended go; those staged before it come back. */
  const restoreSkillsAfterEdit = (conversationId: string) => {
    setEditSkillNote(null)
    setStagedSkills(conversationId, editingTurn?.conversationId === conversationId ? editingTurn.previousSkills ?? [] : [])
  }
  const selectedCoding = codingSnapshot !== null && codingSnapshot.conversationId === selectedConversationId ? codingSnapshot.value : null
  const currentSubagentSnapshot = subagentSnapshot !== null && subagentSnapshot.conversationId === selectedConversationId ? subagentSnapshot : null
  // The Team messages view rereads its newest page when the team's messages changed. A snapshot without a listed team
  // (every member retired) carries no version, so each such snapshot rereads, as the view cannot tell what changed.
  const teamMessagesRefreshKey = currentSubagentSnapshot?.value?.teamMessagesVersion ?? currentSubagentSnapshot
  const listedSubagents = currentSubagentSnapshot?.value ?? null
  const teamViewOpen = teamViewConversationId !== null && teamViewConversationId === selectedConversationId
  // A shown child keeps its last listed state after the list drops it (the parent's next turn started); one opened
  // by a navigation or a transcript link may never have been listed, so its title falls back to its conversation's.
  const shownSubagent = useMemo(() => {
    if (viewedSubagent === null || viewedSubagent.parentConversationId !== selectedConversationId) return null
    const details = listedSubagents?.items.find(item => item.conversationId === viewedSubagent.conversationId) ?? viewedSubagent.subagent
    const conversation = conversations.find(item => item.id === viewedSubagent.conversationId)
    return { conversationId: viewedSubagent.conversationId, status: details?.status ?? null, error: details?.error ?? null,
      branch: details?.branch ?? null, waiting: details ?? 'unknown' as const,
      name: details?.handle ?? null, title: details?.title ?? (conversation ? subagentConversationTitle(conversation.title) : 'Subagent') }
  }, [conversations, listedSubagents, selectedConversationId, viewedSubagent])
  // A shown child reads its own record (SubagentTranscript).
  const contextInjections = useContextInjections(selectedConversationId, showInjections && active && shownSubagent === null,
    `${messages.length}:${toolExecutions.length}:${runs.length}:${activeRun?.id ?? ''}`, activeRun !== null)
  const inspection = selectedCoding && codingInspector.open && (codingInspector.tab === 'terminal' || codingInspector.tab === 'runtime')
    ? `${selectedConversationId}:${codingInspector.tab}` : null
  // Whether this installation can create branches is asked only by someone who has a project or starts one.
  const execution = useCodingExecution(active && (codingOpen || chatDialog?.kind === 'create-project'
    || codingProjects.projects?.status === 'loaded' && codingProjects.projects.value.length > 0), inspection)
  const codingProject = selectedCoding && codingProjects.projects?.status === 'loaded'
    ? codingProjects.projects.value.find(project => project.id === selectedCoding.projectId) ?? null : null
  const codingUpstream = selectedCoding ? codingProjects.upstreams[selectedCoding.projectId] : undefined
  const selectedCodingProjectId = selectedCoding?.projectId ?? null
  // A remote project's share (docs/remote-storage.md): read once when its conversation is shown, then
  // kept current by refusals and the hook's bounded polling while it is not online.
  const codingStorageRemote = codingProject !== null && codingProject.storageKind !== 'local'
  const codingStorage = selectedCodingProjectId && codingStorageRemote ? codingProjects.storage[selectedCodingProjectId] ?? null : null
  // Tree reads (diffs, files, the branch state) wait until the project is listed and, on a share, until its state was read.
  const codingProjectsStatus = codingProjects.projects?.status ?? 'loading'
  const codingTreeWait = selectedCoding
    ? treeWait(codingProjectsStatus === 'loaded' ? codingStorageRemote : codingProjectsStatus === 'failed' ? false : null, codingStorage)
      ?? (preparesFiles(selectedCoding) ? 'files' : null)
    : null
  const { checkStorage, reportStorageFailure } = codingProjects
  const reportCodingStorage = useStableCallback((failure: unknown) =>
    selectedCodingProjectId !== null && reportStorageFailure(selectedCodingProjectId, failure))
  const checkCodingStorage = useStableCallback(() => { if (selectedCodingProjectId) void checkStorage(selectedCodingProjectId, true) })
  // A git view error of a remote project may be its share: read the storage, at most once per poll interval.
  const codingStorageSuspected = useRef(0)
  const suspectCodingStorage = useStableCallback(() => {
    if (!selectedCodingProjectId || !codingStorageRemote || codingStorage?.state === 'offline'
      || Date.now() - codingStorageSuspected.current < STORAGE_RECOVERY_POLL_MS) return
    codingStorageSuspected.current = Date.now()
    void checkStorage(selectedCodingProjectId)
  })
  const codingSession = useCodingConversation({
    conversationId: selectedCoding ? selectedConversationId : null,
    agentId: selectedConversation?.agentId ?? null,
    snapshot: selectedCoding,
    runActive: activeRun !== null,
    upstream: codingUpstream?.status === 'loaded' ? codingUpstream.value : null,
    storageRecoveries: codingStorage?.recoveries ?? 0,
    storage: { report: reportCodingStorage, suspect: suspectCodingStorage },
    treeReadable: codingTreeWait === null,
  })
  const { readUpstream: readCodingUpstream } = codingProjects
  const codingUpstreamKnown = codingUpstream !== undefined
  useEffect(() => {
    if (selectedCodingProjectId && !codingUpstreamKnown) readCodingUpstream(selectedCodingProjectId)
  }, [codingUpstreamKnown, readCodingUpstream, selectedCodingProjectId])
  const codingStorageKnown = codingStorage !== null
  useEffect(() => {
    if (selectedCodingProjectId && codingStorageRemote && !codingStorageKnown) void checkStorage(selectedCodingProjectId)
  }, [checkStorage, codingStorageKnown, codingStorageRemote, selectedCodingProjectId])

  useLayoutEffect(() => {
    attachmentScopeEpochRef.current++
    closeStagedReview()
    const batch = pendingAttachmentBatchRef.current
    if (stagedChoiceRef.current.scope !== attachmentScope) {
      const matching = batch?.agentId === selectedAgentId && batch.conversationId === selectedConversationId
      stagedChoiceRef.current = { scope: attachmentScope, edited: Boolean(matching), ids: matching ? [...batch.selectedIds] : [] }
    }
    if (batch && (batch.agentId !== selectedAgentId || batch.conversationId !== selectedConversationId)) {
      batch.paused = true
      attachmentUploadRef.current?.controller.abort()
      setUploadingAttachments(false)
      publishAttachmentBatch(batch)
    }
  }, [selectedAgentId, selectedConversationId])

  useEffect(() => {
    const batch = pendingAttachmentBatchRef.current
    if (!loadingAgents && batch && !agents.some(agent => agent.id === batch.agentId))
      discardAttachmentBatch()
  }, [agents, loadingAgents])

  useEffect(() => {
    const batch = pendingAttachmentBatchRef.current
    if (batch && !batch.started && !batch.paused && conversationObserved
        && batch.agentId === selectedAgentId && batch.conversationId === selectedConversationId)
      void runAttachmentBatch(batch)
  }, [conversationObserved, selectedAgentId, selectedConversationId, editingQueuedTurn])

  useEffect(() => () => discardAttachmentBatch(), [])
  const presentedQuestionIds = useMemo(
    () => projectedQuestionExecutionIds(toolExecutions, runs),
    [runs, toolExecutions],
  )
  // The selected conversation's open questions come from its own point read, even when they are
  // outside the visible attention page; a page answering another selection proves nothing.
  const selectedAttention = attention.page?.selected
  const pendingQuestionKey = selectedAttention?.conversationId === selectedConversationId
    ? selectedAttention?.pendingQuestions.map((question) => question.executionId).join(',') ?? '' : ''
  const pendingQuestionIds = useMemo(() => pendingQuestionKey === '' ? [] : pendingQuestionKey.split(','), [pendingQuestionKey])
  // An open question whose run is outside the loaded history window: the exact receipts are read. Only once the
  // history has loaded: before that every question is outside it.
  const pendingQuestionsInHistory = pendingQuestionIds.every((id) => toolExecutions.some((tool) => tool.id === id))
  const [questionReceipts, setQuestionReceipts] = useState<{
    conversationId: string, key: string, tools: ToolExecution[], error: string | null
  } | null>(null)
  const [questionReceiptReload, setQuestionReceiptReload] = useState(0)
  useEffect(() => {
    if (!selectedConversationId || !conversationObserved || pendingQuestionsInHistory) return
    const conversationId = selectedConversationId
    const key = pendingQuestionKey
    const controller = new AbortController()
    api<unknown>(`/api/conversations/${encodeURIComponent(conversationId)}/pending-question`, { signal: controller.signal })
      .then((value) => setQuestionReceipts({
        conversationId, key, tools: decodePendingQuestionReceipts(value, conversationId), error: null,
      }))
      .catch((error: unknown) => {
        if (!controller.signal.aborted) setQuestionReceipts({
          conversationId, key, tools: [],
          error: error instanceof Error ? error.message : 'They could not be loaded.',
        })
      })
    return () => controller.abort()
  }, [selectedConversationId, conversationObserved, pendingQuestionKey, pendingQuestionsInHistory, questionReceiptReload])
  const currentQuestionReceipts = questionReceipts?.conversationId === selectedConversationId ? questionReceipts : null
  const questionReceiptError = !pendingQuestionsInHistory && currentQuestionReceipts?.key === pendingQuestionKey ? currentQuestionReceipts.error : null
  // Answered or dismissed here a moment ago: the open questions are read again after the notification round trip, and
  // until then would offer the same card for a second answer, which the server refuses as stale.
  const [answeredQuestionIds, setAnsweredQuestionIds] = useState<ReadonlySet<string>>(() => new Set())
  // A call whose row the history just let go stays as it was shown until its receipt is read: its form keeps the focus.
  const shownQuestionsRef = useRef<readonly ToolExecution[]>([])
  const unansweredIds = useMemo(() => pendingQuestionIds.filter((id) => !answeredQuestionIds.has(id)), [answeredQuestionIds, pendingQuestionIds])
  const openQuestions = useMemo(
    () => openQuestionTools(unansweredIds, toolExecutions, [...currentQuestionReceipts?.tools ?? [], ...shownQuestionsRef.current]),
    [currentQuestionReceipts, toolExecutions, unansweredIds],
  )
  useEffect(() => { shownQuestionsRef.current = openQuestions }, [openQuestions])
  const openQuestionIds = useMemo(() => new Set(openQuestions.map((tool) => tool.id)), [openQuestions])
  // Answers this tab still holds: on their way, or waiting for work that nothing can be handed to.
  const queuedQuestionIds = useMemo(() => new Set(localQueuedTurns.flatMap((turn) =>
    turn.answerToQuestionId ? [turn.answerToQuestionId] : [])), [localQueuedTurns])
  const failedAnswerIds = useMemo(() => new Set(localQueuedTurns.flatMap((turn) =>
    turn.answerToQuestionId && (turn.phase === 'failed' || turn.phase === 'editing') ? [turn.answerToQuestionId] : [])), [localQueuedTurns])
  // Harness hands messages to a run between its steps, except where the provider runs its own tools.
  const activeProviderType = activeRun ? providers.find((provider) => provider.id === activeRun.providerId)?.type : undefined
  const stepwiseRun = activeProviderType !== 'claude-code' && activeProviderType !== 'codex'
  // With another question open, even the newest one's answer names its question.
  const directQuestionId = !activeRun && unansweredIds.length === 1 && openQuestions.find((tool) => tool.runId === latestRun?.id)?.id || null
  const terminalMessageIds = useMemo(
    () => questionTerminalMessageIds(toolExecutions, presentedQuestionIds, messages),
    [messages, presentedQuestionIds, toolExecutions],
  )
  const { questionByTerminalMessageId, deferredQuestionIds } = useMemo(
    () => questionCards(toolExecutions, terminalMessageIds), [terminalMessageIds, toolExecutions])
  const editedTurn = editingTurn?.conversationId === selectedConversationId ? editingTurn : null
  // Provider, model, thinking and MCP choices apply to the next run, so they wait while messages are about to
  // be sent; a held queue (queueBlocksIdleActions) follows the person's next turn, which then uses the new choice.
  const selectionBusy = Boolean(activeRun) || queueBlocksIdleActions
  const switchingToBuild = codingSession.modeSwitch.status === 'pending' && codingSession.modeSwitch.target === 'build'
  // The pickers' tooltips say why they are locked.
  const lockedHint = selectionBusy ? `\n${conversationSelectionLockedNote}` : ''
  const conversationSelectionLocked = switchingProvider || selectionBusy || switchingToBuild || sendingTurnEdit
    || clearingContext || manualCompacting || Boolean(pendingCompaction) || Boolean(commandNotice?.pending)
  // A turn keeps the node it started with, so the node can be changed while one runs.
  const conversationNodeLocked = switchingProvider || switchingToBuild || sendingTurnEdit
  const conversationNode = useConversationNode({
    conversationId: shownSubagent?.conversationId ?? selectedConversation?.id ?? null, active, working: activeRun !== null,
    locked: conversationNodeLocked,
  })
  const conversationSubagents = useConversationSubagentNumber(selectedConversation?.id ?? null)
  const mediaLimits = useMemo(() => composerMediaLimits(conversationModelCatalog?.providerId === selectedConversation?.providerId ? conversationModelCatalog : null),
    [conversationModelCatalog, selectedConversation?.providerId])
  const mediaLimitsRef = useRef<ComposerMediaLimits>(mediaLimits)
  mediaLimitsRef.current = mediaLimits
  const attachmentNotices = useMemo(() => visibleStagedAttachments.flatMap((attachment) => {
    const notice = stagedMediaNotice(attachment, selectedConversationModel, mediaLimits)
    return notice ? [notice] : []
  }), [visibleStagedAttachments, selectedConversationModel, mediaLimits])
  const messageContent = composerDraft(composerDrafts, selectedConversationId)
  const contextSource = useMemo(
    () => captureContextEstimateSource({
      agent: selectedAgent, conversation: selectedConversation,
      provider: providers.find((provider) => provider.id === selectedConversation?.providerId) ?? null,
      settings: contextSettings, messages, tools: toolExecutions, runs, compactions,
      acknowledgedControlRevision: contextControlRevision,
    }),
    [selectedAgent, selectedConversation, providers, contextSettings, messages, toolExecutions, runs, compactions, contextControlRevision],
  )
  const contextResumeRunId = selectedConversationId ? resumeRuns[selectedConversationId] || undefined : undefined
  const normalizedCandidateMessage = normalizeCandidateMessage(messageContent)
  const contextEstimateIsCurrent = contextEstimateSubjectMatches(
    contextEstimateIdentity,
    selectedConversationId,
    normalizedCandidateMessage,
    contextSource,
    contextResumeRunId,
  )
  const contextEstimateDurableIsCurrent = contextEstimateDurableSubjectMatches(
    contextEstimateIdentity,
    selectedConversationId,
    contextSource,
    contextResumeRunId,
  )
  const exactEstimateReadyForCurrentDraft = queuedTurns.length === 0 && contextEstimateIsCurrent
  const messageLabel = candidateMessageLabel(
    normalizedCandidateMessage !== null,
    exactEstimateReadyForCurrentDraft,
    contextEstimate,
    editedQueuedTurn ? 'Edit queued message' : editedTurn ? 'Edit sent message' : 'New user message',
  )
  // The subagents that work, also while the main agent is stopped: only Stop all reaches them.
  const workingSubagents = listedSubagents?.items.filter(isWorkingSubagent).length ?? 0
  const mainStopped = listedSubagents?.mainStopped === true
  const conciseLatestRunStatus = !activeRun && mainStopped && workingSubagents > 0 ? stillWorkingText(workingSubagents) : latestRun
    ? conciseTerminalRunStatus(latestRun.status, latestRun.error)
    : null
  const failedQueuedTurn = localQueuedTurns[0]?.phase === 'failed' ? localQueuedTurns[0] : null
  const contextStatus = composerContextStatus(
    contextEstimate,
    contextEstimateDurableIsCurrent,
    contextEstimateStatusIdentity
      && contextEstimateStatusIdentity.conversationId === selectedConversationId
      && contextEstimateSourcesEqual(contextEstimateStatusIdentity.source, contextSource)
      && contextEstimateStatusIdentity.resumeRunId === contextResumeRunId
      ? contextEstimateStatus
      : 'pending',
    listedQueuedTurns.length,
    failedQueuedTurn?.error ?? null,
    pausedRun ? 'Paused for the provider' : activeRun?.status === 'queued' ? 'Waiting to start' : activeRun ? 'Working'
      : pendingCompaction || manualCompacting ? 'Compacting' : sentTurn ? 'Sending' : null,
    contextEstimateError,
  )
  const selectedAgentMutating = selectedAgent ? agentMutations.has(selectedAgent.id) : false
  // With several agents the dialog says when the chosen one is being changed.
  const creationBlocked = creatingConversation || agents.length === 1 && agentMutations.has(agents[0]!.id)
  // Nothing at all is listed: every page of chats is loaded and empty, and no project exists.
  const noConversations = shownChats.length === 0 && directoryView.reachesBackTo === null
    && !(codingProjects.projects?.status === 'loaded' && codingProjects.projects.value.length > 0)
  const selectedConversationMutating = selectedConversation
    ? conversationMutations.has(selectedConversation.id)
    : false
  const conversationDeletionAllowed = canDeleteConversation({
    selectedAgentId,
    selectedConversationId,
    activeRun: Boolean(activeRun),
    conversationMutationInFlight: selectedConversationMutating,
    agentMutationInFlight: selectedAgentMutating,
    deletionInProgress: deletingConversationId === selectedConversationId,
    localQueuedTurnCount: queuedTurns.length,
    serverQueuedTurnCount: serverQueuedTurns.length,
  })
  const selectedConversationUnsentWork = selectedConversationId
    ? summarizeConversationUnsentWork(composerSession, selectedConversationId, pendingUploadView)
    : null
  const conversationDeletionLabel = selectedConversation ? `Delete conversation ${selectedConversation.title}` : undefined
  // A changed queue or a new run changes what this button would discard.
  // Retire only the confirmation, leaving the title field and its draft alone.
  const deletionKey = useMemo(() => JSON.stringify([selectedConversationId, activeRun?.id, serverQueuedTurns.map(turn => turn.queueVersion)]),
    [selectedConversationId, activeRun?.id, serverQueuedTurns])
  // Read when arming: the local unsent work changes with every keystroke, and the rail must not.
  const conversationDeletionMessage = useStableCallback(() => selectedConversation
    ? `Delete conversation ${selectedConversation.title}? This cannot be undone.${conversationQueueDeletionNote(serverQueuedTurns.length, Boolean(activeRun))}${
        selectedConversationUnsentWork?.conversationCount
          ? ` Local unsent work will also be deleted: ${describeLocalUnsentWork(selectedConversationUnsentWork)}`
          : ''
      }`
    : '')

  useEffect(() => {
    if (!editingQueuedTurn) return
    if (editingQueuedTurn.original.serverEntryId) return
    const current = queuedTurnsByConversation[editingQueuedTurn.conversationId]
      ?.find((turn) => turn.id === editingQueuedTurn.original.id)
    if (!current || current.phase !== 'editing') setEditingQueuedTurn(null)
  }, [editingQueuedTurn, queuedTurnsByConversation, setEditingQueuedTurn])

  const transcriptKey = `${selectedConversationId ?? 'none'}:${conversationReload}`
  const transcriptRows = useMemo(() => prepareTranscript(
    messages, toolExecutions, reasoningMessages, runs.filter(hasRunDiagnostic), successfulCompactions, !hasOlderHistory,
  ), [messages, toolExecutions, reasoningMessages, runs, successfulCompactions, hasOlderHistory])
  // While the reader follows the newest rows, older windows are let go again (historyWindow.ts), so a repair reads about
  // one window however long the conversation stays open. An open question whose run is let go is read by its receipt.
  const [shownRows, showNewestRowsFirst] = useNewestRowsFirst(transcriptRows, transcriptKey, active)
  const releaseCheckedRef = useRef<{ held: typeof conversationRowsRef.current; floor: HistoryFloor | undefined } | null>(null)
  const releaseOlderHistory = () => {
    // History read back for a found message is not let go before that message is shown.
    if (foundMessageRef.current?.conversationId === selectedConversationId) return
    const held = conversationRowsRef.current
    if (releaseCheckedRef.current?.held === held && releaseCheckedRef.current.floor === historyFloorRef.current) return
    releaseCheckedRef.current = { held, floor: historyFloorRef.current }
    const floor = releasedHistoryFloor(historyFloorRef.current, held)
    if (!floor) return
    const keep = historyRelease(floor, held.runs)
    historyFloorRef.current = floor
    setHasOlderHistory(true)
    setMessages((current) => current.filter(keep.message))
    setReasoningMessages((current) => current.filter(keep.ofRun))
    setRuns((current) => current.filter(keep.run))
    setToolExecutions((current) => current.filter(keep.ofRun))
  }
  // Channel chatter covers the transcript's loaded range: from its first row while older history exists, else all of it.
  const chatterOffered = selectedConversation?.channelChatter === true && shownSubagent === null
  const chatterFloor = hasOlderHistory && transcriptRows[0] ? transcriptRowTime(transcriptRows[0]) : null
  const chatterReady = active && chatterOffered && showChatter && !loadingMessages && settledConversationId === selectedConversationId
  const chatterSource = useMemo(() => chatterReady && selectedConversationId
    ? { conversationId: selectedConversationId, floor: chatterFloor, signals: chatterSignals } : null,
  [chatterFloor, chatterReady, chatterSignals, selectedConversationId])
  const chatHistory = useChatHistory(
    shownRows, transcriptKey,
    hasOlderHistory,
    async (signal) => {
      if (!olderHistoryRef.current) throw new Error('Older history is no longer available. Reload the conversation.')
      await olderHistoryRef.current(signal)
    },
    releaseOlderHistory,
  )
  // The transcript leaves the page with this view. One that followed its newest rows comes back the way it opened; a
  // reader further up gets every row back at once, which finds the place again.
  useLayoutEffect(() => { if (!active && chatHistory.following) showNewestRowsFirst() }, [active])
  // A search hit opens its conversation at the message. The rail asks (openMessageHit); once the conversation is the
  // shown one and has been read, the message is shown if the held window has it. Otherwise the history from the hit's
  // run up to the held window is read first (one read: a hit can be far older than the newest window). A hit whose
  // message is gone by then (deleted, or hidden by a rewind since the search) says so and leaves the view at the
  // newest messages. A request that never reaches its conversation (the leave question was answered Keep editing)
  // lapses, so opening that conversation later by hand opens it at the bottom as usual.
  const openMessageHit = useStableCallback((hit: Pick<MessageSearchHit, 'conversationId' | 'messageId' | 'runId'>) => {
    foundMessageRef.current = { conversationId: hit.conversationId, messageId: hit.messageId, runId: hit.runId, requestedAt: Date.now(), phase: 'waiting' }
    setFoundMessageNotice(null)
    setViewedSubagent(null)
    setFoundMessageRequests((count) => count + 1)
    if (hit.conversationId !== selectedConversationId) openConversation(hit.conversationId)
  })
  // The Task Ledger's "Show message" knows no run: what is not loaded is looked for from the newest history back.
  const showLedgerMessage = useStableCallback((messageId: string) => {
    if (selectedConversationId) openMessageHit({ conversationId: selectedConversationId, messageId, runId: null })
  })
  useEffect(() => {
    const target = foundMessageRef.current
    if (!target) return
    if (target.conversationId !== selectedConversationId) {
      if (Date.now() - target.requestedAt > 10_000) foundMessageRef.current = null
      setFoundMessageNotice(null)
      return
    }
    if (loadingMessages || settledConversationId !== selectedConversationId || shownRows !== transcriptRows || target.phase === 'extending') return
    if (chatHistory.reveal(`message:${target.messageId}`)) { foundMessageRef.current = null; setFoundMessageNotice(null); return }
    const extend = olderHistoryRef.current
    // Its history could not be read (the page says so): the message is shown once a reload or the live state has it.
    const floor = historyFloorRef.current
    if (floor === undefined || !extend) return
    const end = (text: string) => {
      foundMessageRef.current = null
      setFoundMessageNotice({ conversationId: target.conversationId, text })
    }
    const gone = 'The message found is no longer in this conversation.'
    const heldRun = runs.find((run) => run.id === target.runId)
    if (target.phase === 'extended' || floor === null || heldRun && historyHoldsRun(floor, heldRun)) { end(gone); return }
    const look = (phase: 'waiting' | 'extended') => {
      target.phase = phase
      setFoundMessageRequests((count) => count + 1)
    }
    target.phase = 'extending'
    // A message without a run has no position to read from: older windows are read until one holds it.
    if (target.runId === null) setFoundMessageNotice({ conversationId: target.conversationId, text: 'Looking for the message in older history…' })
    void extend(new AbortController().signal, target.runId ?? undefined).then((merged) => {
      if (foundMessageRef.current === target) look(merged && target.runId !== null ? 'extended' : 'waiting')
    }, (reason: unknown) => {
      if (foundMessageRef.current !== target) return
      // The conversation is read again (a reload) or was left: a new read answers.
      if (olderHistoryRef.current !== extend) look('waiting')
      else end(reason instanceof ApiError && reason.status === 404 ? gone
        : `The message found could not be loaded. ${reason instanceof Error ? reason.message : 'Search for it again.'}`)
    })
  }, [foundMessageRequests, selectedConversationId, loadingMessages, settledConversationId, shownRows, transcriptRows])
  const shownPendingCards = pendingCards !== null && pendingCards.conversationId === selectedConversationId && shownSubagent === null
    ? pendingCards : EMPTY_PENDING_CARDS
  const mcpHostedTools = useMemo(() => hostedToolExecutionIds(transcriptRows), [transcriptRows])
  // One commit places each card beside its tool call or at the end of the live tail.
  useLayoutEffect(() => {
    mcpLive.setElicitations(selectedConversationId, shownPendingCards.elicitations, mcpHostedTools)
    mcpLive.setDeviceConfirmations(selectedConversationId, shownPendingCards.deviceConfirmations, mcpHostedTools)
  }, [mcpHostedTools, mcpLive, selectedConversationId, shownPendingCards])
  const forceMessagesScrollToBottom = chatHistory.forceBottom

  const tryAcquireConversationMutation = (conversationId: string) => {
    const next = acquireRequest(conversationMutationsRef.current, conversationId)
    if (next === conversationMutationsRef.current) return false
    conversationMutationsRef.current = next
    setConversationMutations(next)
    return true
  }

  const releaseConversationMutation = (conversationId: string) => {
    const next = releaseRequest(conversationMutationsRef.current, conversationId)
    conversationMutationsRef.current = next
    setConversationMutations(next)
  }

  useEffect(() => {
    conversationSelectionVersionRef.current += 1
    conversationSelectionGenerationRef.current += 1
    conversationSelectionAbortRef.current?.abort()
    conversationSelectionAbortRef.current = null
    conversationSelectionRequestRef.current = null
    setSwitchingProvider(false)
    setConversationEditStatus(null)
    setConversationProviderError(null)
  }, [selectedAgentId, selectedConversationId])

  // The title editor follows the saved title (loaded, set automatically, or renamed in another tab, by a command or a
  // device) unless it holds an edit of the same conversation.
  const savedTitle = selectedConversation?.title ?? ''
  const titleEditorBaseRef = useRef<{ conversationId: string | null; title: string }>({ conversationId: null, title: '' })
  useEffect(() => {
    const base = titleEditorBaseRef.current
    titleEditorBaseRef.current = { conversationId: selectedConversationId, title: savedTitle }
    setEditConversationTitle((current) =>
      base.conversationId !== selectedConversationId || current === base.title ? savedTitle : current)
  }, [savedTitle, selectedConversationId])

  useEffect(() => {
    conversationCatalogAbortRef.current?.abort()
    conversationCatalogAbortRef.current = null
    conversationCatalogRequestRef.current = null
    setConversationModelCatalog(null)
    setConversationModelCatalogLoading(false)
    if (!selectedConversationId || !selectedConversation || !conversationLoadEnabled) return

    const request = {
      generation: ++conversationCatalogGenerationRef.current,
      conversationId: selectedConversationId,
      providerId: selectedConversation.providerId,
      model: selectedConversation.selectedModel,
    }
    const controller = new AbortController()
    conversationCatalogRequestRef.current = request
    conversationCatalogAbortRef.current = controller
    setConversationModelCatalogLoading(true)
    setConversationProviderError(null)
    void api<unknown>(`/api/providers/${encodeURIComponent(request.providerId)}/models?model=${encodeURIComponent(request.model)}`, { signal: controller.signal })
      .then((value) => {
        if (!providerSelectionRequestIsCurrent(
          request,
          conversationCatalogRequestRef.current,
          selectedConversationIdRef.current,
        )) return
        const catalog = decodeProviderModelCatalog(value)
        if (catalog.providerId !== request.providerId) {
          throw new Error('Provider model catalog returned for an unexpected provider.')
        }
        setConversationModelCatalog(catalog)
        if (catalog.availability === 'unavailable') {
          setConversationProviderError(catalog.error ?? 'Provider model catalog is unavailable.')
        } else if (catalog.models.length === 0) {
          setConversationProviderError('Provider returned no selectable models.')
        }
      })
      .catch((error) => {
        if (controller.signal.aborted || !providerSelectionRequestIsCurrent(
          request,
          conversationCatalogRequestRef.current,
          selectedConversationIdRef.current,
        )) return
        setConversationModelCatalog(null)
        setConversationProviderError(error instanceof Error ? error.message : 'Provider model catalog could not be loaded.')
      })
      .finally(() => {
        if (providerSelectionRequestIsCurrent(
          request,
          conversationCatalogRequestRef.current,
          selectedConversationIdRef.current,
        )) setConversationModelCatalogLoading(false)
      })

    return () => {
      controller.abort()
      if (conversationCatalogRequestRef.current?.generation === request.generation) {
        conversationCatalogRequestRef.current = null
      }
      if (conversationCatalogAbortRef.current === controller) conversationCatalogAbortRef.current = null
    }
  }, [selectedConversationId, selectedConversation?.providerId, selectedConversation?.selectedModel, conversationLoadEnabled, catalogRevision])

  /** Drops everything held of the shown conversation: before it is read (again), and at once when it is left or deleted. */
  function clearConversationState() {
    if (attachmentUploadRef.current) {
      attachmentUploadRef.current.batch.paused = true
      attachmentUploadRef.current.controller.abort()
    }
    setUploadingAttachments(false)
    setMessages([])
    setReasoningMessages([])
    setStagedAttachments([])
    setAttachmentError(null)
    setAttachmentAdmissionError(null)
    setRuns([])
    setToolExecutions([])
    setCompactions([])
    compactionSnapshotRef.current = null
    historyFloorRef.current = undefined
    setHasOlderHistory(false)
    olderHistoryRef.current = null
    // A reload observes the conversation again: until then its cleared rows prove nothing (a pending question's
    // receipt, execution contexts and staged uploads wait for them).
    setSettledConversationId(null)
    setMaintenanceFailures([])
    setTaskLedger(null)
    setGoal(null)
    setListedPendingSteering(null)
    setServerQueue(EMPTY_SERVER_QUEUE)
    setToolCallStarts([])
    liveToolCalls.clear()
    setProviderProgress(null)
    mcpLive.clearProgress()
    setPendingCards(null)
    setExecJobs([])
    setInteractiveSessions([])
    setExecJobsConversationId(null)
    setSelectedExecJobId(null)
    setExecJobDetail(null)
    setExecJobDetailLoading(false)
    setExecJobError(null)
    setExecJobNotice(null)
    execJobActionRef.current = null
    setCancellingExecJobId(null)
    execJobDetailRequestRef.current = null
    setPartialAssistant(null)
    setPartialReasoning(null)
    setReasoningContent(null)
    setToolOutput(null)
    setCompactionText(null)
    setCodingSnapshot(null)
    setSubagentSnapshot(null)
  }

  useEffect(() => {
    conversationReloadingRef.current = false
    clearConversationState()
    if (!selectedConversationId || !conversationLoadEnabled) return

    const conversationId = selectedConversationId
    // Seen before: its rows show at once, in the same commit, and the first read reconciles them like any held window.
    // What can be acted on (questions, approvals, jobs, the queue) and live output wait for the server.
    const known = knownConversations.find(conversationId)
    if (known) {
      historyFloorRef.current = known.floor
      setHasOlderHistory(known.floor !== null)
      conversationRowsRef.current = known
      setMessages(known.messages)
      setReasoningMessages(known.reasoningMessages)
      setRuns(known.runs)
      setToolExecutions(known.toolExecutions)
      setCompactions(known.compactions)
      setMaintenanceFailures(known.maintenanceFailures)
      setTaskLedger(known.taskLedger)
      setGoal(known.goal)
      setCodingSnapshot(known.codingSnapshot)
      setSubagentSnapshot(known.subagentSnapshot)
    }
    const lifecycle = ++conversationLifecycleRef.current
    let fatalLiveFailure = false
    const isCurrentLifecycle = () =>
      !fatalLiveFailure && conversationLifecycleRef.current === lifecycle &&
      selectedConversationIdRef.current === conversationId
    const controller = new AbortController()
    // Disposed with this lifecycle: a switch, reload or unmount aborts their reads.
    const reasoningContentLoader = createContentLoader({
      read: (ids, signal) => api<unknown>(reasoningContentPath(conversationId, ids), { signal }),
      decodeRow: decodeReasoningContentRow,
    })
    const toolOutputLoader = createContentLoader({
      read: (ids, signal) => api<unknown>(toolOutputPath(conversationId, ids), { signal }),
      decodeRow: decodeToolOutputRow,
    })
    const compactionTextLoader = createCompactionTextLoader(conversationId)
    const compactionReader = createCompactionReader(conversationId)
    setReasoningContent(reasoningContentLoader)
    setToolOutput(toolOutputLoader)
    setCompactionText(compactionTextLoader)
    let stopEvents = () => {}
    let receivedSnapshot = false
    let receivedConnectionSnapshot = false
    // Whether a history read began after the current connection opened (its baseline then precedes the read).
    let readSinceConnection = false
    // The conversation's last change before the current connection, and what the last history read covers (coversChange).
    let lastChangeBeforeConnection: string | null = null
    let readVersion: string | null = null
    let partialBaselineDuringRead = false
    let loadState = initialConversationLoad<ConversationState>()
    let reportedSetupFailure = false
    let invalidSnapshots = 0
    let invalidSnapshotRetry: number | null = null
    let latestSnapshot: ConversationState | null = null
    let historyReadInFlight = false
    let historyReadRequested = false
    // A complete snapshot that arrived during a repair read, checked against that read when it lands.
    let completeSnapshotDuringRead: ConversationState | null = null
    let loadedRest = false
    let firstHistoryRead = known === null
    // The first read may have begun at the press on the conversation, or with the page (earlyReads.ts).
    let request: typeof earlyReads.read = earlyReads.read
    let liveConnected = false
    const requestHistoryReconciliation = () => {
      if (!isCurrentLifecycle()) return
      if (historyReadInFlight) { historyReadRequested = true; return }
      void loadInitialState()
    }
    const stopForProtocolFailure = (reason: CompactionSnapshotProtocolError) => {
      fatalLiveFailure = true
      reportedSetupFailure = true
      liveConnected = false
      historyReadRequested = false
      if (invalidSnapshotRetry !== null) { window.clearTimeout(invalidSnapshotRetry); invalidSnapshotRetry = null }
      stopEvents()
      controller.abort()
      setLoadingMessages(false)
      setChannelError('conversation', reason.message, { conversationId })
    }
    const applySnapshot = (snapshot: ConversationState, membershipAuthoritative = true) => {
      // Validate receipt transitions before committing any fields from this
      // snapshot. A conflicting terminal result is a protocol failure, not a
      // React updater exception after partially applying the foreign response.
      const compactionsComplete = snapshot.coverage?.compactionsComplete ?? snapshot.compactions.filter(row => row.active).length < 50
      const checkedCompactions = reconcileCompactionSnapshot(compactionsRef.current, snapshot.compactions,
        membershipAuthoritative && compactionsComplete)
      // A buffered pre-read frame cannot restore older membership or payload.
      // Lifecycle progress is monotonic, while activity is an independent pointer.
      let nextCompactions = checkedCompactions
      if (!membershipAuthoritative) {
        const buffered = new Map(snapshot.compactions.map(row => [row.id, row]))
        nextCompactions = compactionsRef.current.map(row => {
          const incoming = buffered.get(row.id)
          if (!incoming) return row
          if (row.status !== 'pending' && incoming.status === 'pending')
            return { ...row, activeKnown: false }
          if (row.status === 'pending' && incoming.status !== 'pending')
            return { ...incoming, active: row.active, activeKnown: false }
          return row
        })
      }
      const membershipNeedsRead = membershipAuthoritative && snapshotNeedsHistoryReconciliation(conversationRowsRef.current, snapshot)
      // Applied before any read has set the window (the first read failed), the snapshot sets it: a read of the newest
      // window could otherwise leave out rows it holds, which that read would then remove though they still exist.
      if (historyFloorRef.current === undefined) {
        const floor = historyFloorOfSnapshot(snapshot)
        if (floor !== undefined) {
          historyFloorRef.current = floor
          setHasOlderHistory(floor !== null)
        }
      }
      // Only rows of the held window: every later read of it must still cover all it holds.
      const held = withinHistoryWindow(historyFloorRef.current ?? null, snapshot, conversationRowsRef.current.runs)
      setMessages((current) => mergeOrdered(current, held.messages))
      setReasoningMessages((current) => mergeReasoningMessages(current, held.reasoningMessages))
      setRuns((current) => reconcileRuns(current, held.runs))
      setToolExecutions((current) => withMovedCommandJobs(reconcileToolExecutions(current, held.toolExecutions), snapshot.execJobs))
      if (membershipAuthoritative) compactionSnapshotRef.current = { items: snapshot.compactions, complete: compactionsComplete }
      setCompactions(nextCompactions)
      setMaintenanceFailures(snapshot.maintenanceFailures ?? [])
      setTaskLedger(snapshot.ledger ?? null)
      conversationSubagents.observe({ conversationId, number: snapshot.subagentNumber ?? null })
      setGoal(snapshot.goal ?? null)
      setListedPendingSteering(snapshot.pendingSteering ?? null)
      setPendingSteering(null)
      setServerQueue((current) => current.conversationId === conversationId && current.hold === (snapshot.queueHold ?? null)
        && sameServerQueue(current.entries, snapshot.queuedTurns ?? [])
        ? current : { conversationId, entries: snapshot.queuedTurns ?? [], hold: snapshot.queueHold ?? null })
      setToolCallStarts((current) => settleToolCallStarts(
        current, snapshot.toolExecutions, snapshot.runs,
      ))
      setProviderProgress((current) => current && snapshot.runs.some((run) =>
        run.id === current.runId && (run.status === 'queued' || run.status === 'running'))
        ? current
        : null)
      setExecJobs((current) => reconcileExecJobs(current, snapshot.execJobs))
      setInteractiveSessions(snapshot.interactiveSessions)
      setExecJobsConversationId(conversationId)
      setCodingSnapshot(snapshot.coding ? { conversationId, value: decodeCodingSnapshot(snapshot.coding) } : null)
      setSubagentSnapshot({ conversationId, value: snapshot.subagents ?? null })
      setPendingCards(snapshot.mcpElicitations || snapshot.deviceConfirmations
        ? { conversationId, elicitations: snapshot.mcpElicitations ?? [], deviceConfirmations: snapshot.deviceConfirmations ?? [] } : null)
      mcpLive.retainProgress(snapshot.toolExecutions, snapshot.runs)
      setSettledConversationId(conversationId)
      if (membershipNeedsRead) requestHistoryReconciliation()
    }
    const setupFailureTimer = window.setTimeout(() => {
      if (!receivedSnapshot && isCurrentLifecycle()) {
        reportedSetupFailure = true
        setChannelError(
          'conversation',
          'Live updates are unavailable; reconnecting in the background.',
          { conversationId },
        )
      }
    }, 10_000)

    setLoadingMessages(true)
    setChannelError('conversation', null)

    const rejectLiveResponse = () => {
      if (invalidSnapshotRetry !== null) { window.clearTimeout(invalidSnapshotRetry); invalidSnapshotRetry = null }
      // Never apply it. Reconnect for a fresh snapshot with bounded backoff;
      // repeated consecutive invalid snapshots stop live updates visibly.
      window.clearTimeout(setupFailureTimer)
      stopEvents()
      if (!isCurrentLifecycle()) return
      reportedSetupFailure = true
      invalidSnapshots += 1
      if (invalidSnapshots > INVALID_SNAPSHOT_RECONNECTS) {
        setChannelError(
          'conversation',
          'Live updates returned invalid responses and were stopped. Reload the conversation to retry.',
          { conversationId },
        )
        return
      }
      setChannelError(
        'conversation',
        `Live updates returned an invalid response; reconnecting (attempt ${invalidSnapshots} of ${INVALID_SNAPSHOT_RECONNECTS}).`,
        { conversationId },
      )
      invalidSnapshotRetry = window.setTimeout(() => {
        invalidSnapshotRetry = null
        if (isCurrentLifecycle()) openEvents()
      }, INVALID_SNAPSHOT_BACKOFF_MS * 2 ** (invalidSnapshots - 1))
    }

    const consumeConversationState = (event: Event) => {
      let parsed: unknown
      try {
        parsed = JSON.parse((event as MessageEvent).data)
      } catch {
        parsed = null
      }
      if (!isConversationState(parsed, conversationId)) { rejectLiveResponse(); return }
      const snapshot = parsed as ConversationState

      if (!isCurrentLifecycle()) return

      receivedSnapshot = true
      // The first read checks a snapshot that arrives during it when it lands (the snapshot waits for it), and so does
      // a later read for a complete one. A partial connection baseline can miss older changes from before the
      // subscription. After it, a server advertising targeted invalidation explicitly signals uncovered changes.
      if (historyReadInFlight) {
        if (snapshot.coverage?.historyComplete === false) {
          if (snapshot.targetedHistoryInvalidation !== true) historyReadRequested = true
          else if (!receivedConnectionSnapshot) partialBaselineDuringRead = true
        } else if (!loadState.initialRestPending) {
          if (snapshot.coverage?.historyComplete === true) completeSnapshotDuringRead = snapshot
          else historyReadRequested = true
        }
      }
      // The first read can also end before the stream first opens (a slow or refused connection). What changed between
      // the two was announced to nobody, and a partial baseline need not show it.
      const baselineAfterRead = !receivedConnectionSnapshot && !historyReadInFlight && loadedRest && !readSinceConnection
        && snapshot.coverage?.historyComplete === false && !coversChange(readVersion, lastChangeBeforeConnection)
      receivedConnectionSnapshot = true
      latestSnapshot = snapshot
      invalidSnapshots = 0
      const transition = transitionConversationLoad(loadState, { type: 'snapshot', snapshot })
      loadState = transition.state
      window.clearTimeout(setupFailureTimer)
      try {
        if (transition.snapshotToApply) applySnapshot(transition.snapshotToApply)
      } catch (reason) {
        if (!(reason instanceof CompactionSnapshotProtocolError)) throw reason
        stopForProtocolFailure(reason)
        return
      }
      if (baselineAfterRead && !historyReadInFlight) requestHistoryReconciliation()
      if (!loadState.restFailed && reportedSetupFailure) {
        reportedSetupFailure = false
        setChannelError('conversation', null)
      }
    }

    const resetPartial = () => {
      if (isCurrentLifecycle()) {
        setPartialAssistant(null)
        setPartialReasoning(null)
        setProviderProgress(null)
      }
    }
    const consumeDelta = (event: MessageEvent, reset: boolean) => {
      let parsed: unknown
      try {
        parsed = JSON.parse(event.data)
      } catch {
        resetPartial()
        return
      }
      if (!isAssistantDelta(parsed, conversationId)) {
        resetPartial()
        return
      }
      const delta = parsed
      if (!isCurrentLifecycle()) return
      setProviderProgress((current) => current?.runId === delta.runId ? null : current)
      if (delta.reasoning)
        setPartialReasoning((partial) => applyAssistantDelta(partial, delta, reset))
      else
        setPartialAssistant((partial) => applyAssistantDelta(partial, delta, reset))
    }
    const consumeToolCallStart = (event: Event) => {
      let parsed: unknown
      try {
        parsed = JSON.parse((event as MessageEvent).data)
      } catch {
        return
      }
      if (!isCurrentLifecycle() || !isToolCallStart(parsed, conversationId)) return
      setProviderProgress((current) => current?.runId === parsed.runId ? null : current)
      setToolCallStarts((current) => applyToolCallStart(current, parsed))
    }
    const consumeToolCallPiece = (event: Event) => {
      let parsed: unknown
      try {
        parsed = JSON.parse((event as MessageEvent).data)
      } catch {
        return
      }
      if (!isCurrentLifecycle() || !isToolCallPiece(parsed, conversationId)) return
      // More text of a call changes only what its row reads from the store.
      if (!liveToolCalls.apply(parsed)) return
      const piece = parsed
      setProviderProgress((current) => current?.runId === piece.runId ? null : current)
      setToolCallStarts((current) => applyToolCallPiece(current, piece))
    }
    const consumeProviderProgress = (event: Event) => {
      let parsed: unknown
      try {
        parsed = JSON.parse((event as MessageEvent).data)
      } catch {
        return
      }
      if (!isCurrentLifecycle() || !isProviderProgress(parsed, conversationId)) return
      if (parsed.reset) {
        setProviderProgress((current) => current?.runId === parsed.runId ? null : current)
        return
      }
      // Progress sequence numbers restart at each provider-turn boundary. SSE delivery is
      // ordered, so the most recently received valid report is authoritative.
      setProviderProgress(parsed)
    }
    const consumeToolProgress = (event: Event) => {
      let parsed: unknown
      try {
        parsed = JSON.parse((event as MessageEvent).data)
      } catch {
        return
      }
      if (!isCurrentLifecycle() || !isMcpToolProgress(parsed, conversationId)) return
      mcpLive.applyProgress(parsed)
    }

    const openEvents = () => { stopEvents = openReconnectingEventSource(
      // Older succeeded tool rows arrive with output sizes; their output is read on demand.
      sessionEventSource(`/api/conversations/${encodeURIComponent(conversationId)}/events?includeOutput=false&liveWindow=true&targetedHistory=true`),
      (events) => {
        events.addEventListener('conversation-state', consumeConversationState)
        events.addEventListener('history-version', (event) => {
          let value: unknown
          try { value = JSON.parse((event as MessageEvent).data) } catch { value = null }
          lastChangeBeforeConnection = isRecord(value) && value.conversationId === conversationId && typeof value.version === 'string'
            ? value.version : null
        })
        events.addEventListener('server-time', (event) => {
          const now = decodeServerTime((event as MessageEvent).data)
          if (now !== null) setServerClockOffset((current) => nextServerClockOffset(current, now, Date.now()))
        })
        events.addEventListener('conversation-history-invalidated', (event) => {
          let value: unknown
          try { value = JSON.parse((event as MessageEvent).data) } catch { value = null }
          if (!isCurrentLifecycle()) return
          if (typeof value !== 'object' || value === null || !('conversationId' in value) || value.conversationId !== conversationId) {
            rejectLiveResponse(); return
          }
          requestHistoryReconciliation()
        })
        events.addEventListener('conversation-interactive-sessions', (event) => {
          let value: unknown
          try { value = JSON.parse((event as MessageEvent).data) } catch { value = null }
          if (!isCurrentLifecycle()) return
          if (latestSnapshot === null || typeof value !== 'object' || value === null ||
              !('conversationId' in value) || value.conversationId !== conversationId ||
              !('agentId' in value) || value.agentId !== latestSnapshot?.agentId ||
              !('interactiveSessions' in value) ||
              !isConversationInteractiveSessions(value.interactiveSessions, latestSnapshot.agentId)) { rejectLiveResponse(); return }
          if (!value.interactiveSessions.every(session => latestSnapshot!.runs.some(run => run.id === session.runId))) { rejectLiveResponse(); return }
          latestSnapshot = { ...latestSnapshot, interactiveSessions: value.interactiveSessions }
          if (loadState.pendingSnapshot) loadState = { ...loadState,
            pendingSnapshot: { ...loadState.pendingSnapshot, interactiveSessions: value.interactiveSessions } }
          setInteractiveSessions(value.interactiveSessions)
        })
        events.addEventListener('assistant-delta', (event) =>
          consumeDelta(event as MessageEvent, false))
        events.addEventListener('assistant-reset', (event) =>
          consumeDelta(event as MessageEvent, true))
        events.addEventListener('tool-call-started', consumeToolCallStart)
        events.addEventListener('tool-call-delta', consumeToolCallPiece)
        events.addEventListener('provider-progress', consumeProviderProgress)
        events.addEventListener('tool-progress', consumeToolProgress)
      },
      () => {
        liveConnected = true
        receivedConnectionSnapshot = false
        readSinceConnection = false
        lastChangeBeforeConnection = null
        resetPartial()
        // A reconnect may have missed any number of durable notifications, including
        // mutations outside the newly visible suffix. Reload once, with coalescing.
        if (receivedSnapshot)
          requestHistoryReconciliation()
        if (isCurrentLifecycle()) {
          setToolCallStarts([])
          liveToolCalls.clear()
          setProviderProgress(null)
          mcpLive.clearProgress()
        }
      },
      (event) => {
        liveConnected = false
        resetPartial()
        if (streamRefusal(event) !== 404) {
          if (isCurrentLifecycle() && !loadState.restFailed) {
            reportedSetupFailure = true
            setChannelError(
              'conversation',
              'Live updates disconnected; reconnecting in the background.',
              { conversationId },
            )
          }
          return
        }
        // 404: the conversation was deleted elsewhere. Its stream can never open again, so the reconnects stop,
        // the transcript says why, and the list reads the conversation once more (which drops the row).
        if (isCurrentLifecycle()) {
          reportedSetupFailure = true
          setChannelError('conversation',
            'This conversation no longer exists: it was deleted from another tab or device. Choose another conversation.', { conversationId })
          const agentId = directory.find(conversationId)?.agentId
          if (agentId) directory.announce({ change: 'changed', agentId, conversationId })
        }
        return false
      },
    ) }
    openEvents()

    // The next older window, merged under the held one. A read of the held window may run beside it: neither removes
    // a row the other adds (the held read keeps rows added while it was out).
    const loadOlderHistory = async (signal: AbortSignal, toRunId?: string) => {
      const floor = historyFloorRef.current
      if (!floor || !isCurrentLifecycle()) throw new Error('Older history is no longer available. Reload the conversation.')
      const cancellation = createLinkedReadCancellation(controller.signal)
      const readSignal = cancellation.controller.signal
      const abortRead = () => cancellation.controller.abort()
      signal.addEventListener('abort', abortRead, { once: true })
      try {
        // A named run is a position of its own: everything from its start up to the held window, in one read.
        const older = await readHistory(conversationId,
          { ...(toRunId === undefined ? {} : { from: { runId: toRunId, runSequence: null } }), before: floor }, readSignal)
        const next = historyFloorAfterRead(older.from, [...older.runs, { id: floor.runId, createdAt: floor.createdAt }])
        const olderCompactions = await compactionReader.cover(next?.createdAt ?? null, readSignal)
        if (!isCurrentLifecycle() || historyFloorRef.current !== floor) return false
        setMessages((current) => mergeOrdered(current, older.messages))
        setReasoningMessages((current) => mergeReasoningMessages(current, older.reasoningMessages))
        setRuns((current) => reconcileRuns(current, older.runs))
        setToolExecutions((current) => reconcileToolExecutions(current, older.toolExecutions))
        if (olderCompactions.length > 0) setCompactions((current) => mergeHistoricalCompactions(current, olderCompactions,
          compactionSnapshotRef.current?.items ?? null, compactionSnapshotRef.current?.complete))
        historyFloorRef.current = next
        setHasOlderHistory(next !== null)
        return true
      } finally {
        signal.removeEventListener('abort', abortRead)
        cancellation.dispose()
      }
    }
    olderHistoryRef.current = loadOlderHistory

    const loadInitialState = async () => {
      if (historyReadInFlight || !isCurrentLifecycle()) return
      historyReadInFlight = true
      readSinceConnection = true
      const isBootstrap = firstHistoryRead
      const atStart = isBootstrap
        ? { messages: [], reasoningMessages: [], runs: [], toolExecutions: [] }
        : conversationRowsRef.current
      firstHistoryRead = false
      const messageVersions = new Map(atStart.messages.map(row => [row.id, row]))
      const reasoningVersions = new Map(atStart.reasoningMessages.map(row => [row.id, row]))
      const runVersions = new Map(atStart.runs.map(row => [row.id, row]))
      const toolVersions = new Map(atStart.toolExecutions.map(row => [row.id, row]))
      const compactionVersions = new Map((isBootstrap ? [] : compactionsRef.current).map(row => [row.id, row]))
      const stagedAtStart = stagedAttachmentsRef.current
      // The window this read covers: the held one, or on the first successful read the newest.
      const floorAtStart = historyFloorRef.current
      let floorCovered = floorAtStart
      const send = request
      request = api
      const readCancellation = createLinkedReadCancellation(controller.signal)
      const readController = readCancellation.controller
      const readSignal = readController.signal
      completeSnapshotDuringRead = null
      partialBaselineDuringRead = false
      let readTasks: Promise<unknown>[] = []
      loadState = isBootstrap ? initialConversationLoad<ConversationState>()
        : { initialRestPending: false, pendingSnapshot: null, restFailed: false }
      try {
        const requests = [
          readHistory(conversationId, floorAtStart === undefined ? {} : { from: floorAtStart }, readSignal, send).catch((reason: unknown) => {
            // The window of a conversation left a while ago can start at a run that is gone: the newest one replaces it.
            if (!known || loadedRest || !(reason instanceof ApiError && reason.status === 404)) throw reason
            floorCovered = undefined
            return readHistory(conversationId, {}, readSignal)
          }),
          send<unknown>(execJobsPath(conversationId), {
            signal: readSignal,
          }).then(decodeExecJobsScheduling),
          compactionReader.recent(readSignal, send),
          send<unknown>(stagedAttachmentsPath(conversationId), {
            signal: readSignal,
          }).then(decodeStagedAttachments),
        ] as const
        readTasks = [...requests]
        const [loaded, loadedExecJobs, recentCompactions, loadedAttachments] = await Promise.all(requests)
        const floor = historyFloorAfterRead(loaded.from, loaded.runs)
        const loadedCompactions = [...await compactionReader.cover(floor?.createdAt ?? null, readSignal), ...recentCompactions]
        if (isCurrentLifecycle()) {
          // A first read sets the window; a later one covered the held window, which an older window's read may have
          // extended meanwhile. A snapshot that set the window during a first read leaves this read's rows another
          // window's: the held one is read again instead.
          const windowSetMeanwhile = floorCovered === undefined && historyFloorRef.current !== floorAtStart
          if (windowSetMeanwhile) historyReadRequested = true
          else if (floorCovered === undefined) {
            historyFloorRef.current = floor
            setHasOlderHistory(floor !== null)
          }
          const checkedCompactions = reconcileCompactionSnapshot(compactionsRef.current, loadedCompactions, false)
          const checkedById = new Map(checkedCompactions.map(row => [row.id, row]))
          const retainedCompactions = compactionsRef.current.map(row => {
            const incoming = checkedById.get(row.id)!
            if (row.status === 'pending' && incoming.status !== 'pending')
              return { ...incoming, active: row.active, activeKnown: false }
            if (row.status === incoming.status && compactionVersions.get(row.id) === row)
              return { ...incoming, active: row.active, activeKnown: row.activeKnown ?? true }
            return row
          })
          const nextCompactions = mergeHistoricalCompactions(retainedCompactions, loadedCompactions,
            compactionSnapshotRef.current?.items ?? null, compactionSnapshotRef.current?.complete)
          const transition = transitionConversationLoad(loadState, { type: 'rest-succeeded' })
          loadState = transition.state
          if (!windowSetMeanwhile) {
            setMessages(current => reconcileReadMembership(mergeOrdered(current, loaded.messages), current, loaded.messages, messageVersions))
            setReasoningMessages(current => reconcileReadMembership(mergeReasoningMessages(current, loaded.reasoningMessages), current, loaded.reasoningMessages, reasoningVersions))
            setRuns(current => reconcileReadMembership(reconcileRuns(current, loaded.runs), current, loaded.runs, runVersions))
            setToolExecutions(current => reconcileReadMembership(reconcileToolExecutions(current, loaded.toolExecutions), current, loaded.toolExecutions, toolVersions))
          }
          setCompactions(nextCompactions)
          setExecJobs(current => reconcileExecJobs(current, loadedExecJobs))
          const queuedAttachmentIds = new Set(
            (composerSessionRef.current.queues[conversationId] ?? [])
              .flatMap((turn) => turn.attachmentIds ?? []),
          )
          if (stagedAttachmentsRef.current === stagedAtStart) {
            const choice = stagedChoiceRef.current
            const available = loadedAttachments.filter(attachment => !queuedAttachmentIds.has(attachment.id))
            const selected = choice.edited ? available.filter(attachment => choice.ids.includes(attachment.id)) : available
            choice.ids = selected.map(attachment => attachment.id)
            const batch = pendingAttachmentBatchRef.current
            if (batch?.conversationId === conversationId) batch.selectedIds = [...choice.ids]
            setStagedAttachments(selected)
          } else {
            // A local upload/removal/queue ACK changed staging after this read
            // began. Keep that receipt and coalesce a fresh canonical read.
            historyReadRequested = true
          }
          setExecJobsConversationId(conversationId)
          loadedRest = true
          readVersion = loaded.version
          // A connection's partial baseline does not show every change that no event announced; this read may.
          if (partialBaselineDuringRead && !coversChange(readVersion, lastChangeBeforeConnection)) historyReadRequested = true
          // Rows this read returned that a newer complete snapshot no longer has (or compactions it adds) need one more read.
          const readOlderThan = (snapshot: ConversationState) =>
            snapshotNeedsHistoryReconciliation(loaded, snapshot)
            || snapshot.coverage?.compactionsComplete === true
              && snapshot.compactions.some(row => !nextCompactions.some(known => known.id === row.id))
          if (completeSnapshotDuringRead && readOlderThan(completeSnapshotDuringRead)) historyReadRequested = true
          completeSnapshotDuringRead = null
          if (transition.snapshotToApply) {
            if (readOlderThan(transition.snapshotToApply)) historyReadRequested = true
            applySnapshot(transition.snapshotToApply, false)
          }
          if (liveConnected && receivedSnapshot && invalidSnapshots === 0) reportedSetupFailure = false
          if (!reportedSetupFailure) setChannelError('conversation', null)
          setHistoryUnavailableFor((current) => current === conversationId ? null : current)
        }
      } catch (reason) {
        // A failed batch owns and cancels its remaining reads. They settle before
        // the one pending reconciliation may start, preventing hidden overlap.
        readController.abort()
        // A connection that opened meanwhile, or its complete snapshot, retries the failed read once.
        if (completeSnapshotDuringRead || partialBaselineDuringRead) historyReadRequested = true
        completeSnapshotDuringRead = null
        if (!controller.signal.aborted && isCurrentLifecycle()) {
          // The conversation is gone, or no longer this account's: so is what was remembered of it.
          if (known && !loadedRest && reason instanceof ApiError && reason.status === 404) {
            knownConversations.forget([conversationId])
            clearConversationState()
          }
          if (reason instanceof CompactionSnapshotProtocolError) {
            stopForProtocolFailure(reason)
            return
          }
          const transition = transitionConversationLoad(loadState, { type: 'rest-failed' })
          loadState = transition.state
          try {
            if (transition.snapshotToApply) applySnapshot(transition.snapshotToApply)
          } catch (snapshotError) {
            if (!(snapshotError instanceof CompactionSnapshotProtocolError)) throw snapshotError
            stopForProtocolFailure(snapshotError)
            return
          }
          const detail = reason instanceof Error ? reason.message : 'Could not load conversation.'
          setHistoryUnavailableFor(conversationId)
          setChannelError(
            'conversation',
            `Full conversation history could not be loaded (${detail}). Showing bounded live state; history may be incomplete.`,
            { conversationId },
          )
        }
      } finally {
        readCancellation.dispose()
        await Promise.allSettled(readTasks)
        historyReadInFlight = false
        if (!controller.signal.aborted) {
          setLoadingMessages(false)
          if (isCurrentLifecycle()) setSettledConversationId(conversationId)
          if (historyReadRequested && isCurrentLifecycle()) {
            historyReadRequested = false
            historyFollowUpRef.current = requestHistoryReconciliation
            setHistoryFollowUp(value => value + 1)
          }
        }
      }
    }
    void loadInitialState()

    return () => {
      // Left for another one, a conversation that was read is kept as it was shown. A reload reads it anew.
      const floor = historyFloorRef.current
      if (selectedConversationIdRef.current === conversationId) knownConversations.forget([conversationId])
      else if (loadedRest && !fatalLiveFailure && floor !== undefined)
        knownConversations.keep(conversationId, conversationRowsRef.current, floor,
          { ...shownSectionsRef.current, compactions: compactionsRef.current })
      window.clearTimeout(setupFailureTimer)
      if (invalidSnapshotRetry !== null) window.clearTimeout(invalidSnapshotRetry)
      controller.abort()
      reasoningContentLoader.dispose()
      toolOutputLoader.dispose()
      compactionTextLoader.dispose()
      stopEvents()
      if (olderHistoryRef.current === loadOlderHistory) olderHistoryRef.current = null
      if (conversationLifecycleRef.current === lifecycle) conversationLifecycleRef.current += 1
    }
  }, [selectedConversationId, conversationReload, conversationLoadEnabled])

  useEffect(() => {
    const narrowScreen = window.matchMedia('(max-width: 800px)')
    const collapse = (event: MediaQueryListEvent | MediaQueryList) => {
      if (event.matches) setExecJobsOpen(false)
    }
    collapse(narrowScreen)
    narrowScreen.addEventListener('change', collapse)
    return () => narrowScreen.removeEventListener('change', collapse)
  }, [])

  // A coding conversation shows its jobs in the coding inspector's Runtime tab instead of the Runtime panel.
  const execJobsShown = selectedCoding ? codingInspector.open && codingInspector.tab === 'runtime' : execJobsOpen
  useEffect(() => {
    if (!execJobsShown || visibleExecJobs.length === 0) return
    if (!selectedExecJobId || !visibleExecJobs.some((job) => job.id === selectedExecJobId)) {
      setSelectedExecJobId(visibleExecJobs[0]?.id ?? null)
    }
  }, [execJobsShown, visibleExecJobs, selectedExecJobId])

  useEffect(() => {
    if (!execJobsShown || !selectedConversationId || !selectedExecJob) {
      execJobDetailRequestRef.current = null
      setExecJobDetail(null)
      setExecJobDetailLoading(false)
      return
    }
    const controller = new AbortController()
    const conversationId = selectedConversationId
    const jobId = selectedExecJob.id
    const request = { conversationId, jobId, revision: selectedExecJobRevision }
    execJobDetailRequestRef.current = request
    setExecJobDetailLoading(true)
    setExecJobError(null)
    api<unknown>(execJobDetailPath(conversationId, jobId), { signal: controller.signal })
      .then(decodeExecJobDetail)
      .then((detail) => {
        if (!controller.signal.aborted && execJobDetailRequestMatches(request, execJobDetailRequestRef.current)) {
          setExecJobDetail(detail)
        }
      })
      .catch((reason: Error) => {
        if (!controller.signal.aborted && execJobDetailRequestMatches(request, execJobDetailRequestRef.current)) {
          setExecJobDetail(null)
          setExecJobError(reason.message || 'Could not load job output tails.')
        }
      })
      .finally(() => {
        if (!controller.signal.aborted && execJobDetailRequestMatches(request, execJobDetailRequestRef.current)) {
          setExecJobDetailLoading(false)
        }
      })
    return () => {
      controller.abort()
      if (execJobDetailRequestMatches(request, execJobDetailRequestRef.current)) {
        execJobDetailRequestRef.current = null
      }
    }
  }, [execJobsShown, selectedConversationId, selectedExecJobId, selectedExecJobRevision])

  useEffect(() => {
    const previous = contextEstimateIdentityRef.current
    const candidateMessage = normalizeCandidateMessage(messageContent)
    // No estimate is requested for a conversation that has not been loaded.
    const estimateConversationId = conversationLoadEnabled ? selectedConversationId : null
    if (previous && previous.conversationId === estimateConversationId
        && previous.candidateMessage === candidateMessage && previous.resumeRunId === contextResumeRunId
        && contextEstimateSourcesEqual(previous.source, contextSource)
        && contextEstimateQueueCountRef.current === queuedTurns.length) return
    const oldWork = contextEstimateWorkRef.current
    if (oldWork) {
      window.clearTimeout(oldWork.timer)
      oldWork.controller.abort()
      contextEstimateWorkRef.current = null
    }
    contextEstimateQueueCountRef.current = queuedTurns.length
    const sequence = ++contextEstimateSequenceRef.current
    const conversationId = estimateConversationId
    const identity = conversationId ? {
      sequence,
      conversationId,
      candidateMessage,
      source: contextSource,
      ...(contextResumeRunId ? { resumeRunId: contextResumeRunId } : {}),
    } : null
    contextEstimateIdentityRef.current = identity
    setContextEstimateStatus('pending')
    setContextEstimateStatusIdentity(identity)

    if (!identity) {
      setContextEstimate(null)
      setContextEstimateIdentity(null)
      setContextEstimateStatus('pending')
      setContextEstimateStatusIdentity(null)
      return
    }
    if (queuedTurns.length > 0) return

    const controller = new AbortController()
    const timer = window.setTimeout(() => {
      setContextEstimateStatus('loading')
      setContextEstimateStatusIdentity(identity)
      api<unknown>(
        `/api/conversations/${encodeURIComponent(identity.conversationId)}/context-estimate`,
        { ...jsonRequest({ candidateMessage, resumeRunId: contextResumeRunId }), signal: controller.signal },
      ).then(decodeContextEstimate).then((estimate) => {
        const current = contextEstimateIdentityRef.current
        if (!controller.signal.aborted && current && contextEstimateIdentityMatches(identity, current)) {
          setContextEstimate(estimate)
          setContextEstimateIdentity(identity)
          setContextEstimateStatus('pending')
          setContextEstimateStatusIdentity(identity)
        }
      }).catch((reason: unknown) => {
        const current = contextEstimateIdentityRef.current
        if (!controller.signal.aborted && current && contextEstimateIdentityMatches(identity, current)) {
          setContextEstimateError(reason instanceof Error && reason.message ? reason.message : null)
          setContextEstimateStatus('unavailable')
          setContextEstimateStatusIdentity(identity)
        }
      })
    }, 500)

    // Semantically identical SSE snapshots do not cancel/restart this work.
    // Its lifetime is ended only by a changed subject or unmount.
    contextEstimateWorkRef.current = { controller, timer }
  }, [selectedConversationId, conversationLoadEnabled, messageContent, contextSource, queuedTurns.length, contextResumeRunId])

  useEffect(() => () => {
    const work = contextEstimateWorkRef.current
    if (work) {
      window.clearTimeout(work.timer)
      work.controller.abort()
      contextEstimateWorkRef.current = null
    }
    contextEstimateIdentityRef.current = null
  }, [])

  const reloadConversation = () => {
    if (!selectedConversationId || conversationReloadingRef.current) return
    conversationReloadingRef.current = true
    setPartialAssistant(null)
    setPartialReasoning(null)
    setToolCallStarts([])
    setConversationReload((current) => current + 1)
  }

  /** Opens a conversation the server just created unless the user navigated since requesting it. */
  function openCreatedConversation(explicitNavigationGeneration: number, conversationId: string) {
    if (explicitNavigationGenerationRef.current === explicitNavigationGeneration) openConversation(conversationId, { focusComposer: true })
  }

  /** Asks which agent to chat with. One agent leaves nothing to ask: its untitled conversation is created at once, and
   * its first message titles it. */
  function newConversation(agentId?: string) {
    if (setup || agents.length === 0) return
    if (agents.length > 1) {
      const chosen = [agentId, selectedAgentId].find((id) => agents.some((agent) => agent.id === id)) ?? agents[0]!.id
      setChatDialog({ kind: 'new-chat', agentId: chosen })
    } else void createConversationFor(agents[0]!.id, '').then((refusal) => { if (refusal !== null) setChannelError('mutation', refusal) })
  }

  /**
   * Creates a conversation and opens it. Null, or why none was created. A problem that follows the creation is shown on
   * the page and answers null, so nobody is invited to create the conversation a second time.
   */
  async function createConversationFor(agentId: string, typedTitle: string): Promise<string | null> {
    if (creatingConversationRef.current) return 'Another conversation is being created. Try again in a moment.'
    if (!tryAcquireAgentMutation(agentId)) return 'This agent is being changed. Try again in a moment.'
    const explicitNavigationGeneration = explicitNavigationGenerationRef.current
    creatingConversationRef.current = true
    setCreatingConversation(true)
    setChannelError('mutation', null)
    let locationId: string | null = null
    const created = (problem: string) => {
      setChannelError('mutation', `The conversation was created, but ${problem}`)
      return null
    }
    try {
      const response = await api<unknown>(
        `/api/agents/${encodeURIComponent(agentId)}/conversations`,
        jsonRequest({ title: typedTitle.trim() || DEFAULT_CONVERSATION_TITLE }),
        receipt => { if (receipt.status === 201) locationId = createdConversationId(receipt.location) },
      )
      if (conflictsWithChatCreation(response, agentId, locationId))
        return created('its identifiers disagree. Check the conversation list before creating another.')
      let conversation: Conversation | null = null
      try { conversation = decodeConversation(response, agentId) } catch {
        if (!locationId) return created('the server returned invalid conversation data. Reload Harness to open it. Do not create it again.')
      }
      // Without its details the conversation is read by the ID its answer named.
      if (conversation) directory.put(conversation)
      openCreatedConversation(explicitNavigationGeneration, conversation?.id ?? locationId!)
      return null
    } catch (reason) {
      if (!(reason instanceof AcknowledgedResponseError)) return reason instanceof Error ? reason.message : 'Could not create the conversation.'
      if (!locationId) return created('its response could not be read. Reload Harness to open it; do not create it again.')
      openCreatedConversation(explicitNavigationGeneration, locationId)
      return null
    } finally {
      releaseAgentMutation(agentId)
      creatingConversationRef.current = false
      setCreatingConversation(false)
    }
  }

  /** Branches the open conversation and opens the new one, with the text of a person's message as its draft. Returns why there is none, or null. */
  const branchRequest = useRef<{ place: string; requestId: string } | null>(null)
  const [branchQuestion, setBranchQuestion] = useState<{ conversationId: string; place: BranchPlace; skills: Message['skills']; reason: string } | null>(null)
  const branchAt = useStableCallback(async (place: BranchPlace, skills?: Message['skills'], acceptFiles = false): Promise<string | null> => {
    const conversation = selectedConversation
    if (!conversation || creatingConversationRef.current) return null
    const explicitNavigationGeneration = explicitNavigationGenerationRef.current
    // Asking again after an answer that never arrived opens the branch that was made.
    const key = JSON.stringify([conversation.id, place])
    const { requestId } = branchRequest.current?.place === key ? branchRequest.current : branchRequest.current = { place: key, requestId: createRequestId() }
    creatingConversationRef.current = true
    setCreatingConversation(true)
    try {
      const branch = decodeBranch(await api<unknown>(branchPath(conversation.id), jsonRequest({ ...place, requestId, acceptFiles })), conversation.agentId)
      branchRequest.current = null
      directory.put(branch.conversation)
      if (branch.conversation.projectId) codingProjects.reloadConversations(branch.conversation.projectId)
      if (branch.draft !== null) {
        const { id } = branch.conversation, content = branch.draft
        setComposerDrafts((current) => setComposerDraft(current, id, content))
        setStagedSkills(id, editedTurnSkills(skills).staged)
      }
      openCreatedConversation(explicitNavigationGeneration, branch.conversation.id)
      return null
    } catch (failure) {
      const reason = acceptFiles ? null : filesDiffer(failure)
      if (reason === null) return failure instanceof Error ? failure.message : 'Could not branch the conversation.'
      if (selectedConversationIdRef.current === conversation.id) setBranchQuestion({ conversationId: conversation.id, place, skills, reason })
      return null
    } finally {
      creatingConversationRef.current = false
      setCreatingConversation(false)
    }
  })
  const branchFrom = useStableCallback(async (message: Message) => {
    if (message.conversationId !== selectedConversation?.id) return
    setChannelError('mutation', null)
    const refusal = await branchAt({ messageId: message.id }, message.skills)
    if (refusal !== null) setChannelError('mutation', refusal, { conversationId: message.conversationId })
  })
  const branchAtCheckpoint = useStableCallback((checkpoint: CodingCheckpoint) => branchAt({ checkpointId: checkpoint.id }))

  // The list orders by the newest turn: a turn seen here moves its conversation up without reading it.
  useEffect(() => {
    if (!latestRun) return
    const { conversationId, createdAt } = latestRun
    directory.update((current) => stampConversationActivity(current, conversationId, createdAt))
    const projectId = directory.find(conversationId)?.projectId
    if (projectId) codingProjects.stampProject(projectId, createdAt)
  }, [latestRun?.id])

  // An untitled conversation takes its title from its first message, once: when this tab sees that message with the
  // whole history loaded. The rename is best effort (the default title stays on a failure) and never touches a title
  // somebody typed, including one being typed now.
  const autoTitledRef = useRef(new Set<string>())
  useEffect(() => {
    const conversation = selectedConversation
    if (!conversation || conversation.title !== DEFAULT_CONVERSATION_TITLE || conversation.parentConversationId !== null
        || loadingMessages || hasOlderHistory || autoTitledRef.current.has(conversation.id)
        || editConversationTitle !== conversation.title) return
    const first = messages[0]
    if (!first || first.conversationId !== conversation.id || first.role !== 'user') return
    const title = autoConversationTitle(first.content)
    // Serialize the automatic write with Save and Delete. The editor remains usable
    // during the request, so its draft can diverge from the original title.
    if (!title || !tryAcquireConversationMutation(conversation.id)) return
    autoTitledRef.current.add(conversation.id)
    void api<unknown>(`/api/conversations/${encodeURIComponent(conversation.id)}`, jsonRequest({ title }, 'PUT'))
      .then((value) => {
        const updated = decodeAcceptedConversation(value, conversation.id, 'The title was saved')
        directory.put(updated)
      }).catch(() => {
        if (selectedConversationIdRef.current === conversation.id)
          setConversationEditStatus('Could not verify the automatic title. You can save a title here.')
      }).finally(() => releaseConversationMutation(conversation.id))
  }, [selectedConversation, messages, loadingMessages, hasOlderHistory, editConversationTitle])

  async function updateConversation(event: FormEvent) {
    event.preventDefault()
    event.stopPropagation() // On phones the rail owns the title editor and its save feedback.
    if (!selectedAgentId || !selectedConversationId || !editConversationTitle.trim()
        || editConversationTitle === selectedConversation?.title
        || !tryAcquireConversationMutation(selectedConversationId)) return
    const agentId = selectedAgentId
    const conversationId = selectedConversationId
    const titleDraftGeneration = conversationTitleDraftGenerationRef.current
    const requestSelection = {
      agentId,
      conversationId,
      version: conversationSelectionVersionRef.current,
    }
    setSavingConversationId(conversationId)
    setConversationEditStatus(null)
    setChannelError('mutation', null)
    try {
      const updated = decodeAcceptedConversation(await api<unknown>(
        `/api/conversations/${encodeURIComponent(conversationId)}`,
        jsonRequest({ title: editConversationTitle }, 'PUT'),
      ), conversationId, 'The title was saved')
      directory.put(updated)
      if (codingSnapshot?.conversationId === conversationId) codingProjects.reloadConversations(codingSnapshot.value.projectId)
      const currentSelection = {
        agentId: selectedAgentIdRef.current,
        conversationId: selectedConversationIdRef.current,
        version: conversationSelectionVersionRef.current,
      }
      if (conversationSelectionMatches(requestSelection, currentSelection)) {
        if (titleDraftGeneration === conversationTitleDraftGenerationRef.current) {
          setEditConversationTitle(updated.title)
          setConversationEditStatus('Saved.')
        } else setConversationEditStatus('Earlier title saved; newer edits remain unsaved.')
      }
    } catch (reason) {
      const currentSelection = {
        agentId: selectedAgentIdRef.current,
        conversationId: selectedConversationIdRef.current,
        version: conversationSelectionVersionRef.current,
      }
      if (conversationSelectionMatches(requestSelection, currentSelection)) {
        setChannelError(
          'mutation',
          reason instanceof Error ? reason.message : 'Could not rename conversation.',
          { agentId, conversationId },
        )
      }
    } finally {
      releaseConversationMutation(conversationId)
      setSavingConversationId((current) => current === conversationId ? null : current)
    }
  }

  /** Conversations the server deleted: their drafts, queued turns, staged attachments and list rows go with them. */
  function forgetDeletedConversations(ids: readonly string[]) {
    // An abandoned edit must not recreate a draft after its conversation was removed.
    setEditingTurn(current => current && ids.includes(current.conversationId) ? null : current)
    setEditingQueuedTurn(current => current && ids.includes(current.conversationId) ? null : current)
    const staged = pendingAttachmentBatchRef.current
    if (staged && ids.includes(staged.conversationId)) discardAttachmentBatch()
    setComposerDrafts((current) => removeConversationsFromComposerSession(
      { ...composerSessionRef.current, drafts: current }, ids,
    ).drafts)
    setQueuedTurnsByConversation((current) => removeConversationsFromComposerSession(
      { ...composerSessionRef.current, queues: current }, ids,
    ).queues)
    setComposerConversations((current) => removeConversationsFromComposerSession(
      { ...composerSessionRef.current, conversations: current }, ids,
    ).conversations)
    controls.setComposerSkills((current) => removeConversationsFromComposerSession(
      { ...composerSessionRef.current, skills: current }, ids,
    ).skills ?? {})
    knownConversations.forget(ids)
    directory.remove(ids)
  }

  /** The shown conversation was deleted: `next` is selected (null: none) and the deleted one's transcript is dropped. */
  function showAfterDeletedConversation(next: Conversation | null) {
    if (next) setSelectedAgentId(next.agentId)
    setSelectedConversationId(next?.id ?? null)
    clearConversationState()
  }

  /** Project settings deleted these conversations with their project (ProjectDialogs DeleteProject). */
  function projectConversationsDeleted(projectId: string, conversationIds: readonly string[]) {
    forgetDeletedConversations(conversationIds)
    // The rail and the Delete tab stop listing them together with the message that they are gone.
    codingProjects.removeConversations(projectId, conversationIds)
    // A coding conversation has no neighbour to fall back to (chatSelection.ts chatAfterDelete).
    if (selectedConversationIdRef.current !== null && conversationIds.includes(selectedConversationIdRef.current)) showAfterDeletedConversation(null)
  }

  async function deleteConversation() {
    if (!canDeleteConversation({
      selectedAgentId,
      selectedConversationId,
      activeRun: Boolean(activeRun),
      conversationMutationInFlight: selectedConversationId
        ? conversationMutationsRef.current.has(selectedConversationId)
        : false,
      agentMutationInFlight: selectedAgentId ? agentMutationsRef.current.has(selectedAgentId) : false,
      deletionInProgress: deletingConversationId === selectedConversationId,
      localQueuedTurnCount: queuedTurns.length,
      serverQueuedTurnCount: serverQueuedTurns.length,
    })) return
    // The server first stops the run and holds its queue. Only a completed deletion
    // discards the messages. A cleanup refusal needs a new user confirmation.
    const discardQueue = serverQueuedTurns.length > 0
    const agentId = selectedAgentId
    const conversationId = selectedConversationId
    if (!agentId || !conversationId) return
    const selectionVersion = conversationSelectionVersionRef.current
    const next = chatAfterDelete(shownChats, conversationId)
    const codingProjectId = codingSnapshot?.conversationId === conversationId ? codingSnapshot.value.projectId : null
    if (!tryAcquireConversationMutation(conversationId)) return
    setDeletingConversationId(conversationId)
    setChannelError('mutation', null)
    try {
      await api<void>(`/api/conversations/${encodeURIComponent(conversationId)}${discardQueue ? '?discardQueue=true' : ''}`, { method: 'DELETE' })
      forgetDeletedConversations([conversationId])
      if (codingProjectId) codingProjects.reloadConversations(codingProjectId)
      if (conversationSelectionVersionRef.current === selectionVersion && selectedAgentIdRef.current === agentId && selectedConversationIdRef.current === conversationId)
        showAfterDeletedConversation(next)
    } catch (reason) {
      if (conversationSelectionVersionRef.current === selectionVersion && selectedAgentIdRef.current === agentId && selectedConversationIdRef.current === conversationId)
        setChannelError(
          'mutation',
          reason instanceof Error ? reason.message : 'Could not delete conversation.',
          { agentId, conversationId },
        )
    } finally {
      releaseConversationMutation(conversationId)
      setDeletingConversationId((current) => current === conversationId ? null : current)
    }
  }

  function currentAttachmentScope() {
    return JSON.stringify([selectedAgentIdRef.current, selectedConversationIdRef.current])
  }

  function chooseStagedAttachments(update: Attachment[] | ((current: Attachment[]) => Attachment[])) {
    const current = stagedOwnerRef.current === currentAttachmentScope() ? stagedAttachmentsRef.current : []
    const next = typeof update === 'function' ? update(current) : update
    stagedChoiceEpochRef.current++
    const operation = attachmentUploadRef.current
    if (operation && current.some(attachment => !next.some(item => item.id === attachment.id))) {
      if (operation.attachmentId === null) operation.selectionChangedBeforeIdentity = true
      else if (current.some(attachment => attachment.id === operation.attachmentId)
          && !next.some(attachment => attachment.id === operation.attachmentId)) operation.excluded = true
    }
    const choice = stagedChoiceRef.current
    choice.edited = true
    choice.ids = next.map(attachment => attachment.id)
    const batch = pendingAttachmentBatchRef.current
    if (batch?.agentId === selectedAgentIdRef.current && batch.conversationId === selectedConversationIdRef.current)
      batch.selectedIds = [...choice.ids]
    setStagedAttachments(next)
  }

  /** Files the server staged for this conversation's next turn (`…/mcp/resources/attach`, `…/attachments/copy`), added like uploads. */
  function addStagedAttachments(conversationId: string, attachments: Attachment[]) {
    // Another conversation's staged files are read with it when it is shown again.
    if (selectedConversationIdRef.current !== conversationId) return
    const current = stagedOwnerRef.current === currentAttachmentScope() ? stagedAttachmentsRef.current : []
    const added = attachments.filter(attachment => !current.some(row => row.id === attachment.id)
      && !pendingAttachmentRemovalsRef.current.includes(attachment.id))
    if (added.length > 0) chooseStagedAttachments(rows => [...rows, ...added])
  }

  function publishStagedReview(review: StagedUploadReview | null) {
    stagedReviewRef.current = review
    setStagedReviewState(review)
  }

  function closeStagedReview() {
    stagedReviewTokenRef.current++
    stagedReviewReadRef.current?.abort()
    publishStagedReview(null)
  }

  async function reviewStagedUploads() {
    const batch = pendingAttachmentBatchRef.current
    if (!batch || stagedReviewReadRef.current || batch.agentId !== selectedAgentIdRef.current
        || batch.conversationId !== selectedConversationIdRef.current) return
    const controller = new AbortController()
    stagedReviewReadRef.current = controller
    const token = ++stagedReviewTokenRef.current
    const scopeEpoch = attachmentScopeEpochRef.current
    const choices = stagedChoiceEpochRef.current
    publishStagedReview({ token, scopeEpoch, rows: null, loading: true, error: null, visibleCount: MAX_UPLOAD_FILES })
    const current = () => !controller.signal.aborted && pendingAttachmentBatchRef.current === batch
      && stagedReviewTokenRef.current === token && attachmentScopeEpochRef.current === scopeEpoch
      && selectedAgentIdRef.current === batch.agentId && selectedConversationIdRef.current === batch.conversationId
    try {
      const rows = decodeUploadInventory(await api<unknown>(`/api/conversations/${encodeURIComponent(batch.conversationId)}/attachments`,
        { signal: controller.signal, cache: 'no-store' }))
      if (!current()) return
      publishStagedReview({ token, scopeEpoch, rows: choices === stagedChoiceEpochRef.current ? rows : null, loading: false,
        error: choices === stagedChoiceEpochRef.current ? null : 'File choices changed while the list was loading. Refresh it before selecting a file.', visibleCount: MAX_UPLOAD_FILES })
    } catch (cause) {
      if (current()) publishStagedReview({ token, scopeEpoch, rows: null, loading: false,
        error: cause instanceof Error ? cause.message : 'Staged files could not be read.', visibleCount: MAX_UPLOAD_FILES })
    } finally {
      if (stagedReviewReadRef.current === controller) stagedReviewReadRef.current = null
    }
  }

  function addReviewedAttachment(attachment: Attachment, review: StagedUploadReview) {
    const batch = pendingAttachmentBatchRef.current
    if (!batch || stagedReviewRef.current !== review || review.loading || review.scopeEpoch !== attachmentScopeEpochRef.current
        || batch.agentId !== selectedAgentIdRef.current || batch.conversationId !== selectedConversationIdRef.current
        || !review.rows?.some(row => row === attachment) || pendingAttachmentRemovalsRef.current.includes(attachment.id)) return
    const queued = (composerSessionRef.current.queues[batch.conversationId] ?? []).some(turn => turn.attachmentIds?.includes(attachment.id))
    const linked = conversationRowsRef.current.messages.some(message => message.conversationId === batch.conversationId
      && message.attachments?.some(row => row.id === attachment.id))
    if (queued || linked || stagedAttachmentsRef.current.some(row => row.id === attachment.id)) return
    if (uploadRefusal([], [...stagedAttachmentsRef.current, attachment], mediaLimitsRef.current)) {
      publishStagedReview({ ...review, error: `Ready files are limited: ${composerLimitsText(mediaLimitsRef.current)} Remove a selected file first.` })
      return
    }
    chooseStagedAttachments(current => [...current, attachment])
    if (batch.unresolved?.id === attachment.id) {
      batch.notices[batch.unresolved.attempt] = batch.unresolved.warning
      batch.unresolved = null
      batch.problem = null
      publishAttachmentBatch(batch)
      if (batch.pending.length) void runAttachmentBatch(batch)
    }
  }

  function publishAttachmentBatch(batch: AttachmentUploadBatch) {
    if (pendingAttachmentBatchRef.current !== batch) return
    const operation = attachmentUploadRef.current?.batch === batch ? attachmentUploadRef.current : null
    const current = batch.unresolved ?? operation?.current
    const work: PendingAttachmentWork = {
      agentId: batch.agentId, conversationId: batch.conversationId, title: batch.title,
      fileCount: batch.pending.length + (current ? 1 : 0),
      byteLength: batch.pending.reduce((sum, file) => sum + file.size, 0) + (current?.byteLength ?? 0),
    }
    const notices = batch.notices.filter(Boolean).join(' ')
    const problem = batch.problem ?? batch.unresolved?.warning ?? null
    setPendingUploadView({ ...work, remainingNames: batch.pending.map(file => uploadFileLabel(file.name)),
      active: operation !== null, problem: [notices, problem && !notices.includes(problem) ? problem : null].filter(Boolean).join(' ') || null, unresolved: batch.unresolved !== null })
    setPendingAttachmentWork(previous => previous?.agentId === work.agentId && previous.conversationId === work.conversationId
      && previous.title === work.title && previous.fileCount === work.fileCount && previous.byteLength === work.byteLength ? previous : work)
  }

  function discardAttachmentBatch() {
    const batch = pendingAttachmentBatchRef.current
    if (!batch) return
    batch.pending = [] // Release never-sent File/Blob references immediately.
    batch.unresolved = null
    pendingAttachmentBatchRef.current = null
    closeStagedReview()
    if (attachmentUploadRef.current?.batch === batch) attachmentUploadRef.current.controller.abort()
    setPendingUploadView(null)
    setPendingAttachmentWork(null)
  }

  function ownsAttachmentOperation(operation: AttachmentUploadOperation) {
    return attachmentUploadRef.current === operation && pendingAttachmentBatchRef.current === operation.batch
      && !operation.controller.signal.aborted && operation.scopeEpoch === attachmentScopeEpochRef.current
      && selectedAgentIdRef.current === operation.batch.agentId
      && selectedConversationIdRef.current === operation.batch.conversationId
  }

  function selectUploadedAttachment(operation: AttachmentUploadOperation, uploaded: Attachment) {
    if (!ownsAttachmentOperation(operation) || operation.excluded || pendingAttachmentRemovalsRef.current.includes(uploaded.id)) return
    const queued = (composerSessionRef.current.queues[operation.batch.conversationId] ?? []).some(turn => turn.attachmentIds?.includes(uploaded.id))
    const linked = conversationRowsRef.current.messages.some(message => message.conversationId === operation.batch.conversationId
      && message.attachments?.some(attachment => attachment.id === uploaded.id))
    if (queued || linked || stagedAttachmentsRef.current.some(attachment => attachment.id === uploaded.id)) return
    if (stagedAttachmentsRef.current.length >= mediaLimitsRef.current.maxFiles)
      throw new Error(`The file was uploaded, but ${mediaLimitsRef.current.maxFiles} files are already selected. Remove a selected file before verifying this upload again.`)
    chooseStagedAttachments(current => [...current, uploaded])
  }

  async function readUploadedAttachment(operation: AttachmentUploadOperation, identity: PendingUploadIdentity) {
    operation.attachmentId = identity.id
    operation.excluded ||= pendingAttachmentRemovalsRef.current.includes(identity.id)
    const choiceEpoch = stagedChoiceEpochRef.current
    const value = await api<unknown>(`/api/conversations/${encodeURIComponent(operation.batch.conversationId)}/attachments`,
      { signal: operation.controller.signal, cache: 'no-store' })
    if (!ownsAttachmentOperation(operation)) return
    const rows = decodeUploadInventory(value)
    const review = stagedReviewRef.current
    if (review && !review.loading && review.scopeEpoch === attachmentScopeEpochRef.current
        && choiceEpoch === stagedChoiceEpochRef.current) publishStagedReview({ ...review, rows, error: null })
    const uploaded = rows.find(row => row.id === identity.id) ?? null
    if (uploaded) selectUploadedAttachment(operation, uploaded)
    operation.batch.notices[identity.attempt] = uploaded
      ? identity.warning ? identity.warning + ' Its exact stored attachment was verified; the original warning remains.' : ''
      : `${identity.label}: it is no longer staged in this conversation and was not uploaded again. ${identity.warning}`
    operation.batch.unresolved = null
    operation.resolved = true
  }

  async function runAttachmentBatch(batch: AttachmentUploadBatch) {
    if (pendingAttachmentBatchRef.current !== batch || attachmentUploadRef.current || !conversationObserved
        || editedQueuedTurn
        || selectedAgentIdRef.current !== batch.agentId || selectedConversationIdRef.current !== batch.conversationId) return
    batch.started = true
    batch.paused = false
    batch.problem = null
    const operation: AttachmentUploadOperation = { batch, controller: new AbortController(), scopeEpoch: attachmentScopeEpochRef.current,
      attachmentId: null, selectionChangedBeforeIdentity: false, excluded: false, current: null, acknowledgement: null, resolved: false }
    attachmentUploadRef.current = operation
    setUploadingAttachments(true)
    setAttachmentAdmissionError(null)
    publishAttachmentBatch(batch)
    try {
      if (batch.unresolved) {
        await readUploadedAttachment(operation, batch.unresolved)
        if (!ownsAttachmentOperation(operation)) return
      }
      while (batch.pending.length && ownsAttachmentOperation(operation)) {
        const chosen = stagedAttachmentsRef.current
        const nextFile = batch.pending[0]!
        if (uploadRefusal([nextFile], chosen, mediaLimitsRef.current, queuedAttachmentCount(batch.conversationId))) {
          batch.problem = 'Ready files already reach this turn’s capacity. Remove a selected file before continuing; remaining files have not been sent.'
            + (queuedAttachmentCount(batch.conversationId) > 0 ? ' Files in queued messages count toward it until they are sent.' : '')
          batch.paused = true
          return
        }
        // Once dispatched, this File is never put back in the remaining list.
        // Losing a fetch/receipt cannot authorize another POST for it.
        const file = batch.pending[0]!
        batch.pending = batch.pending.slice(1)
        operation.current = { label: uploadFileLabel(file.name), byteLength: file.size, attempt: batch.attempted++ }
        operation.attachmentId = null
        operation.acknowledgement = null
        operation.selectionChangedBeforeIdentity = false
        operation.excluded = false
        operation.resolved = false
        publishAttachmentBatch(batch)
        const item = operation.current
        const form = new FormData()
        form.append('file', file, file.name)
        try {
          const value = await api<unknown>(`/api/conversations/${encodeURIComponent(batch.conversationId)}/attachments`,
            { method: 'POST', body: form, signal: operation.controller.signal }, acknowledgement => {
              operation.acknowledgement = acknowledgement
              operation.attachmentId = acknowledgement.status === 201 ? uploadedAttachmentId(acknowledgement.location, batch.conversationId) : null
              operation.excluded ||= operation.attachmentId !== null && pendingAttachmentRemovalsRef.current.includes(operation.attachmentId)
            })
          if (!ownsAttachmentOperation(operation)) return
          if (!operation.attachmentId) throw new Error('The upload was acknowledged, but it supplied no usable resource identity for this conversation.')
          const identity: PendingUploadIdentity = { id: operation.attachmentId, ...item, warning: '' }
          batch.unresolved = identity
          const uploaded = decodeUploadedAttachment(value, identity.id)
          if (operation.selectionChangedBeforeIdentity) await readUploadedAttachment(operation, identity)
          else { selectUploadedAttachment(operation, uploaded); batch.unresolved = null; operation.resolved = true }
        } catch (cause) {
          // A definite refusal, unlike the unknown outcomes below: nothing was stored, so the
          // remaining files can still go. The server decides by content, so a mislabelled file gets here.
          const refused = uploadDefiniteRefusal(cause)
          if (refused) {
            batch.notices[item.attempt] = `${item.label} was refused: ${refused}`
            operation.current = null
            publishAttachmentBatch(batch)
            continue
          }
          const confirmedId = confirmedAttachmentPublicationId(cause)
          const id = operation.attachmentId ?? confirmedId
          const acknowledged = operation.acknowledgement !== null || cause instanceof AcknowledgedResponseError
          const warning = `${item.label}: ${cause instanceof ApiError ? `HTTP ${cause.status}: ` : ''}${cause instanceof Error ? cause.message : 'The upload outcome could not be confirmed.'}`
          batch.notices[item.attempt] = warning
          if (!id) {
            batch.problem = (acknowledged ? 'The upload request was acknowledged, but its attachment identity is unverified. '
              : cause instanceof ApiError ? 'The upload was not confirmed. ' : 'The dispatched file outcome is unknown. ')
              + 'The dispatched file was not retried. Only never-sent files remain available to continue.'
            batch.paused = true
            return
          }
          batch.unresolved = { id, ...item, warning }
          if (!ownsAttachmentOperation(operation)) return
          await readUploadedAttachment(operation, batch.unresolved)
        }
        if (!ownsAttachmentOperation(operation)) return
        operation.current = null
        publishAttachmentBatch(batch)
      }
    } catch (cause) {
      batch.problem = `${cause instanceof Error ? cause.message : 'Uploaded attachment verification failed.'} The dispatched file was not uploaded again.`
      batch.paused = true
    } finally {
      if (pendingAttachmentBatchRef.current === batch && operation.current && operation.attachmentId && !operation.resolved && !batch.unresolved) {
        batch.unresolved = { id: operation.attachmentId, ...operation.current,
          warning: `${operation.current.label}: the upload was acknowledged before this conversation changed; verify its exact stored identity before continuing.` }
      }
      if (attachmentUploadRef.current === operation) {
        attachmentUploadRef.current = null
        setUploadingAttachments(false)
      }
      operation.current = null
      if (pendingAttachmentBatchRef.current === batch) {
        if (selectedAgentIdRef.current === batch.agentId && selectedConversationIdRef.current === batch.conversationId)
          setAttachmentError(batch.notices.filter(Boolean).join(' ') || null)
        if (!batch.pending.length && !batch.unresolved && !batch.problem) discardAttachmentBatch()
        else {
          batch.paused = true
          if (selectedAgentIdRef.current === batch.agentId && selectedConversationIdRef.current === batch.conversationId) setAttachmentError(null)
          publishAttachmentBatch(batch)
        }
      }
    }
  }

  /** Files the conversation's queued messages hold (the server's and this tab's): staged on the server, not yet sent. */
  const queuedAttachmentCount = (conversationId: string) =>
    (composerSessionRef.current.queues[conversationId] ?? []).reduce((count, turn) => count + (turn.attachmentIds?.length ?? 0), 0)
    + (serverQueueRef.current.conversationId === conversationId ? serverQueuedAttachmentCount(serverQueueRef.current.entries) : 0)

  function resumeAttachmentBatch() {
    const batch = pendingAttachmentBatchRef.current
    if (batch) void runAttachmentBatch(batch)
  }

  function filesRefusedByEdit() {
    if (editedQueuedTurn) return 'Finish or cancel queued-message editing before attaching files.'
    // An edited message is sent as text only (turnEdit.ts): a file staged now would ride along with a later message.
    return editedTurn ? 'An edited message is sent without files. Send or cancel the edit before attaching files.' : null
  }

  /** Attaches a file that the chat shows. The server has it and makes the copy, so nothing is uploaded. Resolves to why not. */
  async function attachShownFile(file: AttachableFile): Promise<string | null> {
    const conversationId = selectedConversationId
    if (!conversationId) return 'Open a conversation to attach files.'
    const editRefusal = filesRefusedByEdit()
    if (editRefusal) return editRefusal
    setAttachmentAdmissionError(null)
    setAttachingTo(current => [...current, conversationId])
    try {
      addStagedAttachments(conversationId, [await api<Attachment>(`/api/conversations/${encodeURIComponent(conversationId)}/attachments/copy`, jsonRequest(file))])
      return null
    } catch (reason) {
      return failureText(reason, 'The file could not be attached.')
    } finally {
      setAttachingTo(current => { const own = current.indexOf(conversationId); return current.filter((_, index) => index !== own) })
    }
  }

  function uploadAttachments(files: Iterable<File> | null) {
    const conversationId = selectedConversationId
    const agentId = selectedAgentId
    if (!conversationId || !agentId || !files) return
    const editRefusal = filesRefusedByEdit()
    if (editRefusal) {
      setAttachmentAdmissionError(editRefusal)
      return
    }
    if (pendingAttachmentBatchRef.current || attachmentUploadRef.current) {
      setAttachmentAdmissionError('These files were not added. Finish or discard the existing upload batch before selecting another batch.')
      return
    }
    const limits = mediaLimitsRef.current
    const selected: File[] = []
    for (const file of files) {
      if (selected.length === limits.maxFiles) { setAttachmentAdmissionError(`A turn can include at most ${limits.maxFiles} files.`); return }
      selected.push(file)
    }
    if (selected.length === 0) return
    const current = stagedOwnerRef.current === currentAttachmentScope() ? stagedAttachmentsRef.current : []
    const refusal = uploadRefusal(selected, current, limits, queuedAttachmentCount(conversationId))
    if (refusal) {
      setAttachmentAdmissionError(refusal)
      return
    }
    const batch: AttachmentUploadBatch = { agentId, conversationId, title: selectedConversation?.title ?? 'Selected conversation', pending: selected,
      selectedIds: current.map(attachment => attachment.id), started: false, paused: false, attempted: 0, notices: [], problem: null, unresolved: null }
    pendingAttachmentBatchRef.current = batch
    stagedChoiceRef.current.edited = true
    stagedChoiceRef.current.ids = [...batch.selectedIds]
    setAttachmentError(null)
    setAttachmentAdmissionError(null)
    publishAttachmentBatch(batch)
    if (conversationObserved) void runAttachmentBatch(batch)
  }

  async function removeStagedAttachment(attachmentId: string) {
    const conversationId = selectedConversationId
    const agentId = selectedAgentId
    if (!conversationId || !agentId || pendingAttachmentRemovalsRef.current.includes(attachmentId)) return
    if (pendingAttachmentRemovalsRef.current.length >= MAX_UPLOAD_FILES) {
      setAttachmentAdmissionError('Wait for the current file removals to finish before removing more files.')
      return
    }
    pendingAttachmentRemovalsRef.current = [...pendingAttachmentRemovalsRef.current, attachmentId]
    const epoch = attachmentScopeEpochRef.current
    const operation = attachmentUploadRef.current
    if (operation?.batch.conversationId === conversationId && operation.batch.agentId === agentId) {
      if (operation.attachmentId === attachmentId) operation.excluded = true
      else if (operation.attachmentId === null) operation.selectionChangedBeforeIdentity = true
    }
    try {
      await api<void>(
        `/api/conversations/${encodeURIComponent(conversationId)}/attachments/${encodeURIComponent(attachmentId)}`,
        { method: 'DELETE' },
      )
      if (selectedConversationIdRef.current === conversationId && selectedAgentIdRef.current === agentId) {
        chooseStagedAttachments((current) => current.filter((item) => item.id !== attachmentId))
        const review = stagedReviewRef.current
        if (review?.rows && review.scopeEpoch === attachmentScopeEpochRef.current)
          publishStagedReview({ ...review, rows: review.rows.filter(row => row.id !== attachmentId) })
        if (epoch === attachmentScopeEpochRef.current) setAttachmentError(null)
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId && selectedAgentIdRef.current === agentId) {
        if (stagedAttachmentRetirementConfirmed(reason, attachmentId))
          chooseStagedAttachments((current) => current.filter((item) => item.id !== attachmentId))
        if (epoch === attachmentScopeEpochRef.current) setAttachmentError(reason instanceof Error ? reason.message : 'Could not remove file.')
      }
    } finally {
      pendingAttachmentRemovalsRef.current = pendingAttachmentRemovalsRef.current.filter(id => id !== attachmentId)
    }
  }

  // Read once the selected conversation's runs are observed (not with the
  // previous conversation's or an empty run list), then again per new run.
  // Invalidate at commit before passive cleanup: a fully read response can
  // otherwise publish after its fetch has already completed, including ABA.
  useLayoutEffect(() => {
    executionScopeReadGenerationRef.current += 1
  }, [selectedAgentId, selectedConversationId, conversationObserved, latestRun?.id, executionScopeReload])

  useEffect(() => {
    if (!selectedConversationId || !conversationObserved) return
    const controller = new AbortController()
    const conversationId = selectedConversationId
    const agentId = selectedAgentId
    const generation = executionScopeReadGenerationRef.current
    const current = () => !controller.signal.aborted && executionScopeReadGenerationRef.current === generation
      && selectedConversationIdRef.current === conversationId && selectedAgentIdRef.current === agentId
    setExecutionScopeRead({ conversationId, loading: true, error: null })
    void api<unknown>(
      `/api/conversations/${encodeURIComponent(conversationId)}/execution-scopes`,
      { signal: controller.signal },
    ).then((result) => {
      if (!current()) return
      const scopes = decodeExecutionScopes(result, conversationId)
      setExecutionScopes(scopes)
      setExecutionScopeRead({ conversationId, loading: false, error: null })
    })
      .catch((reason: unknown) => {
        if (current()) setExecutionScopeRead({ conversationId, loading: false,
          error: reason instanceof Error ? reason.message : 'Conversation contexts could not be loaded.' })
      })
    return () => controller.abort()
  }, [selectedAgentId, selectedConversationId, conversationObserved, latestRun?.id, executionScopeReload])

  function enqueueTurn(
    conversationId: string,
    content: string,
    attachmentIds: string[] = [],
    answerToQuestionId?: string,
    skills: SkillChip[] = [],
  ) {
    forceMessagesScrollToBottom()
    const turn: QueuedTurn = {
      id: `queued-turn-${createRequestId()}`,
      content,
      ...(attachmentIds.length ? { attachmentIds } : {}),
      ...(skills.length ? { skills } : {}),
      ...(answerToQuestionId ? { answerToQuestionId } : resumeRuns[conversationId] ? { resumeRunId: resumeRuns[conversationId] } : {}),
      phase: 'pending',
    }
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: (answerToQuestionId ? insertAnswer : appendQueuedTurn)(current[conversationId] ?? [], turn),
    }))
    setChannelError('mutation', null)
  }

  // A model change can span a catalog read and a selection write. Enter
  // (requestSubmit), command completion and answers bypass the Send button.
  // Keep drafts and require a fresh submission once the save has settled.
  function selectionInFlight() {
    return switchingProvider || conversationSelectionRequestRef.current?.conversationId === selectedConversationId
  }

  function answerQuestion(executionId: string, content: string) {
    const conversationId = selectedConversationId
    if (!conversationId || !openQuestionIds.has(executionId) || queuedQuestionIds.has(executionId)
        || selectionInFlight() || dismissingQuestionsRef.current.has(executionId)) return false
    enqueueTurn(conversationId, content, [], executionId)
    return true
  }

  function postMessage(event: FormEvent) {
    event.preventDefault()
    submitComposer(null)
  }

  /** `loaded` is a command listing read for this very submission (see submitSlashCommand). */
  function submitComposer(loaded: { conversationId: string; listing: CommandListing } | null) {
    if (selectionInFlight()) return
    const content = messageContent
    if (editedTurn) {
      void sendTurnEdit(editedTurn, content)
      return
    }
    if (selectedConversationId && editedQueuedTurn) {
      if (queuedEditBusy || queuedEditProblem) return
      if (!content.trim() && (editedQueuedTurn.attachmentIds?.length ?? 0) === 0) return
      const conversationId = selectedConversationId
      // Commands are never queued (docs/commands.md): saved here, the text would reach the model as a message.
      const edited = composerSubmission(content, commandCatalog.latest(conversationId), 0)
      if (edited.kind === 'command') {
        setChannelError('mutation', `/${edited.invocation.name} is a command, and commands are not queued. Cancel the edit and run it from an empty message box, or change the text.`, { conversationId })
        return
      }
      if (editedQueuedTurn.serverEntryId) {
        void changeServerQueuedTurn(conversationId, editedQueuedTurn, content)
        return
      }
      setQueuedTurnsByConversation((current) => ({
        ...current,
        [conversationId]: updateQueuedTurn(
          current[conversationId] ?? [],
          editedQueuedTurn.id,
          (turn) => transitionQueuedTurn({ ...turn, content, ...(!turn.answerToQuestionId && !turn.resumeRunId && resumeRuns[conversationId] ? { resumeRunId: resumeRuns[conversationId] } : {}) }, 'pending'),
        ),
      }))
      setComposerDrafts((current) => setComposerDraft(current, conversationId, ''))
      setEditingQueuedTurn(null)
      setChannelError('mutation', null)
      return
    }
    // A message sent during a compaction waits in the queue for it (queuedTurnDispatch.ts), as it does for a run.
    if (!selectedConversationId || clearingContext || uploadingAttachments
        || attachmentUploadRef.current?.batch.conversationId === selectedConversationId
        || (!content.trim() && visibleStagedAttachments.length === 0)) return
    const conversationId = selectedConversationId
    if (submitSlashCommand(conversationId, content, loaded)) return
    // Sent once the choices are known, unless the draft was changed by then.
    if (!currentExecutionScopes) { submitWithScopesRef.current = { conversationId, content }; return }
    if (currentExecutionScopes.selectionRequired && !resumeRuns[conversationId]) {
      setChannelError('mutation', 'Choose the conversation or scheduled occurrence to continue.')
      return
    }
    enqueueTurn(
      conversationId,
      content,
      visibleStagedAttachments.map((attachment) => attachment.id),
      undefined,
      stagedSkills,
    )
    setComposerDrafts((current) => setComposerDraft(current, conversationId, ''))
    chooseStagedAttachments([])
    setStagedSkills(conversationId, [])
  }

  /** Publishes a turn admission (`{ message, run }`) of the selected conversation. */
  function acceptTurn(conversationId: string, value: unknown) {
    applyAcceptedTurn({
      forceMessagesScrollToBottom, setMessages, setRuns, setPartialAssistant, setPartialReasoning,
      setToolCallStarts, setProviderProgress, setChannelError,
    }, conversationId, value)
  }

  /** Runs a draft that names a listed slash command; false sends the draft as a message. */
  function submitSlashCommand(conversationId: string, content: string,
    loaded: { conversationId: string; listing: CommandListing } | null): boolean {
    const decision = composerSubmission(
      content,
      loaded?.conversationId === conversationId ? loaded.listing : commandCatalog.latest(conversationId),
      visibleStagedAttachments.length,
    )
    if (decision.kind === 'message') return false
    // The draft is kept until acceptance, so a repeated submit must not run it twice.
    const running = commandSubmissionsRef.current.get(conversationId)
    if (running) {
      setChannelError('mutation', `${running.label} is still running. Wait for its reply or cancel it, then send this again.`, { conversationId })
      return true
    }
    if (decision.kind === 'attachments-staged') {
      setChannelError('mutation', `/${decision.name} is a command, and commands do not take attachments. Remove the staged files to run it.`, { conversationId })
    } else if (decision.kind === 'load-commands') {
      void loadCommandsAndSubmit(conversationId, content, decision.name)
    } else {
      void runSlashCommand(conversationId, content, decision.invocation)
    }
    return true
  }

  async function loadCommandsAndSubmit(conversationId: string, content: string, name: string) {
    commandSubmissionsRef.current.set(conversationId, { label: 'The command list', controller: new AbortController() })
    let listing: CommandListing
    try {
      listing = await commandCatalog.load(conversationId)
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId)
        setChannelError('mutation', `Slash commands could not be loaded, so /${name} was neither run nor sent. ${
          reason instanceof Error ? reason.message : 'Retry when the server is reachable.'}`, { conversationId })
      return
    } finally {
      commandSubmissionsRef.current.delete(conversationId)
    }
    // Decide for the draft that was submitted, never one edited or replaced meanwhile.
    if (selectedConversationIdRef.current === conversationId
        && composerDraft(composerSessionRef.current.drafts, conversationId) === content)
      stableSubmitComposer({ conversationId, listing })
  }

  /** True once the server accepted the command. */
  async function runSlashCommand(conversationId: string, content: string, invocation: SlashCommandInvocation): Promise<boolean> {
    const explicitNavigationGeneration = explicitNavigationGenerationRef.current
    const label = `/${invocation.name}`
    let notice: CommandNotice | null = null
    let accepted = false
    // After a switch to another conversation the problem waits with this one's command results.
    const reportProblem = (text: string) => {
      if (selectedConversationIdRef.current === conversationId) setChannelError('mutation', text, { conversationId })
      else notice = { conversationId, tone: 'error', text, pending: false }
    }
    // Acceptance consumes the submitted draft, not text typed while the command ran.
    const consumeDraft = () => setComposerDrafts((current) => composerDraft(current, conversationId) === content
      ? setComposerDraft(current, conversationId, '')
      : current)
    const controller = new AbortController()
    commandSubmissionsRef.current.set(conversationId, { label, controller })
    setChannelError('mutation', null)
    setCommandNotice(conversationId, () => ({ conversationId, tone: 'info', text: `Running ${label}…`, pending: true }))
    try {
      const value = await api<unknown>(
        commandExecutionPath(conversationId),
        { ...jsonRequest(commandExecutionRequest(invocation, createRequestId(), resumeRuns[conversationId])), signal: controller.signal },
      )
      accepted = true
      consumeDraft()
      let result: CommandResult
      try { result = decodeCommandResult(value) } catch {
        reportProblem(`${label} was accepted, but the server returned an invalid result. Reload Harness to see its effect; do not run it again.`)
        return accepted
      }
      if (result.conversation?.id === conversationId) directory.put(result.conversation)
      if (result.command === 'mcp') setMcpRefreshKey(key => key + 1)
      if (result.disposition === 'command_compaction_started') watchManualCompaction(conversationId)
      if (result.outcome === 'conversation' && result.conversation) {
        directory.put(result.conversation)
        openCreatedConversation(explicitNavigationGeneration, result.conversation.id)
      } else if (result.outcome === 'turn' && selectedConversationIdRef.current === conversationId) {
        acceptTurn(conversationId, result.turn)
      }
      notice = commandResultNotice(conversationId, result, invocation)
    } catch (reason) {
      if (reason instanceof AcknowledgedResponseError) {
        accepted = true
        consumeDraft()
      }
      // Cancelled by the user: the draft stays for another try. A command the server had already finished keeps its effect.
      if (controller.signal.aborted) notice = { conversationId, tone: 'info', pending: false,
        text: `${label} was cancelled. If it had already finished on the server, its effect stays.` }
      else reportProblem(reason instanceof AcknowledgedResponseError
        ? `${label} was accepted, but its response could not be read. Reload Harness to see its effect; do not run it again.`
        : reason instanceof Error ? reason.message : `${label} could not be run.`)
    } finally {
      commandSubmissionsRef.current.delete(conversationId)
      setCommandNotice(conversationId, (current) => current?.pending ? notice : current)
    }
    return accepted
  }

  function compactConversation() {
    const conversationId = selectedConversationId
    if (!conversationId || selectionInFlight() || conversationContextEmpty || manualCompacting || activeRun || pendingCompaction || queueBlocksIdleActions) return
    setChannelError('mutation', null)
    setManualCompactions((current) => new Set(current).add(conversationId))
    // The only success is 202: the compaction then runs in the background, and every refusal (409/503) is an error.
    void api<unknown>(
      `/api/conversations/${encodeURIComponent(conversationId)}/compactions`,
      { method: 'POST' },
    ).then(() => watchManualCompaction(conversationId), (reason: unknown) => {
      endManualCompaction(conversationId)
      setChannelError('mutation', reason instanceof Error ? reason.message : 'Could not compact conversation context.', { conversationId })
    })
  }

  const endManualCompaction = (conversationId: string) => setManualCompactions((current) => {
    if (!current.has(conversationId)) return current
    const next = new Set(current)
    next.delete(conversationId)
    return next
  })

  /** Holds "Compacting…" (and the queue) until the admitted compaction ends, then says so when it left no summary. */
  function watchManualCompaction(conversationId: string) {
    setManualCompactions((current) => current.has(conversationId) ? current : new Set(current).add(conversationId))
    const signal = manualCompactionWatchRef.current.signal
    void awaitManualCompaction(() => api<unknown>(manualCompactionPath(conversationId), { signal }),
      (milliseconds) => new Promise((resolve) => window.setTimeout(resolve, milliseconds)), signal).then((outcome) => {
      if (signal.aborted) return
      endManualCompaction(conversationId)
      const notice = manualCompactionNotice(outcome)
      if (notice) setCommandNotice(conversationId, (current) => current?.pending ? current : { conversationId, pending: false, ...notice })
    })
  }

  function clearConversationContext() {
    const conversationId = selectedConversationId
    if (!conversationId || selectionInFlight() || conversationContextEmpty || clearingContext || manualCompacting || activeRun || pendingCompaction || queueBlocksIdleActions) return
    setClearingContext(true)
    setChannelError('mutation', null)
    // Success needs nothing here: the durable-state event reloads the compaction projection. Keeping the
    // transcript intact is intentional; only its model-visible boundary moves.
    void api<{ status: string }>(
      `/api/conversations/${encodeURIComponent(conversationId)}/context-reset`,
      { method: 'POST' },
    ).catch((reason: unknown) => {
      setChannelError('mutation', reason instanceof Error ? reason.message : 'Could not clear conversation context.', { conversationId })
    }).finally(() => {
      setClearingContext(false)
    })
  }

  useEffect(() => dispatchQueuedHead({
    selectedConversationId, loadingMessages: loadingMessages || !conversationObserved, activeRun, latestRun, runs, olderRunsOmitted: hasOlderHistory, queuedTurns: localQueuedTurns,
    pendingCompaction: Boolean(pendingCompaction) || manualCompacting,
    onQueued: applyServerQueuedTurn,
    onSending: (turnId) => setSending(turnId === null ? null : { turnId, newestMessageId: messages.at(-1)?.id ?? null }),
    onQuestionAnswered: questionSettled,
    dispatchingConversationIdsRef, selectedConversationIdRef, api, forceMessagesScrollToBottom,
    setQueuedTurnsByConversation, setMessages, setRuns, setPartialAssistant, setPartialReasoning,
    setToolCallStarts, setProviderProgress, setChannelError,
  }), [activeRun, latestRun, loadingMessages, conversationObserved, localQueuedTurns, runs, hasOlderHistory, selectedConversationId, Boolean(pendingCompaction) || manualCompacting])

  /** An entry the server accepted or changed, shown until the next live state lists it. */
  function applyServerQueuedTurn(conversationId: string, entry: ServerQueuedTurn) {
    // A later live read may already have edited, promoted or removed this
    // entry. Only fill the original snapshot until the next live read.
    setServerQueue((current) => current === serverQueue && current.conversationId === conversationId
      ? { ...current, entries: withServerEntry(current.entries, entry) } : current)
  }

  const dropServerQueuedTurn = (conversationId: string, matches: (entry: ServerQueuedTurn) => boolean) =>
    setServerQueue((current) => current.conversationId === conversationId && current.entries.some(matches)
      ? { ...current, entries: current.entries.filter((entry) => !matches(entry)) } : current)

  const setServerQueuedTurnBusy = (entryId: string, label: string | null) => setServerQueueBusy((current) => {
    const next = new Map(current)
    if (label === null) next.delete(entryId)
    else next.set(entryId, label)
    return next.size === 0 ? EMPTY_SERVER_QUEUE_BUSY : next
  })

  /** Each action stays bound to the row shown when editing or confirming.
   * Neither a refusal nor a lost receipt consumes the person's edit. */
  async function changeServerQueuedTurn(conversationId: string, turn: QueuedTurn, content?: string) {
    const entryId = turn.serverEntryId
    if (!entryId || queueWrites.current.has(entryId)) return
    const deleting = content === undefined
    const edit = editingQueuedTurn?.conversationId === conversationId
      && editingQueuedTurn.original.serverEntryId === entryId ? editingQueuedTurn : null
    queueWrites.current.add(entryId)
    setServerQueuedTurnBusy(entryId, deleting ? 'Deleting' : 'Saving')
    setChannelError('mutation', null)
    try {
      const path = serverQueuePath(conversationId, turn)
      if (deleting) {
        const result = await api<unknown>(path, { method: 'DELETE' })
        dropServerQueuedTurn(conversationId, entry => entry.id === entryId)
        removeQueuedAttachments(conversationId, decodeQueueDeletion(result, turn.attachmentIds ?? []))
      } else {
        const entry = decodeServerQueuedTurn(await api<unknown>(path, jsonRequest({ content }, 'PUT')))
        if (entry.id !== entryId || entry.requestId !== turn.id)
          throw new Error('The queue returned a different message. Refresh before changing it again.')
        setServerQueue(current => current.conversationId === conversationId
          ? { ...current, entries: applyQueueEdit(current.entries, turn, entry) } : current)
      }
      if (edit) {
        setComposerDrafts(current => composerDraft(current, conversationId) === messageContent
          ? setComposerDraft(current, conversationId, '') : current)
        setEditingQueuedTurn(current => current === edit ? null : current)
      }
    } catch (reason) {
      const gone = reason instanceof ApiError && reason.status === 404 && reason.code === 'queue_entry_gone'
      const changed = reason instanceof ApiError && reason.status === 409 && reason.code === 'queue_entry_changed'
      if (gone) dropServerQueuedTurn(conversationId, entry => entry.id === entryId)
      if (edit && (gone || changed)) setRejectedEdit(edit)
      setChannelError('mutation', gone ? QUEUE_ENTRY_GONE
        : reason instanceof Error ? reason.message : 'The queued message could not be changed.', { conversationId })
    } finally {
      queueWrites.current.delete(entryId)
      setServerQueuedTurnBusy(entryId, null)
    }
  }

  function retryFailedQueuedTurn() {
    if (!selectedConversationId || !failedQueuedTurn || queuedHeadDispatching(selectedConversationId, failedQueuedTurn.id)) return
    if (failedQueuedTurn.steerRunId) {
      void steerQueuedTurn(failedQueuedTurn, failedQueuedTurn.steerRunId)
      return
    }
    const conversationId = selectedConversationId
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: updateQueuedTurn(
        current[conversationId] ?? [],
        failedQueuedTurn.id,
        (turn) => transitionQueuedTurn({ ...turn, ...(!turn.answerToQuestionId && !turn.resumeRunId && resumeRuns[conversationId] ? { resumeRunId: resumeRuns[conversationId] } : {}) }, 'pending'),
      ),
    }))
    setChannelError('mutation', null)
  }

  // dispatchQueuedHead takes its guard synchronously, before the head's 'dispatching' phase
  // renders: a click handled with the previous commit's queue must not discard or edit it.
  const queuedHeadDispatching = (conversationId: string, turnId: string) =>
    dispatchingConversationIdsRef.current.has(conversationId)
    && queuedTurnsByConversation[conversationId]?.[0]?.id === turnId

  function discardQueuedTurn(reviewed: QueuedTurn) {
    if (!selectedConversationId) return
    const conversationId = selectedConversationId
    const turnId = reviewed.id
    if (queuedHeadDispatching(conversationId, turnId)) return
    const listed = queuedTurns.find((turn) => turn.id === turnId)
    if (!listed || listed.busyLabel || listed.phase === 'dispatching' || listed.serverEntryId !== reviewed.serverEntryId
      || listed.queueVersion !== reviewed.queueVersion || (!listed.serverEntryId && listed !== reviewed)) {
      setChannelError('mutation', 'The queued message changed. Review the queue before deleting it.', { conversationId })
      return
    }
    if (listed.serverEntryId) {
      if (editingServerEntryId === listed.serverEntryId && queuedEditProblem) return
      void changeServerQueuedTurn(conversationId, reviewed)
      return
    }
    const discarded = (queuedTurnsByConversation[conversationId] ?? [])
      .find((turn) => turn.id === turnId)
    if (editingQueuedTurn?.conversationId === conversationId
        && editingQueuedTurn.original.id === turnId) {
      setComposerDrafts((current) => setComposerDraft(current, conversationId, ''))
      setEditingQueuedTurn(null)
    }
    setQueuedTurnsByConversation((current) => {
      const queue = current[conversationId] ?? []
      const remaining = removeLocalQueuedTurn(queue, turnId)
      if (remaining === queue) return current
      if (remaining.length === 0) {
        const { [conversationId]: _removed, ...rest } = current
        return rest
      }
      return { ...current, [conversationId]: remaining }
    })
    removeQueuedAttachments(conversationId, discarded?.attachmentIds ?? [])
  }

  /** Removes the staged files of a queued message that was deleted. */
  function removeQueuedAttachments(conversationId: string, attachmentIds: string[]) {
    if (attachmentIds.length > 0) void Promise.allSettled(
      attachmentIds.map((attachmentId) => api<void>(
        `/api/conversations/${encodeURIComponent(conversationId)}/attachments/${encodeURIComponent(attachmentId)}`,
        { method: 'DELETE' },
      )),
    ).then((outcomes) => {
      const failed = outcomes.filter((item): item is PromiseRejectedResult => item.status === 'rejected')
      if (failed.length === 0) return
      if (selectedConversationIdRef.current === conversationId) {
        setAttachmentError(
          'The queued turn was removed, but one or more file removals did not complete. ' +
          failed.map(item => item.reason instanceof Error ? item.reason.message : 'Removal status is unavailable.').join(' '),
        )
      }
    })
  }

  // Edit and resend (turnEdit.ts): the draft becomes the message text; sending rewinds to just
  // before that turn and admits the edited text in one request.
  function beginSentTurnEdit(message: Message) {
    const conversationId = selectedConversationId
    if (!conversationId || message.conversationId !== conversationId || !isEditableTurnMessage(message)) return
    if (activeRun || pendingCompaction || queueBlocksIdleActions || editingQueuedTurn || sendingTurnEdit) {
      setChannelError('mutation', 'Wait for the conversation to finish (and its queued messages to be sent) before editing a message.',
        { conversationId })
      return
    }
    if (stagedAttachments.length > 0) {
      setChannelError('mutation', 'Send or remove the staged files before editing a message.', { conversationId })
      return
    }
    focusEditedDraft.current = conversationId
    const previousDraft = editingTurn?.conversationId === conversationId ? editingTurn.previousDraft : messageContent
    // One edit at a time: an edit left open in another conversation ends, and that conversation gets its draft back.
    if (editingTurn && editingTurn.conversationId !== conversationId) {
      const abandoned = editingTurn
      restoreSkillsAfterEdit(abandoned.conversationId)
      setComposerDrafts((current) => setComposerDraft(current, abandoned.conversationId, abandoned.previousDraft))
    }
    // A coding conversation (one with a project) also restores its files; the conversation says which it is.
    const previousSkills = editingTurn?.conversationId === conversationId ? editingTurn.previousSkills : stagedSkills
    setEditingTurn({ ...beginTurnEdit(message, messages, previousDraft, createRequestId(),
      selectedConversation ? selectedConversation.projectId !== null : null),
      ...(previousSkills?.length ? { previousSkills } : {}) })
    const offered = editedTurnSkills(message.skills)
    setStagedSkills(conversationId, offered.staged)
    setEditSkillNote(offered.note === null ? null : { conversationId, text: offered.note })
    setComposerDrafts((current) => setComposerDraft(current, conversationId, message.content))
    setChannelError('mutation', null)
  }

  function cancelSentTurnEdit(requestId: string) {
    if (!active || editingTurn?.requestId !== requestId || editingTurn.conversationId !== selectedConversationId
        || sendingTurnEdit || sentEditPending.current) return
    const { conversationId, previousDraft } = editingTurn
    focusEditedDraft.current = conversationId
    setComposerDrafts((current) => setComposerDraft(current, conversationId, previousDraft))
    setEditingTurn(null)
    restoreSkillsAfterEdit(conversationId)
  }

  async function sendTurnEdit(edit: TurnEdit, content: string) {
    const conversationId = edit.conversationId
    if (sentEditPending.current || sendingTurnEdit || !content.trim()) return
    sentEditPending.current = true
    setSendingTurnEdit(true)
    setChannelError('mutation', null)
    const sentSkills = stagedSkillsByConversation[conversationId] ?? []
    const finishEdit = () => {
      if (composerSessionRef.current.sentEdit?.requestId !== edit.requestId) return
      setComposerDrafts((current) => composerDraft(current, conversationId) === content
        ? setComposerDraft(current, conversationId, edit.previousDraft) : current)
      setEditingTurn((current) => current?.requestId === edit.requestId ? null : current)
      restoreSkillsAfterEdit(conversationId)
    }
    try {
      // The same requestId on every attempt: a retried edit is admitted at most once.
      const skillIds = sentSkills.map((skill) => skill.id)
      const value = await retryWhileSettling(() => api<unknown>(turnEditPath(conversationId),
        jsonRequest(turnEditRequest(edit, content, skillIds))), turnEditRetriesRef.current.signal)
      finishEdit()
      if (selectedConversationIdRef.current === conversationId)
        acceptTurn(conversationId, value)
    } catch (reason) {
      if (reason instanceof AcknowledgedResponseError) finishEdit()
      setChannelError('mutation', reason instanceof AcknowledgedResponseError
        ? 'The edited message was accepted, but the response could not be read. Reload Harness to see it; do not send it again.'
        : skillRefusalText(reason, sentSkills) ?? (reason instanceof Error ? reason.message : 'The edited message could not be sent.'), { conversationId })
    } finally {
      sentEditPending.current = false
      setSendingTurnEdit(false)
    }
  }

  function beginQueuedTurnEdit(turn: QueuedTurn) {
    const conversationId = selectedConversationId
    if (!conversationId || turn.phase === 'dispatching' || turn.busyLabel || queuedHeadDispatching(conversationId, turn.id)) return
    if (turn.steerRunId) {
      setChannelError(
        'mutation',
        'Resolve or delete this ambiguous steering attempt before editing it.',
        { conversationId },
      )
      return
    }
    if (editingQueuedTurn || editingTurn) {
      setChannelError(
        'mutation',
        'Finish or cancel the message edit already in progress.',
        { conversationId },
      )
      return
    }
    if (messageContent.trim() || stagedAttachments.length > 0) {
      setChannelError(
        'mutation',
        'Queue or clear the current draft before editing a queued message.',
        { conversationId },
      )
      return
    }
    focusEditedDraft.current = conversationId
    setEditingQueuedTurn({ conversationId, original: turn })
    // A server entry is marked as being edited in the composed list only; this tab's own turn keeps the phase.
    if (!turn.serverEntryId) setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: updateQueuedTurn(
        current[conversationId] ?? [], turn.id,
        (item) => ({ ...item, phase: 'editing' }),
      ),
    }))
    setComposerDrafts((current) => setComposerDraft(current, conversationId, turn.content))
    setChannelError('mutation', null)
  }

  function cancelQueuedTurnEdit(keepDraft = false) {
    if (!editingQueuedTurn || queuedEditBusy || editingQueuedTurn.conversationId !== selectedConversationId) return
    const { conversationId, original } = editingQueuedTurn
    focusEditedDraft.current = conversationId
    if (!original.serverEntryId) setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: updateQueuedTurn(
        current[conversationId] ?? [], original.id,
        (turn) => turn.phase === 'editing' ? original : turn,
      ),
    }))
    if (!keepDraft) setComposerDrafts((current) => setComposerDraft(current, conversationId, ''))
    setEditingQueuedTurn(null)
  }

  function steerQueuedHead(reviewed: QueuedTurn) {
    const conversationId = selectedConversationId
    const turn = queuedTurns[0]
    const run = activeRun
    if (!conversationId || !run || run.status !== 'running' || !turn
        || turn.id !== reviewed.id || turn.queueVersion !== reviewed.queueVersion || queuedHeadDispatching(conversationId, turn.id)
        || turn.phase === 'dispatching' || turn.phase === 'editing' || turn.busyLabel
        || turn.steerRunId || turn.answerToQuestionId || turn.resumeRunId || (turn.attachmentIds?.length ?? 0) > 0
        || steeringQueuedTurnId) return
    void steerQueuedTurn(turn, run.id)
  }

  // Takes back a message that the working agent has not got yet: it waits in the queue again, where it can be changed or removed.
  const takeBackSteering = useStableCallback(async (entryId: string) => {
    const conversationId = selectedConversationId
    if (!conversationId) return
    try {
      const entry = decodeServerQueuedTurn(await api<unknown>(
        `/api/conversations/${encodeURIComponent(conversationId)}/steering/${encodeURIComponent(entryId)}/take-back`, { method: 'POST' }))
      setPendingSteering((current) => current?.requestId === entry.requestId ? null : current)
      // Until the next live state: no longer waiting for the agent, but in the queue.
      setListedPendingSteering((current) => current && withoutWaiting(current, entryId))
      applyServerQueuedTurn(conversationId, entry)
      setChannelError('mutation', null, { conversationId })
    } catch (reason) {
      setChannelError('mutation', reason instanceof Error ? reason.message : 'The message could not be taken back.', { conversationId })
    }
  })

  async function steerQueuedTurn(turn: QueuedTurn, runId: string) {
    const conversationId = selectedConversationId
    if (!conversationId || (queuedTurns[0]?.id !== turn.id && !turn.steerRunId)
        || turn.phase === 'dispatching' || turn.phase === 'editing'
        || turn.answerToQuestionId || turn.resumeRunId || (turn.attachmentIds?.length ?? 0) > 0 || steeringQueuedTurnId) return
    setSteeringQueuedTurnId(turn.id)
    // A server entry is steered through a copy this tab holds under the entry's request ID (it stands in for the
    // entry in the list, at the entry's place): the server turns that very entry into the steering request, and the
    // copy carries the attempt's outcome, a reload included, exactly as for a message this tab held itself. It joins
    // this tab's queue at the end, behind a send that may be in flight.
    setQueuedTurnsByConversation((current) => {
      const queue = current[conversationId] ?? []
      const held = queue.some((item) => item.id === turn.id) ? queue
        : [...queue, { id: turn.id, content: turn.content, ...(turn.skills?.length ? { skills: turn.skills } : {}),
          ...(turn.queueVersion ? { queueVersion: turn.queueVersion } : {}), phase: 'pending' as const }]
      return {
        ...current,
        [conversationId]: updateQueuedTurn(held, turn.id,
          (item) => transitionQueuedTurn(item, 'dispatching', undefined, undefined, runId)),
      }
    })
    try {
      const result = decodeSteerRunResponse(await api<unknown>(
        `/api/runs/${encodeURIComponent(runId)}/steer`,
        // A message not yet on the server queue carries its skills itself; a queued one keeps those it was queued with.
        jsonRequest({ content: turn.content, requestId: turn.id,
          ...(turn.queueVersion ? { expectedQueueVersion: turn.queueVersion } : {}),
          ...(turn.skills?.length ? { skillIds: turn.skills.map((skill) => skill.id) } : {}) }),
      ), turn.queueVersion !== undefined)
      let metricsRefreshError: string | null = null
      // A conditional restart can either leave the server in charge of
      // promotion or explicitly return ownership to this tab.
      if (result.disposition !== 'restart' || result.queueRetained) {
        setPendingSteering(result.disposition === 'pending'
          ? { runId, requestId: turn.id, content: turn.content, ...(turn.skills?.length ? { skills: turn.skills } : {}) } : null)
        if (!result.queueRetained) dropServerQueuedTurn(conversationId, (entry) => entry.requestId === turn.id)
        setQueuedTurnsByConversation((current) => ({
          ...current,
          [conversationId]: (current[conversationId] ?? []).filter((item) => item.id !== turn.id),
        }))
        try {
          // The steered run's messages and any newer: the run is the active one, inside the held window.
          const refreshed = decodeConversationMessages(await api<unknown>(
            historyListPath(conversationId, 'messages', { runId, runSequence: null })), conversationId)
          if (selectedConversationIdRef.current === conversationId)
            setMessages((current) => mergeOrdered(current, withinHistoryWindow(historyFloorRef.current ?? null,
              { messages: refreshed, reasoningMessages: [], runs: [], toolExecutions: [] }, conversationRowsRef.current.runs).messages))
        } catch { /* The durable SSE snapshot remains the fallback. */ }
      } else {
        setQueuedTurnsByConversation((current) => ({
          ...current,
          [conversationId]: updateQueuedTurn(
            current[conversationId] ?? [], turn.id,
            (item) => transitionQueuedTurn(item, 'pending'),
          ),
        }))
        try {
          const cancelled = await api<unknown>(`/api/runs/${encodeURIComponent(runId)}`)
            .then(decodeRunProviderMetrics)
          if (selectedConversationIdRef.current === conversationId)
            setRuns((current) => reconcileRuns(current, [cancelled]))
        } catch (reason) {
          // The restart is acknowledged; failed telemetry must not requeue its effects.
          if (reason instanceof RunProviderMetricsDecodeError) metricsRefreshError = reason.message
        }
      }
      setChannelError('mutation', metricsRefreshError, { conversationId })
    } catch (reason) {
      if (turn.queueVersion && reason instanceof ApiError && (
        reason.status === 404 && reason.code === 'queue_entry_gone'
        || reason.status === 409 && ['queue_entry_changed', 'run_terminal', 'transcript_limit'].includes(reason.code ?? '')
      )) {
        // The server rejected the conversion. Remove only the local shadow.
        // It must never become a new send, including after a reload.
        setQueuedTurnsByConversation(current => ({
          ...current,
          [conversationId]: (current[conversationId] ?? []).filter(item => item.id !== turn.id),
        }))
        if (reason.code === 'queue_entry_gone')
          dropServerQueuedTurn(conversationId, entry => entry.requestId === turn.id && entry.queueVersion === turn.queueVersion)
        setChannelError('mutation', reason.message, { conversationId })
        return
      }
      const sendAsNextTurn = reason instanceof ApiError
        && reason.status === 409
        && (reason.code === 'run_terminal' || reason.code === 'transcript_limit')
      setQueuedTurnsByConversation((current) => ({
        ...current,
        [conversationId]: updateQueuedTurn(
          current[conversationId] ?? [], turn.id,
          (item) => transitionQueuedTurn(
            item,
            sendAsNextTurn ? 'pending' : 'failed',
            undefined,
            sendAsNextTurn
              ? undefined
              : skillRefusalText(reason, turn.skills) ?? (reason instanceof Error ? reason.message : 'Could not steer the active run.'),
            sendAsNextTurn ? undefined : runId,
          ),
        ),
      }))
      try {
        const observed = await api<unknown>(`/api/runs/${encodeURIComponent(runId)}`)
          .then(decodeRunProviderMetrics)
        if (selectedConversationIdRef.current === conversationId)
          setRuns((current) => reconcileRuns(current, [observed]))
      } catch (refreshReason) {
        if (refreshReason instanceof RunProviderMetricsDecodeError && selectedConversationIdRef.current === conversationId)
          setChannelError('mutation', refreshReason.message, { conversationId })
      }
    } finally {
      setSteeringQueuedTurnId((current) => current === turn.id ? null : current)
    }
  }

  const questionStorage = useQuestionStorage()
  /** An open question was answered or dismissed: its card closes now, the list of open ones follows after its refresh. */
  function questionSettled(executionId: string) {
    setAnsweredQuestionIds((current) => new Set(current).add(executionId))
    removeQuestionDraft(questionStorage, executionId)
    invalidateAttention()
  }

  const dismissingQuestionsRef = useRef(new Set<string>())
  async function dismissQuestion(executionId: string) {
    // One request per question: a second click while it is out would be answered 404 after the first succeeded.
    if (!selectedConversationId || selectionInFlight() || dismissingQuestionsRef.current.has(executionId)) return
    const conversationId = selectedConversationId
    dismissingQuestionsRef.current.add(executionId)
    try {
      await api(`/api/conversations/${encodeURIComponent(conversationId)}/pending-question/${encodeURIComponent(executionId)}`, {
        method: 'DELETE',
      })
      questionSettled(executionId)
    } catch (error) {
      // Gone already (answered or dismissed in another tab): the same end state, not an error.
      if (error instanceof ApiError && error.status === 404) questionSettled(executionId)
      else setChannelError('mutation', error instanceof Error ? error.message : 'Could not dismiss the question.',
        { conversationId })
    } finally {
      dismissingQuestionsRef.current.delete(executionId)
    }
  }

  // A 2xx write whose returned conversation is malformed was still applied;
  // the error says so instead of reporting the write as failed.
  function decodeAcceptedConversation(value: unknown, conversationId: string, saved: string): Conversation {
    try {
      const conversation = decodeConversation(value)
      if (conversation.id === conversationId) return conversation
    } catch { /* reported below */ }
    throw new Error(`${saved}, but the server returned invalid conversation data. Reload Harness to verify it.`)
  }

  async function persistConversationProviderSelection(selection: ConversationProviderSelection) {
    if (!selectedConversation || conversationSelectionLocked) return
    const conversationId = selectedConversation.id
    const request = {
      generation: ++conversationSelectionGenerationRef.current,
      conversationId,
      providerId: selection.providerId,
    }
    conversationSelectionAbortRef.current?.abort()
    const controller = new AbortController()
    conversationSelectionRequestRef.current = request
    conversationSelectionAbortRef.current = controller
    setSwitchingProvider(true)
    setConversationProviderError(null)
    try {
      const updated = decodeAcceptedConversation(await api<unknown>(
        `/api/conversations/${encodeURIComponent(conversationId)}/provider-selection`,
        { ...jsonRequest(providerSelectionRequest(selection), 'PUT'), signal: controller.signal },
      ), conversationId, 'The selection was saved')
      if (!providerSelectionRequestIsCurrent(
        request,
        conversationSelectionRequestRef.current,
        selectedConversationIdRef.current,
      )) return
      directory.put(updated)
    } catch (error) {
      if (!controller.signal.aborted && providerSelectionRequestIsCurrent(
        request,
        conversationSelectionRequestRef.current,
        selectedConversationIdRef.current,
      )) {
        setConversationProviderError(error instanceof Error ? error.message : 'Conversation selection could not be saved.')
      }
    } finally {
      if (providerSelectionRequestIsCurrent(
        request,
        conversationSelectionRequestRef.current,
        selectedConversationIdRef.current,
      )) {
        conversationSelectionRequestRef.current = null
        conversationSelectionAbortRef.current = null
        setSwitchingProvider(false)
      }
    }
  }

  async function switchConversationProvider(providerId: string) {
    if (!selectedConversation || providerId === selectedConversation.providerId || conversationSelectionLocked) return
    const provider = enabledProviders.find((item) => item.id === providerId)
    if (!provider) return
    const conversationId = selectedConversation.id
    const request = {
      generation: ++conversationSelectionGenerationRef.current,
      conversationId,
      providerId,
    }
    conversationCatalogAbortRef.current?.abort()
    conversationCatalogAbortRef.current = null
    conversationCatalogRequestRef.current = null
    conversationSelectionAbortRef.current?.abort()
    const controller = new AbortController()
    conversationSelectionRequestRef.current = request
    conversationSelectionAbortRef.current = controller
    setSwitchingProvider(true)
    setConversationModelCatalogLoading(true)
    setConversationProviderError(null)
    try {
      const catalog = decodeProviderModelCatalog(await api<unknown>(
        `/api/providers/${encodeURIComponent(providerId)}/models?model=${encodeURIComponent(selectedConversation.selectedModel)}`,
        { signal: controller.signal },
      ))
      if (catalog.providerId !== providerId) {
        throw new Error('Provider model catalog returned for an unexpected provider.')
      }
      if (controller.signal.aborted || !providerSelectionRequestIsCurrent(
        request, conversationSelectionRequestRef.current, selectedConversationIdRef.current,
      )) return
      const selection = deriveProviderSelection(catalog, {
        providerId: selectedConversation.providerId,
        model: selectedConversation.selectedModel,
        reasoningEffort: selectedConversation.reasoningEffort,
      })
      if (!selection) {
        throw new Error(catalog.error ?? (catalog.availability === 'unavailable'
          ? 'Provider model catalog is unavailable.'
          : 'Provider returned no selectable models.'))
      }
      const updated = decodeAcceptedConversation(await api<unknown>(
        `/api/conversations/${encodeURIComponent(conversationId)}/provider-selection`,
        { ...jsonRequest(providerSelectionRequest(selection), 'PUT'), signal: controller.signal },
      ), conversationId, 'The selection was saved')
      if (!providerSelectionRequestIsCurrent(
        request,
        conversationSelectionRequestRef.current,
        selectedConversationIdRef.current,
      )) return
      setConversationModelCatalog(catalog)
      directory.put(updated)
    } catch (error) {
      if (!controller.signal.aborted && providerSelectionRequestIsCurrent(
        request,
        conversationSelectionRequestRef.current,
        selectedConversationIdRef.current,
      )) {
        setConversationProviderError(error instanceof Error ? error.message : 'Provider could not be switched.')
      }
    } finally {
      if (providerSelectionRequestIsCurrent(
        request,
        conversationSelectionRequestRef.current,
        selectedConversationIdRef.current,
      )) {
        conversationSelectionRequestRef.current = null
        conversationSelectionAbortRef.current = null
        setSwitchingProvider(false)
        setConversationModelCatalogLoading(false)
      }
    }
  }

  function switchConversationModel(modelId: string) {
    if (!selectedConversation || !conversationModelCatalog || conversationSelectionLocked) return
    const selection = selectionForModel(conversationModelCatalog, modelId)
    if (selection) void persistConversationProviderSelection(selection)
  }

  function switchConversationReasoning(reasoningEffort: string) {
    if (!selectedConversation || !selectedConversationModel || conversationSelectionLocked) return
    const selection = {
      providerId: selectedConversation.providerId,
      model: selectedConversationModel.id,
      reasoningEffort: reasoningEffort || null,
    }
    if (selection.reasoningEffort !== null
        && !selectedConversationModel.supportedReasoningEfforts?.includes(selection.reasoningEffort)) return
    void persistConversationProviderSelection(selection)
  }

  const stableReloadConversation = useStableCallback(reloadConversation)
  // The goal's buttons send what /goal in the message box would; the draft there stays.
  const runGoalCommand = useStableCallback(async (argument: string) => selectedConversationId !== null
    && !commandSubmissionsRef.current.has(selectedConversationId)
    && await runSlashCommand(selectedConversationId, '', { name: 'goal', arguments: argument }))
  const providerEdited = useStableCallback((providerId: string) => {
    if (selectedConversation?.providerId === providerId) setCatalogRevision(value => value + 1)
  })
  // The shell clears the selected conversation's state in the same commit that
  // changes or removes the agent selection, before the new list loads.
  const stableResetConversationState = useStableCallback(clearConversationState)
  // Changes made elsewhere while Chat is hidden cost no reads: its projects are read when it is shown again.
  const staleProjects = useRef<ReadonlySet<string> | 'all' | null>(null)
  const rereadProjects = useStableCallback((projectIds: readonly string[] | null) => {
    if (codingProjects.projects === null) return
    codingProjects.reloadProjects()
    for (const projectId of projectIds ?? Object.keys(codingProjects.conversations))
      if (codingProjects.conversations[projectId]) codingProjects.reloadConversations(projectId)
  })
  const stableProjectsChangedElsewhere = useStableCallback((projectIds: readonly string[] | null) => {
    if (active) { rereadProjects(projectIds); return }
    const stale = staleProjects.current
    staleProjects.current = projectIds === null || stale === 'all' ? 'all' : new Set([...stale ?? [], ...projectIds])
  })
  useEffect(() => {
    const stale = staleProjects.current
    if (!active || stale === null) return
    staleProjects.current = null
    rereadProjects(stale === 'all' ? null : [...stale])
  }, [active, rereadProjects])
  const stableListedCodingConversation = useStableCallback((conversationId: string) => {
    for (const [projectId, list] of Object.entries(codingProjects.conversations)) {
      const row = list.status === 'loaded' ? list.value.find((item) => item.conversationId === conversationId) : undefined
      if (row) return { projectId, title: row.title ?? '' }
    }
    return null
  })
  const stableProjectActivity = useStableCallback((projectId: string, at: string, started: string | null) => {
    codingProjects.stampProject(projectId, at)
    if (started) codingProjects.markWorking(projectId, started, at)
  })
  const stableProjectOrderChanged = useStableCallback((list: string, placed: { id: string; position: number } | null) => {
    const rows = list === PROJECTS_LIST ? codingProjects.projects : codingProjects.conversations[list]
    if (placed && rows?.status === 'loaded' && hasOwnOrder(rows.value)) codingProjects.placeRows(list, new Map([[placed.id, placed.position]]))
    else stableProjectsChangedElsewhere(list === PROJECTS_LIST ? [] : [list])
  })
  const stableTurnEnded = useStableCallback((conversationId: string) => {
    // The selected conversation's row follows its live state (ProjectSection.tsx).
    const projectId = conversationId === selectedConversationId ? null : stableListedCodingConversation(conversationId)?.projectId
    if (!projectId) return
    if (active) codingProjects.reloadConversations(projectId)
    else stableProjectsChangedElsewhere([projectId])
  })
  const stableConversationsDeletedElsewhere = useStableCallback((ids: readonly string[]) => {
    const shown = selectedConversationIdRef.current
    // The neighbour is chosen among the chats that remain; the list on screen still has the deleted ones.
    const next = shown !== null && ids.includes(shown)
      ? chatAfterDelete(shownChats.filter((item) => item.id === shown || !ids.includes(item.id)), shown)
      : undefined
    forgetDeletedConversations(ids)
    if (next !== undefined) showAfterDeletedConversation(next)
  })
  const stableDiscardPendingAttachments = useStableCallback((conversationId: string) => {
    if (pendingAttachmentBatchRef.current?.conversationId === conversationId) discardAttachmentBatch()
  })
  // A phone can still be showing the list after a palette selection, a
  // notification or a successful New conversation. The shell calls this
  // handoff once the conversation is the selected one.
  const [contentRevision, setContentRevision] = useState(0)
  const focusComposerFor = useRef<string | null>(null)
  const revealConversation = useCallback((createdId?: string) => {
    focusComposerFor.current = createdId ?? null
    setContentRevision(value => value + 1)
  }, [])
  useLayoutEffect(() => {
    const created = focusComposerFor.current
    if (!created) return
    focusComposerFor.current = null
    if (!active || selectedConversationId !== created) return
    const focused = document.activeElement
    if (!focused || focused === document.body || focused.id === 'workspace' || focused.closest('.workspace-pane-switch, .rail-new, .message-branch'))
      document.getElementById('message')?.focus()
  }, [active, contentRevision, selectedConversationId])

  const stableNewConversation = useStableCallback(newConversation)
  const startNewConversation = useCallback(() => stableNewConversation(), [stableNewConversation])
  const newProject = useCallback(() => setChatDialog({ kind: 'create-project' }), [])
  useImperativeHandle(ref, () => ({
    reloadConversation: stableReloadConversation,
    providerEdited,
    revealConversation,
    resetConversationState: stableResetConversationState,
    conversationsDeletedElsewhere: stableConversationsDeletedElsewhere,
    listedCodingConversation: stableListedCodingConversation,
    projectsChangedElsewhere: stableProjectsChangedElsewhere,
    projectActivity: stableProjectActivity,
    projectOrderChanged: stableProjectOrderChanged,
    turnEnded: stableTurnEnded,
    discardPendingAttachments: stableDiscardPendingAttachments,
    setContextEstimate: (value: null) => setContextEstimate(value),
    showSubagent: (parentConversationId: string, conversationId: string) =>
      setViewedSubagent({ parentConversationId, conversationId, subagent: null }),
    newConversation: stableNewConversation,
    newProject,
    channelChatterChanged: (change: ChatterChange) => chatterSignals.emit(change),
  }), [chatterSignals, stableProjectActivity, newProject, stableNewConversation, stableReloadConversation, providerEdited, revealConversation, stableResetConversationState, stableConversationsDeletedElsewhere, stableListedCodingConversation, stableProjectsChangedElsewhere, stableTurnEnded, stableDiscardPendingAttachments])

  // Identity-stable handlers keep the memoized rail, transcript, composer and
  // inspector from re-rendering when only unrelated chat state changes.
  const stableUpdateConversation = useStableCallback(updateConversation)
  // The press on a conversation begins its reads; the click that follows opens it and takes them.
  const pressConversation = useStableCallback((conversationId: string) => {
    if (conversationId !== selectedConversationId) pressedConversation(conversationId, knownConversations.find(conversationId)?.floor)
  })
  const pressCodingConversation = useStableCallback((conversationId: string) => {
    CodingBar.prepare()
    pressConversation(conversationId)
  })
  const stableEditConversationTitle = useStableCallback((title: string) => {
    conversationTitleDraftGenerationRef.current += 1
    setEditConversationTitle(title)
    setConversationEditStatus(null)
  })
  const stableDeleteConversation = useStableCallback(() => void deleteConversation())
  const stableAnswerQuestion = useStableCallback(answerQuestion)
  const stableDismissQuestion = useStableCallback(dismissQuestion)
  // A Plan-mode question asking to switch to Build (ask_user intent request_build_mode): one
  // control switches the mode, then answers the question so the agent continues in Build mode.
  const buildRequestId = selectedCoding?.buildRequested?.questionId ?? null
  const switchToBuild = useStableCallback(async (questionId: string) => {
    if (selectionInFlight() || switchingToBuild || !openQuestionIds.has(questionId) || queuedQuestionIds.has(questionId)
        || dismissingQuestionsRef.current.has(questionId)) return
    if (await codingSession.setMode('build'))
      stableAnswerQuestion(questionId, 'Switched to Build mode. Go ahead and make the planned changes.')
  })
  const buildQuestionAction = useMemo((): QuestionAction | null => buildRequestId && codingSession.mode?.mode === 'plan' ? {
    questionId: buildRequestId, label: 'Switch to Build and approve', busy: switchingToBuild,
    detail: 'Approves the plan and starts work in Build mode. Send answer sends only your answer and keeps Plan mode.',
    run: () => void switchToBuild(buildRequestId),
  } : null, [buildRequestId, codingSession.mode?.mode, switchToBuild, switchingToBuild])
  const stablePostMessage = useStableCallback(postMessage)
  const stableSubmitComposer = useStableCallback(submitComposer)
  useEffect(() => {
    const submitted = submitWithScopesRef.current
    if (!submitted || !currentExecutionScopes && !currentExecutionScopeRead?.error && submitted.conversationId === selectedConversationId) return
    submitWithScopesRef.current = null
    if (currentExecutionScopes?.conversationId === submitted.conversationId
        && composerDraft(composerSessionRef.current.drafts, submitted.conversationId) === submitted.content) stableSubmitComposer(null)
  }, [selectedConversationId, currentExecutionScopes, currentExecutionScopeRead])
  const stableCancelQueuedTurnEdit = useStableCallback(cancelQueuedTurnEdit)
  const stableUploadAttachments = useStableCallback(uploadAttachments)
  const stableAttachShownFile = useStableCallback(attachShownFile)
  const dropShownFile = useStableCallback((file: AttachableFile) => void attachShownFile(file).then(problem => { if (problem) setAttachmentAdmissionError(problem) }))
  const stableRemoveStagedAttachment = useStableCallback(removeStagedAttachment)
  const stableAttachSkill = useStableCallback((skill: SkillChip) => {
    if (selectedConversationId) setStagedSkills(selectedConversationId, withSkill(stagedSkills, skill))
  })
  const stableRemoveStagedSkill = useStableCallback((skillId: string) => {
    if (selectedConversationId) setStagedSkills(selectedConversationId, stagedSkills.filter((skill) => skill.id !== skillId))
  })
  const stableRetryFailedQueuedTurn = useStableCallback(retryFailedQueuedTurn)
  const stableSteerQueuedHead = useStableCallback(steerQueuedHead)
  const stableBeginQueuedTurnEdit = useStableCallback(beginQueuedTurnEdit)
  const replaceSentTurnEdit = useStableCallback((messageId: string, requestId: string) => {
    // Recheck ownership and the current message after the confirmation.
    if (!active || editingTurn?.requestId !== requestId) return
    const message = messages.find(item => item.id === messageId)
    if (message) beginSentTurnEdit(message)
  })
  const stableBeginSentTurnEdit = useStableCallback((message: Message) => {
    if (!editingTurn) beginSentTurnEdit(message)
    else if (editingTurn.messageId === message.id && editingTurn.conversationId === message.conversationId)
      document.getElementById('message')?.focus()
    else replaceEdit.confirmDiscard(true, () => replaceSentTurnEdit(message.id, editingTurn.requestId))
  })
  const discardSentEdit = useStableCallback(cancelSentTurnEdit)
  const stableCancelSentTurnEdit = useStableCallback(() => {
    if (!editedTurn || sendingTurnEdit) return
    const original = messages.find(message => message.id === editedTurn.messageId)
    const skills = editedTurnSkills(original?.skills).staged
    const dirty = !original || messageContent !== original.content || skills.length !== stagedSkills.length
      || skills.some((skill, index) => skill.id !== stagedSkills[index]?.id)
    replaceEdit.confirmDiscard(dirty, () => discardSentEdit(editedTurn.requestId))
  })
  const stableDiscardQueuedTurn = useStableCallback(discardQueuedTurn)
  const stableClearConversationContext = useStableCallback(clearConversationContext)
  const stableCompactConversation = useStableCallback(compactConversation)
  const stableCancelExecJob = useStableCallback((job: ExecJob) => { void cancelExecJob(job) })
  const stableSettleExecJob = useStableCallback((job: ExecJob) => { void settleExecJob(job) })
  const stableCancelMovedCommand = useStableCallback((id: string) => { void cancelExecJob({ id }) })
  const backgroundCommands = useMemo((): BackgroundCommandActions | null => selectedConversationId === null ? null : {
    conversationId: selectedConversationId, cancel: stableCancelMovedCommand, cancellingJobId: cancellingExecJobId,
    notice: execJobNotice?.conversationId === selectedConversationId ? execJobNotice : null,
  }, [cancellingExecJobId, execJobNotice, selectedConversationId, stableCancelMovedCommand])
  const toggleExecJobs = useStableCallback(() => setExecJobsOpen((open) => !open))
  // Nothing to summarize or clear while history is unknown or the conversation is empty.
  const conversationContextEmpty = loadingMessages || (messages.length === 0 && reasoningMessages.length === 0
    && toolExecutions.length === 0 && compactions.length === 0 && !hasOlderHistory)

  // Projects and coding conversations ---------------------------------------------------------
  const openCodingConversation = useCallback((conversation: CodingConversation) => openConversation(conversation.conversationId), [openConversation])
  const codingConversationCreated = useStableCallback((
    owner: Extract<ChatDialog, { kind: 'new-conversation' }>,
    explicitNavigationGeneration: number,
    result: CodingConversationCreated | null,
  ) => {
    // The project still gained a branch even if the user went elsewhere while the POST was in flight.
    codingProjects.reloadConversations(owner.project.id)
    if (!result) {
      setChannelError('mutation', `The conversation was created, but its details could not be confirmed. Check the conversation list in “${owner.project.name}” before creating another.`)
      return
    }
    if (owner !== chatDialog || !active || explicitNavigationGeneration !== explicitNavigationGenerationRef.current) return
    setCodingNotice(result.worktreeError ? { tone: 'warning', details: [],
      text: `The conversation was created, but its worktree is not ready: ${result.worktreeError} Harness retries before the first turn.` } : null)
    openCreatedConversation(explicitNavigationGeneration, result.conversation.conversationId)
  })
  const openProjectSettings = useStableCallback((project: CodingProject, tab: ProjectSettingsTab = 'general') =>
    setChatDialog({ kind: 'settings', projectId: project.id, tab }))
  const openNewCodingConversation = useStableCallback((project: CodingProject) => {
    if (!execution.checking && !execution.unsupported) setChatDialog({ kind: 'new-conversation', project, fork: null })
  })
  const forkCodingConversation = useStableCallback((checkpoint: CodingCheckpoint) => {
    if (codingProject) setChatDialog({ kind: 'new-conversation', project: codingProject,
      fork: { checkpoint, conversationTitle: selectedConversation?.title ?? 'this conversation' } })
  })
  const openCodingBarSettings = useStableCallback((tab: ProjectSettingsTab) => { if (codingProject) openProjectSettings(codingProject, tab) })
  const prepareCodingMessage = useStableCallback((text: string) => {
    const conversationId = selectedConversationIdRef.current
    if (!conversationId) return
    setComposerDrafts((current) => setComposerDraft(current, conversationId, withPreparedMessage(composerDraft(current, conversationId), text)))
    document.querySelector<HTMLTextAreaElement>('.message-form textarea')?.focus()
  })
  const toggleCodingInspector = useStableCallback(() => setCodingInspector(current => ({ ...current, open: !current.open })))
  const setCodingInspectorTab = useStableCallback((tab: CodingInspectorTab) => setCodingInspector(current => ({ ...current, tab })))
  const [revealedProjectId, setRevealedProjectId] = useState<string | null>(null)
  // Where an open inspector replaces the conversation (styles.css, 900px), choosing another
  // conversation shows that conversation rather than its inspector.
  useEffect(() => {
    if (typeof window.matchMedia === 'function' && window.matchMedia('(max-width: 900px)').matches)
      setCodingInspector(current => current.open ? { ...current, open: false } : current)
  }, [selectedConversationId])
  // The selected row's working and needs-input state: the transcript's runs and the attention read, as booleans so
  // the memoized rail re-renders only when one flips.
  const codingRunning = activeRun !== null
  const codingNeedsInput = pendingQuestionIds.length > 0
  const codingRailSelected = useMemo(() => selectedCoding && codingSession.mode ? {
    snapshot: selectedCoding, mode: codingSession.mode.mode, state: codingSession.state?.value ?? null,
    pullRequest: codingSession.pullRequest?.value ?? null, running: codingRunning, needsInput: codingNeedsInput,
  } : null, [codingNeedsInput, codingRunning, codingSession.mode, codingSession.pullRequest, codingSession.state, selectedCoding])
  const manageControls = useMemo(() => selectedConversation ? <ConversationManageControls
    deletionKey={deletionKey}
    savedTitle={selectedConversation.title}
    conversationDeletionAllowed={conversationDeletionAllowed}
    conversationDeletionLabel={conversationDeletionLabel}
    conversationDeletionMessage={conversationDeletionMessage}
    conversationEditStatus={conversationEditStatus}
    deleting={deletingConversationId === selectedConversation.id}
    editConversationTitle={editConversationTitle}
    deleteConversation={stableDeleteConversation}
    saveDisabled={selectedConversationMutating || selectedAgentMutating}
    saving={savingConversationId === selectedConversation.id}
    setEditConversationTitle={stableEditConversationTitle}
    updateConversation={stableUpdateConversation}
  /> : null, [conversationDeletionAllowed, conversationDeletionLabel, conversationDeletionMessage, conversationEditStatus, deletionKey,
    deletingConversationId, editConversationTitle, savingConversationId, selectedAgentMutating, selectedConversation,
    selectedConversationMutating, stableDeleteConversation, stableEditConversationTitle, stableUpdateConversation])
  const codingRailNotice = useMemo(() => codingNotice ? <div className={`coding-notice ${codingNotice.tone} rail-notice`} role="status">
    <p>{codingNotice.text}</p>
    {codingNotice.details.length > 0 && <details><summary>{codingNotice.details.length} large {codingNotice.details.length === 1 ? 'file' : 'files'} left out of history</summary>
      <ul>{codingNotice.details.map(path => <li key={path}><code>{path}</code></li>)}</ul></details>}
    <div className="coding-notice-actions"><button className="secondary-button" onClick={() => setCodingNotice(null)} type="button">Dismiss</button></div>
  </div> : null, [codingNotice])
  const projectIds = useMemo(() => codingProjects.projects?.status === 'loaded' ? codingProjects.projects.value.map(project => project.id) : null, [codingProjects.projects])
  const openProjects = useOpenProjects({ storage: viewPreferences, projectIds, conversationId: selectedConversationId, projectId: selectedCodingProjectId, restoredConversationId })
  const projectSection = useMemo(() => ({ coding: codingProjects, execution, newConversation: openNewCodingConversation, open: openProjects,
    openConversation: openCodingConversation, openSettings: openProjectSettings, pressConversation: pressCodingConversation, revealProjectId: revealedProjectId, selected: codingRailSelected,
  }), [codingProjects, codingRailSelected, execution, openCodingConversation, openNewCodingConversation, openProjectSettings, openProjects, pressCodingConversation, revealedProjectId])
  const showOlderChats = useCallback(() => { void directory.loadOlder() }, [directory])
  const codingRuntime = useMemo(() => <RuntimeInspectorBody
    cancellingJobId={cancellingExecJobId}
    conversationId={selectedConversationId}
    detail={execJobDetail}
    detailLoading={execJobDetailLoading}
    error={execJobError}
    actionError={shownJobNotice?.error ?? null}
    interactiveSessions={interactiveSessions}
    jobs={visibleExecJobs}
    notice={shownJobNotice?.text ?? null}
    onCancel={stableCancelExecJob}
    onSelect={setSelectedExecJobId}
    onSettle={stableSettleExecJob}
    selectedJobId={selectedExecJobId}
  />, [cancellingExecJobId, execJobDetail, execJobDetailLoading, execJobError, shownJobNotice, interactiveSessions, selectedConversationId,
    selectedExecJobId, stableCancelExecJob, stableSettleExecJob, visibleExecJobs])
  // Subagents (docs/execution.md "Subagents"): Main's entry is this conversation's latest run.
  const mainSubagentStatus = mainStatus(latestRun, activeRun, listedSubagents?.items ?? [], mainStopped)
  const working = workingActivity({ activeRun, providerProgress: visibleProviderProgress, thinking: visiblePartialReasoning !== null,
    callsWritten: visibleToolCallStarts.length, toolsRunning,
    waitsForSubagents: mainSubagentStatus === 'waiting',
    shownElsewhere: Boolean(pendingCompaction) || pausedRun !== null
      || (visiblePartialAssistant !== null && visibleToolCallStarts.length === 0 && toolsRunning === 0) })
  const mainSubagentRate = latestRun?.providerMetrics?.derivedOutputTokensPerSecond ?? null
  const subagentMain = useMemo(() => ({ status: mainSubagentStatus, rate: mainSubagentRate }), [mainSubagentRate, mainSubagentStatus])
  const teamListShown = Boolean(listedSubagents || shownSubagent || teamViewOpen)
  const selectSubagent = useStableCallback((subagent: Subagent | null) => {
    const conversationId = selectedConversationIdRef.current
    setViewedSubagent(subagent && conversationId
      ? { parentConversationId: conversationId, conversationId: subagent.conversationId, subagent } : null)
  })
  const showMain = useStableCallback(() => setViewedSubagent(null))
  const setTeamOpen = useStableCallback((open: boolean) => setTeamViewConversationId(open ? selectedConversationIdRef.current : null))
  // Another conversation shows its Main, unless the child was opened for that conversation (showSubagent).
  useEffect(() => { setViewedSubagent(current => current?.parentConversationId === selectedConversationId ? current : null) },
    [selectedConversationId])
  // The parent transcript's "Open subagent" links: the children one row refers to, read when chosen.
  const subagentLinks = useMemo((): SubagentLinks | null => {
    if (!selectedConversationId) return null
    const parent = selectedConversationId
    const read = (query: string) => api<unknown>(`/api/conversations/${encodeURIComponent(parent)}/subagents?${query}`)
      .then(value => decodeLinkedSubagents(value, parent))
    return {
      resolve: async (selector) => 'toolExecutionId' in selector
        ? read(`toolExecutionId=${encodeURIComponent(selector.toolExecutionId)}`)
        : (await Promise.all(selector.subagentIds.map(id => read(`subagent=${encodeURIComponent(id)}`)))).flat(),
      open: (subagent) => { if (selectedConversationIdRef.current === parent) selectSubagent(subagent) },
      // The open team list carries the Team messages tab; without a listed member (all retired) or closed, the links offer it instead.
      showTeam: teamListShown && showSubagents ? null : () => {
        if (selectedConversationIdRef.current !== parent) return
        setShowSubagents(true)
        setTeamOpen(true)
        window.requestAnimationFrame(() => document.querySelector<HTMLElement>('.subagent-list-tabs [aria-selected="true"]')?.focus())
      },
    }
  }, [selectSubagent, selectedConversationId, selectedConversationIdRef, setShowSubagents, setTeamOpen, showSubagents, teamListShown])
  // The Task Ledger is no team report: its handles open a subagent and offer nothing else.
  const taskLedgerLinks = useMemo((): SubagentLinks | null => subagentLinks && { ...subagentLinks, showTeam: null }, [subagentLinks])
  const currentMcpSelection = mcpSelection?.conversationId === selectedConversationId && !shownSubagent ? mcpSelection.selection : null
  const stableStageMcpAttachments = useStableCallback(addStagedAttachments)
  // The transcript's "Attach" on MCP resource links: servers still in this conversation's selection only.
  const mcpResourceLinks = useMemo((): McpResourceLinkActions | null => {
    if (!currentMcpSelection || !selectedConversationId) return null
    const conversationId = selectedConversationId
    return {
      // A server that is off here, or known to offer no resources, would refuse every Attach: offer none.
      serverId: name => currentMcpSelection.servers.find(server => server.name === name && mcpServerInUse(server) && server.capabilities?.resources !== false)?.serverId ?? null,
      attach: async (serverId, uri) => {
        const attachments = readMcpAttachResult(await api<unknown>(mcpPaths.attachResource(conversationId), jsonRequest({ serverId, uri })))
        stableStageMcpAttachments(conversationId, attachments)
      },
    }
  }, [currentMcpSelection, selectedConversationId, stableStageMcpAttachments])
  // A shown subagent takes no messages: its files go to the message for the main agent, which is out of sight then.
  const messageAttaching = useMemo(() => ({ attach: stableAttachShownFile, done: shownSubagent === null ? 'Attached' : 'Attached for the main agent' }),
    [shownSubagent === null, stableAttachShownFile])
  const settingsProject = chatDialog?.kind === 'settings' && codingProjects.projects?.status === 'loaded'
    ? codingProjects.projects.value.find(project => project.id === chatDialog.projectId) ?? null : null

  async function cancelRun() {
    if (!activeRun || cancellingRunId) return
    const runId = activeRun.id
    const conversationId = activeRun.conversationId
    setCancellingRunId(runId)
    setChannelError('mutation', null)
    try {
      const cancelled = await api<unknown>(`/api/runs/${encodeURIComponent(runId)}/cancel`, { method: 'POST' })
        .then(decodeRunProviderMetrics)
      if (selectedConversationIdRef.current === conversationId) {
        setPartialAssistant(null)
        setPartialReasoning(null)
        setToolCallStarts((current) => current.filter((item) => item.runId !== runId))
        setRuns((current) => reconcileRuns(current, [cancelled]))
      }
    } catch (reason) {
      // The run finished by itself while Stop was on its way: nothing went wrong, and the live state shows its end.
      if (reason instanceof ApiError && reason.status === 409 && reason.code === 'run_terminal') return
      if (selectedConversationIdRef.current === conversationId) {
        setChannelError(
          'mutation',
          reason instanceof RunProviderMetricsDecodeError
            ? 'Cancellation accepted, but returned provider metrics are invalid; awaiting refreshed run state.'
            : reason instanceof Error ? reason.message : 'Could not stop the run.',
          { conversationId },
        )
      }
    } finally {
      setCancellingRunId(null)
    }
  }

  const { stopAll, stoppingAll } = useStopAll(selectedConversationId, (conversationId, reason) => {
    if (selectedConversationIdRef.current === conversationId)
      setChannelError('mutation', reason instanceof Error ? reason.message : 'The agents could not be stopped.', { conversationId })
  })
  const stopNamesMain = shownSubagent !== null || workingSubagents > 0

  useTypeToMessage(active)
  const stopShownSubagent = useRef<(() => void) | null>(null)
  useEscapeStop(active, activeRun?.id ?? null, () => ({
    // A subagent's view hides the message box, and with it the edit.
    editingMessage: !shownSubagent && Boolean(editedTurn || editedQueuedTurn),
    subagent: shownSubagent ? stopShownSubagent.current ? 'running' : 'idle' : null,
  }), (action) => {
    if (action === 'stop') void cancelRun()
    else if (action === 'stop-subagent') stopShownSubagent.current?.()
    else if (editedTurn) stableCancelSentTurnEdit()
    else stableCancelQueuedTurnEdit()
  })

  const { cancelExecJob, settleExecJob } = createExecJobActions({
    selectedConversationId, cancellingExecJobId, selectedConversationIdRef, setCancellingExecJobId,
    execJobActionRef, setExecJobNotice, setExecJobs, api,
  })

  const selectionFeedback = <>
    {conversationProviderError && <p className="provider-switch-error" role="alert">
      <span id="conversation-provider-error">{conversationProviderError}</span>
      {/* Retry the read for the current provider only, never a selection write. */}
      {selectedConversation && !conversationModelCatalogLoading && !switchingProvider &&
        (!conversationModelCatalog || conversationModelCatalog.availability === 'unavailable' || !conversationModelCatalog.models.length) &&
        <button className="link-button" onClick={() => {
          setCatalogRevision(value => value + 1)
          const focusTarget = conversationSettingsOpen ? conversationSettingsRef.current?.querySelector('button')
            : [conversationSettingsToggleRef.current, document.querySelector('#conversation-provider:enabled')].find(control => control?.getClientRects().length)
          if (focusTarget instanceof HTMLElement) focusTarget.focus()
          else document.getElementById('workspace')?.focus()
        }} type="button">Reload models</button>}
    </p>}
    {conversationSubagents.error && <p className="provider-switch-error" id="conversation-subagents-error" role="alert">{conversationSubagents.error}</p>}
    {switchingProvider && <p className="provider-switch-note" id="selection-pending" role="status">Changing conversation settings… Wait for the change to finish before sending.</p>}
    {selectedConversation && !switchingProvider && !conversationProviderError && conversationModelCatalogLoading && <p className="provider-switch-note" role="status">Loading model catalog…</p>}
    {selectedConversation && !conversationProviderError && conversationModelCatalog?.availability === 'available' && !selectedConversationModel && <p className="provider-switch-note" role="status">The saved model is not in the current provider catalog.</p>}
    {selectedConversation && selectionBusy && <p className="provider-switch-note selection-locked">{conversationSelectionLockedNote}</p>}
  </>

  return (
    active ? <><WorkspaceFrame
      labelledBy="conversations-title"
      railLabel="Conversations"
      contentRevision={contentRevision}
      feedback={codingOpen && (execution.failed ? <p className="coding-notice warning compact" role="alert">
        Could not check project execution.{' '}
        <button className="link-button" disabled={execution.retrying} onClick={() => execution.refresh?.()} type="button">
          {execution.retrying ? 'Checking…' : 'Retry execution check'}
        </button>
      </p> : !inspection && execution.quarantine && <p className="coding-notice danger compact" role="alert">{execution.quarantine}</p>)}
      paneActions={selectedConversation && !setup && agents.length > 0 && <button aria-haspopup={agents.length > 1 ? 'dialog' : undefined}
        aria-label={agents.length === 1 ? `New chat with ${agents[0]!.name}` : undefined} disabled={creationBlocked}
        onClick={startNewConversation} type="button">New chat</button>}
      selectionEmpty={!selectedConversation && !loadingConversations && !loadingAgents && !openingConversation}
      view="chat"
      rail={<><ConversationRail
        administrator={administrator}
        agents={agents}
        agentsLoadFailed={agentsLoadFailed}
        attention={attention}
        channelConversations={channelConversations}
        chats={shownChats}
        creating={creationBlocked}
        directory={directoryView}
        loadingConversations={loadingConversations}
        manageControls={manageControls}
        newConversation={startNewConversation}
        newProject={newProject}
        notice={codingRailNotice}
        openConversation={openConversation}
        openMemoryStatus={openMemoryStatus}
        openMessageHit={openMessageHit}
        openSetup={openSetup}
        order={listOrder}
        pressConversation={pressConversation}
        projects={projectSection}
        selectedConversationId={selectedConversationId}
        setup={setup}
        showOlder={showOlderChats}
      />
      <RailDivider railId={CONVERSATION_RAIL_ID} waiting={attentionSummary(attention.page).label} /></>}
    >
      <WorkspaceContent labelledBy="messages-title">
        <WorkspaceHeader
          eyebrow={openingConversation ? 'Opening…' : selectedCoding ? `Coding · ${selectedCoding.projectName}` : codingOpen ? 'Coding'
            : conversationAgentName ?? 'Chat'}
          title={<span className="conversation-title-with-timer">
            <span title={selectedConversation?.title}>{selectedConversation?.title ?? 'No conversation selected'}</span>
            {selectedConversation && timerRun?.conversationId === selectedConversation.id
              && <TurnTimer key={timerRun.id} run={timerRun} serverClockOffset={serverClockOffset} />}
          </span>}
          titleId="messages-title"
          disclosure={selectedConversation ? { name: 'Conversation controls', contents: 'the provider, model, thinking, subagents, node and MCP controls',
            open: showHeaderControls, setOpen: setShowHeaderControls } : undefined}
          meta={selectedChannelConversation ? <span className="channel-conversation-note">{channelConversationNote(selectedChannelConversation)}{' '}
            <button className="link-button" onClick={() => selectView('channel-bindings')} type="button">Channel Bindings</button></span>
            : selectedConversation?.branchedFrom && <span className="branch-origin">Branched from{' '}
              <button className="link-button" onClick={() => openConversation(selectedConversation.branchedFrom!.id)} title={selectedConversation.branchedFrom.title} type="button">{selectedConversation.branchedFrom.title}</button></span>}
          actions={selectedConversation ? (<>
            {/* Where the header has no room for every selection control (styles.css), those left out are in a sheet
                behind this one button; else the button is hidden and the wrapper below lays them all out in the toolbar. */}
            <button aria-controls="conversation-settings" aria-expanded={conversationSettingsOpen} aria-haspopup="dialog"
              className="conversation-settings-toggle" onClick={() => setConversationSettingsOpen(true)} ref={conversationSettingsToggleRef}
              title="Provider, model, thinking, subagents and node of this conversation" type="button">
              <Icon name="sliders" /><span className="visually-hidden">Conversation settings · </span><span className="conversation-settings-name">{selectedConversationModel ? providerModelLabel(selectedConversationModel) : selectedConversation.selectedModel}</span>
              {selectedReasoningEffort && <span className="conversation-settings-thinking">{selectedReasoningEffort}</span>}
            </button>
            {conversationSettingsOpen && <div aria-hidden="true" className="conversation-settings-backdrop" onClick={closeConversationSettings} />}
            <div aria-label="Conversation settings" className="conversation-settings" data-open={conversationSettingsOpen || undefined}
              id="conversation-settings" onKeyDown={(event) => { if (event.key === 'Escape' && conversationSettingsOpen) { event.stopPropagation(); closeConversationSettings() } }}
              // Tabbing out of the sheet closes it: it is not modal, and nothing behind it should take focus while it is open.
              // A press on its own text or space focuses the sheet itself, not the page behind it.
              tabIndex={conversationSettingsOpen ? -1 : undefined}
              onBlur={(event) => { if (conversationSettingsOpen && event.relatedTarget instanceof Node && !event.currentTarget.contains(event.relatedTarget)) setConversationSettingsOpen(false) }}
              ref={conversationSettingsRef} role={conversationSettingsOpen ? 'dialog' : 'group'}>
            <div className="conversation-settings-heading"><strong>Conversation settings</strong>
              <button onClick={closeConversationSettings} type="button">Done</button></div>
            {conversationSettingsOpen && <p className="conversation-settings-title">{selectedConversation.title}{selectionBusy && <small>{conversationSelectionLockedNote}</small>}</p>}
            <label className="conversation-selection-field" htmlFor="conversation-provider">
              <span>Provider</span>
              <select
                aria-describedby={conversationProviderError ? 'conversation-provider-error' : undefined}
                aria-label={`Provider: ${selectedConversation.providerName}`}
                disabled={conversationSelectionLocked || enabledProviders.length === 0}
                id="conversation-provider"
                onChange={(event) => void switchConversationProvider(event.target.value)}
                title={selectedConversation.providerName + lockedHint}
                value={selectedConversation.providerId}
              >
                {!enabledProviders.some((provider) => provider.id === selectedConversation.providerId) && <option value={selectedConversation.providerId}>{selectedConversation.providerName}{providersLoaded ? ' (disabled)' : ''}</option>}
                {enabledProviders.map((provider) => <option key={provider.id} value={provider.id}>{provider.name}</option>)}
              </select>
            </label>
            <label className="conversation-selection-field" htmlFor="conversation-model">
              <span>Model</span>
              <select
                aria-describedby={conversationProviderError ? 'conversation-provider-error' : undefined}
                aria-label={`Model: ${selectedConversation.selectedModel}`}
                disabled={conversationSelectionLocked
                  || conversationModelCatalogLoading
                  || conversationModelCatalog?.availability !== 'available'
                  || conversationModelCatalog.models.length === 0}
                id="conversation-model"
                onChange={(event) => switchConversationModel(event.target.value)}
                title={(selectedConversationModel ? providerModelLabel(selectedConversationModel) : selectedConversation.selectedModel) + lockedHint}
                value={selectedConversation.selectedModel}
              >
                {!selectedConversationModel && (
                  <option value={selectedConversation.selectedModel}>
                    {selectedConversation.selectedModel}{conversationModelCatalogLoading ? ' (loading…)' : ' (unavailable)'}
                  </option>
                )}
                {conversationModelCatalog?.availability === 'available'
                  && conversationModelCatalog.models.map((model) => (
                    <option key={model.id} value={model.id}>{providerModelLabel(model)}</option>
                  ))}
              </select>
            </label>
            <label className="conversation-selection-field" htmlFor="conversation-thinking">
              <span>Thinking</span>
              <select
                aria-describedby={conversationProviderError ? 'conversation-provider-error' : undefined}
                aria-label={`Thinking: ${selectedReasoningEffort ?? 'provider default'}`}
                disabled={conversationSelectionLocked
                  || conversationModelCatalogLoading
                  || !selectedConversationModel
                  || selectedReasoningEfforts === null
                  || selectedReasoningEfforts.length === 0}
                id="conversation-thinking"
                onChange={(event) => switchConversationReasoning(event.target.value)}
                title={selectedReasoningEfforts === null && thinkingUnavailableReason ? thinkingUnavailableReason : selectedReasoningEffort ?? 'Provider default'}
                value={selectedReasoningEffort ?? ''}
              >
                {selectedReasoningEfforts === null
                  ? <option value="">{thinkingUnavailableLabel}</option>
                  : <option value="">Provider default</option>}
                {selectedReasoningEffort !== null
                  && !selectedReasoningEfforts?.includes(selectedReasoningEffort)
                  && <option value={selectedReasoningEffort}>{selectedReasoningEffort} (unavailable)</option>}
                {selectedReasoningEfforts?.map((effort) => <option key={effort} value={effort}>{effort}</option>)}
              </select>
            </label>
            {conversationAgent && <ConversationSubagentsField agentNumber={conversationAgent.subagentNumber} state={conversationSubagents} />}
            <ConversationNodeField locked={conversationNodeLocked} state={conversationNode} />
            {conversationSettingsOpen && selectionFeedback}
            </div>
            <McpConversationControl active={active} conversationId={shownSubagent?.conversationId ?? selectedConversation.id}
              contextTokens={contextEstimateIdentity?.conversationId === selectedConversationId ? contextEstimate?.currentPromptTokens ?? null : null}
              onSelection={reportMcpSelection} refreshKey={mcpRefreshKey} subagent={shownSubagent !== null} />
            {activeRun && <button className={stopNamesMain ? 'run-button names-main' : 'run-button'} disabled={cancellingRunId !== null} onClick={cancelRun} type="button"
              aria-describedby={listedQueuedTurns.length > 0 && !shownSubagent ? 'queue-explanation' : undefined}
              aria-keyshortcuts={shownSubagent ? undefined : 'Escape'}
              title={`Stop ${stopNamesMain ? 'only the main agent' : 'this response'}${shownSubagent ? '' : ' (Esc or /stop)'}.${workingSubagents > 0 ? ' Its subagents go on working.' : ''} The next queued message follows.`}>
              {cancellingRunId === activeRun.id ? 'Stopping…' : <>{stopNamesMain ? 'Stop main' : 'Stop'}{!shownSubagent && <kbd aria-hidden="true" className="stop-key">Esc</kbd>}</>}
            </button>}
          </>) : undefined}
        />
        {selectedCoding && codingSession.mode && <LazyView label="Coding controls" wrap={content => <div className="coding-bar">{content}</div>}><CodingBar
          key={selectedConversationId}
          dismissModeSwitch={codingSession.dismissModeSwitch}
          dismissPullRequestError={codingSession.dismissPullRequestError}
          mode={codingSession.mode}
          modeSwitch={codingSession.modeSwitch}
          openPullRequest={codingSession.openPullRequest}
          openSettings={openCodingBarSettings}
          prepareMessage={prepareCodingMessage}
          sync={codingSession.sync}
          syncOutcome={codingSession.syncOutcome}
          dismissSync={codingSession.dismissSync}
          project={codingProject}
          pullRequest={codingSession.pullRequest?.value ?? null}
          pullRequestAction={codingSession.action?.kind === 'pull-request' ? codingSession.action : null}
          pullRequestError={codingSession.pullRequest?.error ?? null}
          runActive={Boolean(activeRun)}
          setMode={codingSession.setMode}
          snapshot={selectedCoding}
          state={codingSession.state?.value ?? null}
          stateError={codingSession.state?.error ?? null}
          retryState={codingSession.retryState}
          storage={codingStorage}
          checkStorage={checkCodingStorage}
          upstream={codingUpstream}
        /></LazyView>}
        {!conversationSettingsOpen && selectionFeedback}
        {selectedConversation && <ConversationNodeNotes state={conversationNode} />}
        {selectedConversation && !shownSubagent && taskLedgerLinks && (goal || taskLedger && (taskLedger.goal || taskLedger.parts.length > 0))
          && <TaskLedgerPanel key={selectedConversation.id} busy={Boolean(commandNotice?.pending)} goal={goal} ledger={taskLedger} links={taskLedgerLinks}
            open={showTaskLedger} prepareMessage={prepareCodingMessage} questionOpen={pendingQuestionIds.length > 0} runActive={Boolean(activeRun)}
            runGoal={runGoalCommand} setOpen={setShowTaskLedger} showMessage={showLedgerMessage} />}
        {selectedConversation && !shownSubagent && conciseLatestRunStatus && (
          <p
            className={`run-status ${latestRun?.status ?? ''}`}
            role={latestRun?.status === 'failed' ? 'alert' : 'status'}
          >
            {conciseLatestRunStatus}
          </p>
        )}
        {selectedConversation && !shownSubagent && !activeRun && latestRun && <PendingWakeNotice
          key={`${selectedConversation.id}:${latestRun.id}:${latestRun.status}`} conversationId={selectedConversation.id} />}
        <MessageAttachingContext value={messageAttaching}>{shownSubagent ? <SubagentTranscript active={active} assistantName={shownSubagent.name ?? shownSubagent.title} back={showMain}
          coding={selectedCoding !== null} conversationId={shownSubagent.conversationId} details={shownSubagent}
          expandReasoningBlocks={expandReasoningBlocks} expandTools={expandTools} key={shownSubagent.conversationId} showInjections={showInjections} stopRef={stopShownSubagent} />
        : <AnswerClock value={serverClockOffset}><McpLiveContext.Provider value={mcpLive}><LiveToolCallContext.Provider value={liveToolCalls}><BackgroundCommandContext.Provider value={backgroundCommands}><div
          className="messages"
          ref={chatHistory.scrollerRef}
        >
          <div ref={chatHistory.contentRef}>
            {selectedConversation && hasOlderHistory && (
              <div className="history-loader">
                <button type="button" disabled={chatHistory.loadingOlder} onClick={chatHistory.loadOlder}>
                  {chatHistory.loadingOlder ? 'Loading older history…' : 'Load older history'}
                </button>
                {chatHistory.olderError && <p role="alert">{chatHistory.olderError}{' '}
                  {/reload the conversation/i.test(chatHistory.olderError) && <button onClick={stableReloadConversation} type="button">Reload conversation</button>}</p>}
              </div>
            )}
            {!selectedConversation && (openingConversation || loadingConversations || loadingAgents
              ? <p className="muted" role="status">{openingConversation ? 'Opening the conversation…' : 'Loading conversations…'}</p>
              // First use: what is missing (a provider, an agent) and where to add it, then the first conversation.
              : setup ? <ChatSetupNotice administrator={administrator} need={setup} open={openSetup} />
                : agentsLoadFailed ? null
                  : directoryView.status === 'failed' ? <p className="muted">Use Retry to load your conversations.</p>
                    : noConversations
                      ? <WorkspaceEmptyState description="Your first message becomes the title. You can change the provider and model at the top of the conversation."
                        title="No conversations yet">
                        <button aria-haspopup={agents.length > 1 ? 'dialog' : undefined} disabled={creationBlocked} onClick={startNewConversation} type="button"><Icon name="plus" />New conversation</button>
                      </WorkspaceEmptyState>
                      : <p className="muted">Choose a conversation to view its messages.</p>)}
            {selectedConversation && loadingMessages && transcriptRows.length === 0 && <p className="muted" role="status">Loading messages…</p>}
            {selectedConversation && foundMessageNotice?.conversationId === selectedConversation.id
              && <p className="muted found-message-notice" role="status">{foundMessageNotice.text}{' '}
                <button className="link-button" onClick={() => setFoundMessageNotice(null)} type="button">Dismiss</button></p>}
            {selectedConversation && !loadingMessages && messages.length === 0
              && reasoningMessages.length === 0 && toolExecutions.length === 0
              && visibleToolCallStarts.length === 0 && !hasOlderHistory && !shownSentTurn
              && (historyUnavailableFor === selectedConversation.id
                ? <p className="muted" role="status">This conversation’s messages could not be loaded. <button onClick={stableReloadConversation} type="button">Reload conversation</button></p>
                : <p className="muted">No messages yet. Write your first message below. Press <kbd>Enter</kbd> to send or <kbd>Shift</kbd> + <kbd>Enter</kbd> for a new line.</p>)}
            <ChatTranscript
              assistantName={conversationAgentName}
              branchFrom={!selectedConversation || !isBranchableConversation(selectedConversation) ? null : branchFrom}
              unsettledRunId={activeRun?.id ?? null}
              deferredQuestionIds={deferredQuestionIds}
              editTurn={activeRun || pendingCompaction || queueBlocksIdleActions || editedQueuedTurn || sendingTurnEdit
                ? null : stableBeginSentTurnEdit}
              expandReasoningBlocks={expandReasoningBlocks}
              expandTools={expandTools}
              injections={showInjections ? contextInjections : null}
              chatter={chatterSource}
              compactionText={compactionText}
              olderRowsHidden={hasOlderHistory || shownRows !== transcriptRows}
              mcpResourceLinks={mcpResourceLinks}
              openQuestionIds={openQuestionIds}
              presentedQuestionIds={presentedQuestionIds}
              questionByTerminalMessageId={questionByTerminalMessageId}
              reasoningContent={reasoningContent}
              rows={shownRows}
              runs={runs}
              subagentLinks={subagentLinks}
              toolOutput={toolOutput}
            />
            <ChatLiveTail
              assistantName={conversationAgentName}
              expandReasoningBlocks={expandReasoningBlocks}
              expandTools={expandTools}
              latestFailedCompaction={latestFailedCompaction}
              maintenanceFailures={maintenanceFailures}
              conversationId={selectedConversationId}
              partialAssistant={visiblePartialAssistant}
              partialReasoning={visiblePartialReasoning}
              pausedRun={pausedRun}
              pendingCompaction={pendingCompaction}
              providerActivity={working?.text ?? null}
              workingScene={working?.scene ?? null}
              sending={shownSentTurn}
              serverClockOffset={serverClockOffset}
              stepwise={stepwiseRun}
              takeBackSteering={takeBackSteering}
              toolCallStarts={visibleToolCallStarts}
              waitingSteering={waitingSteering}
            />
          </div>
        </div>
        <JumpToLatest following={chatHistory.following} jump={chatHistory.jumpToLatest} />
        </BackgroundCommandContext.Provider></LiveToolCallContext.Provider></McpLiveContext.Provider></AnswerClock>}</MessageAttachingContext>
        {!shownSubagent && <>
        {selectedConversation && !currentExecutionScopes && !currentExecutionScopeRead?.error && <p className="conversation-context-loading" id="conversation-context-status" role="status">{loadingMessages && transcriptRows.length > 0 ? 'Checking for newer messages…' : 'Loading conversation contexts…'}</p>}
        {selectedConversation && currentExecutionScopeRead?.error && <p id="conversation-context-status" role="status">
          Conversation contexts unavailable. {currentExecutionScopes ? 'Showing the last verified choices. ' : ''}{currentExecutionScopeRead.error}{' '}
          <button type="button" onClick={() => setExecutionScopeReload(revision => revision + 1)}>Retry contexts</button>
        </p>}
        {selectedConversation && <OpenQuestions action={buildQuestionAction} agentName={conversationAgentName} directId={directQuestionId}
          key={selectedConversation.id} locked={switchingProvider || switchingToBuild ? 'Waiting for conversation settings…' : null}
          note={!activeRun ? null : stepwiseRun ? 'The agent is working and gets your answer after its current step.'
            : 'The agent is working and gets your answer as its next turn when it finishes.'}
          onAnswer={stableAnswerQuestion} onDismiss={stableDismissQuestion} sentIds={queuedQuestionIds} failedIds={failedAnswerIds} tools={openQuestions} />}
        {selectedConversation && questionReceiptError !== null && <p role="status">
          An open question from an earlier turn could not be loaded. {questionReceiptError}{' '}
          <button type="button" onClick={() => setQuestionReceiptReload((revision) => revision + 1)}>Retry</button>
        </p>}
        {selectedCoding && codingSession.pendingRewind && <div className="coding-notice info rewind-notice" role="status">
          <Icon name="rewind" />
          <p>{rewindSummary(codingSession.pendingRewind)}</p>
          {codingSession.pendingRewind.redoable && <button className="secondary-button" disabled={codingSession.action?.busy} onClick={() => void codingSession.redo()} type="button">
            <Icon name="redo" />Redo</button>}
        </div>}
        {selectedCoding && codingSession.action?.kind === 'redo' && codingSession.action.error && <p className="coding-notice danger rewind-notice" role="alert">
          {codingSession.action.error}</p>}
        {selectedConversation && commandNotice && <SlashCommandNotice cancel={() => cancelCommand(selectedConversation.id)}
          dismiss={() => setCommandNotice(selectedConversation.id, () => null)} notice={commandNotice} />}
        </>}
        {selectedConversation && shownSubagent && <div className="subagent-transcript-footer">
          <SubagentReadOnlyNote />
          <TranscriptViewToggles expandReasoningBlocks={expandReasoningBlocks} expandTools={expandTools} setExpandTools={setExpandTools} setExpandReasoningBlocks={setExpandReasoningBlocks}
            setShowInjections={setShowInjections} showInjections={showInjections} />
        </div>}
        {selectedConversation && !shownSubagent && <ChatComposer
          activeRun={activeRun}
          attachmentError={[attachmentError, attachmentAdmissionError].filter(Boolean).join(' ') || null}
          attachmentLimitsText={composerLimitsText(mediaLimits)}
          attachmentNotices={attachmentNotices}
          beginQueuedTurnEdit={stableBeginQueuedTurnEdit}
          cancelQueuedTurnEdit={stableCancelQueuedTurnEdit}
          clearConversationContext={stableClearConversationContext}
          clearingContext={clearingContext}
          commandCatalog={commandCatalog}
          compactConversation={stableCompactConversation}
          contextEmpty={conversationContextEmpty}
          questionsOpen={pendingQuestionIds.length > 0}
          ledgerOpen={taskLedger?.parts.some((part) => !isClosedPart(part)) ?? false}
          contextStatus={contextStatus}
          discardQueuedTurn={stableDiscardQueuedTurn}
          editedQueuedTurn={editedQueuedTurn}
          queuedEditBusy={queuedEditBusy}
          queuedEditProblem={queuedEditProblem}
          editedTurn={editedTurn}
          sendingTurnEdit={sendingTurnEdit}
          cancelTurnEdit={stableCancelSentTurnEdit}
          switchingProvider={switchingProvider}
          executionScopes={currentExecutionScopes}
          executionScopesReady={currentExecutionScopes !== null}
          expandReasoningBlocks={expandReasoningBlocks}
          failedQueuedTurn={failedQueuedTurn}
          latestRun={latestRun}
          manualCompacting={manualCompacting}
          mcpSelection={currentMcpSelection}
          messageContent={messageContent}
          draftTokens={exactEstimateReadyForCurrentDraft && normalizedCandidateMessage !== null ? contextEstimate?.candidateMessageTokens ?? null : null}
          messageLabel={messageLabel}
          pendingCompaction={Boolean(pendingCompaction)}
          postMessage={stablePostMessage}
          queuedTurns={listedQueuedTurns}
          queueHold={queueHold}
          queueBlocksIdleActions={queueBlocksIdleActions}
          editReplacesRewind={selectedCoding && codingSession.pendingRewind?.scope === 'files_and_conversation' ? codingSession.pendingRewind.sequence : null}
          removeStagedAttachment={stableRemoveStagedAttachment}
          attachSkill={stableAttachSkill}
          removeStagedSkill={stableRemoveStagedSkill}
          stagedSkills={editedQueuedTurn ? editedQueuedTurn.skills ?? EMPTY_SKILLS : stagedSkills}
          skillNote={editSkillNote?.conversationId === selectedConversationId ? editSkillNote.text : null}
          resumeRuns={resumeRuns}
          retryFailedQueuedTurn={stableRetryFailedQueuedTurn}
          selectedConversationId={selectedConversationId}
          setComposerDrafts={setComposerDrafts}
          expandTools={expandTools}
          setExpandTools={setExpandTools}
          setExpandReasoningBlocks={setExpandReasoningBlocks}
          setShowInjections={setShowInjections}
          showInjections={showInjections}
          setShowChatter={setShowChatter}
          showChatter={chatterOffered ? showChatter : null}
          setShowUsage={setShowUsage}
          showUsage={showUsage}
          setResumeRuns={setResumeRuns}
          stageMcpAttachments={stableStageMcpAttachments}
          stagedAttachments={visibleStagedAttachments}
          steerQueuedHead={stableSteerQueuedHead}
          steeringQueuedTurnId={steeringQueuedTurnId}
          steerInterrupts={activeProviderType === 'claude-code'}
          uploadAttachments={stableUploadAttachments}
          uploadingAttachments={uploadingAttachments}
        />}
        {selectedConversation && (listedSubagents || shownSubagent || teamViewOpen) && <SubagentList main={subagentMain}
          open={showSubagents} setOpen={setShowSubagents} select={selectSubagent} stopAll={stopAll} stoppingAll={stoppingAll} selectedConversationId={shownSubagent?.conversationId ?? null} subagents={listedSubagents?.items ?? EMPTY_SUBAGENTS}
          setTeamOpen={setTeamOpen} teamConversationId={selectedConversation.id} teamOpen={teamViewOpen} teamRefreshKey={teamMessagesRefreshKey} teamTokens={listedSubagents?.teamTokens ?? null} truncated={listedSubagents?.truncated ?? false} />}
        {pendingUploadView && <section className="attachment-controls" aria-label="Pending file uploads" tabIndex={0}
          style={{ minWidth: 0, maxHeight: '45dvh', overflow: 'auto', flexShrink: 0 }}>
          <div style={{ minWidth: 0, overflowWrap: 'anywhere' }}>
            <p role="status">{pendingUploadView.active ? 'File upload in progress' : 'File uploads paused'} for “{pendingUploadView.title}”.</p>
            {pendingUploadView.remainingNames.length > 0 && <>
              <p>{pendingUploadView.remainingNames.length} selected {pendingUploadView.remainingNames.length === 1 ? 'file has' : 'files have'} not been sent:</p>
              <ul>{pendingUploadView.remainingNames.map((name, index) => <li key={index}>{name}</li>)}</ul>
            </>}
            {pendingUploadView.problem && <p role="alert">{pendingUploadView.problem}</p>}
            {pendingUploadView.agentId !== selectedAgentId || pendingUploadView.conversationId !== selectedConversationId
              ? <button type="button" onClick={() => openConversation(pendingUploadView.conversationId)}>Return to upload conversation</button>
              : (pendingUploadView.remainingNames.length > 0 || pendingUploadView.unresolved) && <button type="button" disabled={pendingUploadView.active || !conversationObserved || Boolean(editedQueuedTurn)}
                onClick={resumeAttachmentBatch}>{pendingUploadView.unresolved ? 'Verify uploaded file and continue' : 'Upload remaining files'}</button>}
            <button type="button" onClick={() => { discardAttachmentBatch(); setAttachmentAdmissionError(null) }}>{pendingUploadView.fileCount > 0 ? 'Discard remaining files' : 'Dismiss upload status'}</button>
            {pendingUploadView.agentId === selectedAgentId && pendingUploadView.conversationId === selectedConversationId && <>
              <button type="button" disabled={stagedReview?.loading || !conversationObserved} onClick={() => { void reviewStagedUploads() }}>Review staged files</button>
              {stagedReview && stagedReview.scopeEpoch === attachmentScopeEpochRef.current && <section aria-label="Staged file review">
                <p>Files returned by the last complete staged-file read. Select a specific file to add it to your ready files.</p>
                {stagedReview.loading && <p role="status">Loading staged files…</p>}
                {stagedReview.error && <p role="alert">{stagedReview.error}</p>}
                {stagedReview.rows && <>
                  {stagedReview.rows.length === 0 && <p role="status">No files are currently staged.</p>}
                  <ul>{stagedReview.rows.slice(0, stagedReview.visibleCount).map(attachment => {
                    const selected = visibleStagedAttachments.some(row => row.id === attachment.id)
                    const queued = (composerSessionRef.current.queues[selectedConversationId!] ?? []).some(turn => turn.attachmentIds?.includes(attachment.id))
                    const linked = messages.some(message => message.attachments?.some(row => row.id === attachment.id))
                    const removing = pendingAttachmentRemovalsRef.current.includes(attachment.id)
                    return <li key={attachment.id} data-staged-upload-id={attachment.id}>
                      <strong>{attachment.fileName}</strong><small>{compactByteCount(attachment.byteLength)} · {attachment.mediaType ?? 'type unknown'}</small>
                      {/* /content answers only for sent files. */}
                      {attachment.previewable && <a href={sessionResourceUrl(`/api/attachments/${encodeURIComponent(attachment.id)}/preview`)} rel="noopener noreferrer" target="_blank">Inspect file</a>}
                      <button type="button" aria-label={`Add ${attachment.fileName} to ready files`}
                        disabled={selected || queued || linked || removing || stagedReview.loading}
                        onClick={() => addReviewedAttachment(attachment, stagedReview)}>{selected ? 'Already selected' : queued || linked ? 'Queued or sent' : removing ? 'Removal pending' : 'Add to ready files'}</button>
                    </li>
                  })}</ul>
                  {stagedReview.visibleCount < stagedReview.rows.length && <button type="button" onClick={() => publishStagedReview({ ...stagedReview, visibleCount: stagedReview.visibleCount + MAX_UPLOAD_FILES })}>Show more staged files</button>}
                </>}
                <button type="button" disabled={stagedReview.loading} onClick={() => { void reviewStagedUploads() }}>Refresh staged list</button>
                <button type="button" onClick={closeStagedReview}>Close staged review</button>
              </section>}
            </>}
            <small>Unsent files stay only in this tab. Discarding stops further uploads; files already uploaded are kept.</small>
          </div>
        </section>}
        <ConversationFileDrop blocked={!selectedConversation ? 'Open a conversation to attach files'
          : shownSubagent ? 'Files go to the main agent. Select Main to attach them.'
          : editedQueuedTurn || editedTurn ? 'Finish or cancel your edit before attaching files' : null}
          onFiles={stableUploadAttachments} onRefused={setAttachmentAdmissionError} onShownFile={dropShownFile} />
      </WorkspaceContent>
      {selectedCoding && selectedConversationId ? <LazyView label="Coding inspector" wrap={content =>
        <aside aria-label="Coding inspector" className="jobs-inspector coding-inspector collapsed">{content}</aside>}><CodingInspector
        key={selectedConversationId}
        activeRunId={activeRun?.id ?? null}
        archived={selectedCoding.worktreeState === 'removed'}
        base={selectedCoding.base}
        branch={selectedCoding.branch}
        checkpointCount={selectedCoding.checkpointCount}
        conversationId={selectedConversationId}
        diagnostics={selectedCoding.diagnostics}
        execution={execution}
        branchAt={selectedConversation && isBranchableConversation(selectedConversation) ? branchAtCheckpoint : null}
        fork={forkCodingConversation}
        milestoneAction={codingSession.milestone}
        mode={codingSession.mode?.mode ?? selectedCoding.mode}
        open={codingInspector.open}
        pendingRewind={codingSession.pendingRewind}
        problemsRevision={selectedCoding.projectDiagnosticsRevision}
        projectId={selectedCoding.projectId}
        pullRequestOpen={codingSession.pullRequest?.value?.state === 'open'}
        redo={codingSession.redo}
        refreshKey={`${selectedCoding.latestCheckpoint?.id ?? ''}|${selectedCoding.pendingRewind?.rewindId ?? ''}|${codingSession.revision}|${codingStorage?.recoveries ?? 0}`}
        reportStorageFailure={reportCodingStorage}
        storage={codingStorage}
        treeWait={codingTreeWait}
        checkStorage={checkCodingStorage}
        rewind={codingSession.rewind}
        rewindAction={codingSession.action?.kind === 'rewind' || codingSession.action?.kind === 'redo' ? codingSession.action : null}
        runtime={codingRuntime}
        saveMilestone={codingSession.saveMilestone}
        runtimeCount={visibleExecJobs.length + interactiveSessions.length}
        setTab={setCodingInspectorTab}
        tab={codingInspector.tab}
        terminals={selectedCoding.terminals}
        toggle={toggleCodingInspector}
        violations={codingSession.state?.value?.git?.invariantViolations ?? EMPTY_VIOLATIONS}
        parkedBranches={codingSession.state?.value?.parkedBranches ?? EMPTY_PARKED_BRANCHES}
        refreshState={codingSession.retryState}
      /></LazyView> : selectedConversation && <ChatRuntimeInspector
        cancellingJobId={cancellingExecJobId}
        conversationId={selectedConversationId}
        detail={execJobDetail}
        detailLoading={execJobDetailLoading}
        error={execJobError}
        actionError={shownJobNotice?.error ?? null}
        jobs={visibleExecJobs}
        interactiveSessions={interactiveSessions}
        onCancel={stableCancelExecJob}
        onSettle={stableSettleExecJob}
        notice={shownJobNotice?.text ?? null}
        onSelect={setSelectedExecJobId}
        onToggle={toggleExecJobs}
        open={execJobsOpen}
        selectedJobId={selectedExecJobId}
      />}
    </WorkspaceFrame>
    {replaceEdit.dialog}
    {branchQuestion?.conversationId === selectedConversationId && branchQuestion && <BranchFilesDialog close={() => setBranchQuestion(null)}
      branch={() => branchAt(branchQuestion.place, branchQuestion.skills, true)} reason={branchQuestion.reason} />}
    {chatDialog?.kind === 'new-chat' && <NewConversationDialog agents={agents} close={closeChatDialog} create={createConversationFor}
      initialAgentId={chatDialog.agentId} lastAgentId={selectedAgentId} />}
    {chatDialog && chatDialog.kind !== 'new-chat' && <LazyView label="Coding dialog">
    {chatDialog.kind === 'create-project' && <NewProjectDialog execution={execution} agents={agents} close={closeChatDialog}
      reloadProjects={codingProjects.reloadProjects}
      storageObserved={codingProjects.storageObserved}
      beginCreation={() => {
        const explicitNavigationGeneration = explicitNavigationGenerationRef.current
        return (result, summary) => {
          codingProjects.upsertProject(result.project)
          setRevealedProjectId(result.project.id)
          openProjects.open(result.project.id)
          setCodingNotice(result.worktreeError ? { tone: 'warning', details: result.omittedFiles,
            text: `${summary} Its worktree is not ready: ${result.worktreeError} Harness retries before the next turn.` }
            : { tone: 'success', text: summary, details: result.omittedFiles })
          const moved = result.conversation
          if (moved) {
            directory.update(current => current.map(item => item.id === moved.conversationId ? { ...item, projectId: result.project.id } : item))
            openCreatedConversation(explicitNavigationGeneration, moved.conversationId)
          }
        }
      }} defaultAgentId={selectedAgentId ?? agents[0]?.id ?? ''} />}
    {chatDialog.kind === 'new-conversation' && <CodingConversationDialog execution={execution} agents={agents} close={closeChatDialog}
      beginCreation={() => {
        const explicitNavigationGeneration = explicitNavigationGenerationRef.current
        return result => codingConversationCreated(chatDialog, explicitNavigationGeneration, result)
      }}
      defaultAgentId={selectedAgentId ?? agents[0]?.id ?? ''} fork={chatDialog.fork}
      project={chatDialog.project} />}
    {chatDialog.kind === 'settings' && settingsProject && <ProjectSettingsDialog agents={agents} close={closeChatDialog}
      conversations={codingProjects.conversations[settingsProject.id]} conversationsDeleted={deleted => projectConversationsDeleted(settingsProject.id, deleted.map(item => item.conversationId))}
      reloadConversations={() => codingProjects.reloadConversations(settingsProject.id)}
      deleted={projectId => { codingProjects.removeProject(projectId); setCodingNotice({ tone: 'success', text: `Project “${settingsProject.name}” deleted.`, details: [] }) }}
      initialTab={chatDialog.tab} openRules={openProjectRules && (project => { setChatDialog(null); openProjectRules(project) })} project={settingsProject}
      providers={enabledProviders} reloadUpstream={() => codingProjects.reloadUpstream(settingsProject.id)}
      saved={codingProjects.upsertProject} upstream={codingProjects.upstreams[settingsProject.id]}
      storageObserved={codingProjects.storageObserved}
      upstreamChanged={view => codingProjects.setUpstream(settingsProject.id, view)} />}
    </LazyView>}
    </> : null
  )
})
