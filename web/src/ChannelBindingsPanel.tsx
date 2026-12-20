import type { ChannelSettingsView } from './ChannelsView.tsx'
import { CountBadge, WorkspaceBody, WorkspaceContent, WorkspaceFrame, WorkspaceHeader, WorkspaceRail } from './AppPrimitives.tsx'

/** Binding presentation; requests, drafts and mutation ownership stay shared. */
export function ChannelBindingsPanel({ channels }: { channels: ChannelSettingsView }) {
  return <WorkspaceFrame
    feedback={channels.feedback}
    labelledBy="channel-bindings-workspace-title"
    railLabel="Bindings"
    view="channel-bindings"
    rail={<WorkspaceRail label="Binding directory">
      <WorkspaceHeader
        actions={<CountBadge count={channels.bindingCount} label={`${channels.bindingCount} channel ${channels.bindingCount === 1 ? 'binding' : 'bindings'}`} />}
        title="Channel Bindings"
        titleId="channel-bindings-workspace-title"
      />
      {channels.rail}
    </WorkspaceRail>}
  >
    <WorkspaceContent label="Binding details">
      <WorkspaceHeader actions={channels.actions} eyebrow="Channel bindings" title={channels.title} titleId="channel-bindings-content-title" meta="Route external conversations to agents and manage their access and voice settings." />
      <WorkspaceBody className="settings-body">{channels.detail}</WorkspaceBody>
    </WorkspaceContent>
  </WorkspaceFrame>
}
