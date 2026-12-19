// Canonical RedLeaf chat application surface.
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "react"
import { createPortal } from "react-dom"
import { ChatApprovalFrame, ChatPanel, ChatStatusLine, type MessageBlock } from "@redbamboo/chat"
import {
  Button,
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuTrigger,
  ItemList,
  ItemListRow,
  MasterDetailLayout,
  PanelHeader,
} from "@redbamboo/ui"
import type { LeafAppPlugin } from "@redbamboo/utility"
import { DiscordSettingsPanel } from "./DiscordSettingsPanel"
import { DiscordBehaviorPanel } from "./DiscordBehaviorPanel"
import { discordBindingsRequestPath } from "./discord-bindings"
import {
  projectDiscordTranscript,
  type DiscordAuthor,
  type DiscordTranscriptMessage,
} from "./discord-transcript"
import {
  effectivePublicAgentId,
  projectPublicNovaMessages,
  publicThreadListSubtitle,
  publicThreadsForAgent,
  publicThreadsRequestUrl,
  publicNovaOutcomeLine,
  type PublicNovaConversation,
  type PublicNovaThread,
} from "./public-nova"
import { DISCORD_PRODUCT_COPY } from "./discord-product"
import {
  blockMessageUid,
  discardHeldOutreachPath,
  heldReplyReason,
  outreachApprovalsPath,
  outreachAssetImagePath,
  releaseHeldReplyPath,
  type DiscordOutboundStatus,
} from "./discord-held-reply"

/** A reply the Sentinel kept off Discord: its text is the message above; the owner may send it. */
function HeldReplyNotice({ status, busy, onRelease }: {
  status: DiscordOutboundStatus
  busy: boolean
  onRelease: () => void
}) {
  const [confirming, setConfirming] = useState(false)
  if (status.released) {
    const at = status.released.at ? new Date(status.released.at) : null
    const when = at && !Number.isNaN(at.getTime()) ? ` on ${at.toLocaleString()}` : ""
    return (
      <div role="status" aria-label="Held reply released" className="mt-1">
        <ChatStatusLine
          color="var(--color-text-muted)"
          icon="ph-bold ph-paper-plane-tilt"
          label={`You released this reply to Discord${when}.`}
        />
      </div>
    )
  }
  if (!status.held) return null
  return (
    <div
      role="status"
      aria-label="Reply held, not sent to Discord"
      className="mt-2 rounded-md border px-3 py-2 text-xs"
      style={{ borderColor: "var(--color-accent-gold)", color: "var(--color-text-muted)" }}
    >
      <div className="flex items-start gap-2">
        <i className="ph-bold ph-shield-warning mt-0.5" style={{ color: "var(--color-accent-gold)" }} />
        <span>{heldReplyReason(status)} Only you see it here; Discord has not received it.</span>
      </div>
      <div className="mt-2 flex flex-wrap items-center gap-2">
        {confirming ? (
          <>
            <span>Send this reply to Discord exactly as written?</span>
            <Button size="sm" disabled={busy} onClick={onRelease}>Send it</Button>
            <Button size="sm" variant="ghost" disabled={busy} onClick={() => setConfirming(false)}>Cancel</Button>
          </>
        ) : (
          <Button size="sm" variant="secondary" disabled={busy} onClick={() => setConfirming(true)}>
            <i className="ph-bold ph-paper-plane-tilt text-xs" />
            Release
          </Button>
        )}
      </div>
    </div>
  )
}

function PublicNovaOutcomeStatus({ block }: { block: MessageBlock }) {
  const line = publicNovaOutcomeLine(block)
  if (!line) return null
  const appearance = line.outcome === "failed"
    ? { color: "var(--color-accent-red)", icon: "ph-bold ph-warning-circle" }
    : line.outcome === "blocked"
      ? { color: "var(--color-accent-gold)", icon: "ph-bold ph-shield-warning" }
      : { color: "var(--color-text-muted)", icon: "ph-bold ph-info" }
  return (
    <div role="status" aria-label={`Leaf Community reply ${line.outcome}`} className="mt-1">
      <ChatStatusLine color={appearance.color} icon={appearance.icon} label={line.label} />
    </div>
  )
}

type BotStatus = {
  state: string
  configured: boolean
  enabled: boolean
  botUser?: string
  guilds: number
  connectedAt?: string
  lastError?: string
  profileWarning?: string
}

type Config = {
  botId: string
  applicationId: string
  agentId: string
  agentName?: string
  agentAvatarUrl?: string
}

type Bot = {
  config: Config
  status: BotStatus
}

type Binding = {
  entityId: string
  bindingId: string
  applicationId: string
  conversationId: string
  conversationName: string
  kind: string
  guildId?: string
  guildName?: string
  agentId: string
  responseMode: string
  generation: number
  sessionId?: string
  enabled: boolean
  iconUrl?: string
}

type BindingPage = {
  items: Binding[]
  nextCursor?: string | null
  hasMore: boolean
}

async function api<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await fetch(`/api/apps/leaf-discord${path}`, {
    ...init,
    headers: init?.body ? { "Content-Type": "application/json", ...init.headers } : init?.headers,
  })
  const payload = await response.json().catch(() => ({}))
  if (!response.ok) throw new DiscordApiError(response.status, payload.message ?? payload.error ?? `HTTP ${response.status}`)
  return payload as T
}

class DiscordApiError extends Error {
  constructor(readonly status: number, message: string) { super(message) }
}

type OutreachStatus = "held" | "review_unavailable" | "approved" | "delivery_failed" | "delivered" | "discarded"

type OutreachDraft = {
  bindingEntityId: string
  messageUid: string
  channelName: string
  channelKind: string
  guildName?: string
  createdAt: string
  statusAt?: string
  originMessageUid?: string
  originToolUseId?: string
  revision?: number
  status?: OutreachStatus
  deliveryContent?: string
  deliveryChunks: string[]
  outputAssets: Array<{ assetId: string; description: string }>
  sentinel: DiscordOutboundStatus
  canRelease: boolean
  canDiscard: boolean
  releasePending: boolean
}

type OutreachPlacement = {
  rows: readonly {
    uid: string
    role: "user" | "assistant"
    timestamp: string
    inputMessageUids?: readonly string[]
  }[]
  root: { readonly current: HTMLElement | null }
}

const OUTREACH_STATUS: Record<OutreachStatus, { icon: string; tone: string; label: string }> = {
  held: { icon: "ph-shield-warning", tone: "text-amber-400", label: "Waiting for your approval" },
  review_unavailable: { icon: "ph-shield-warning", tone: "text-amber-400", label: "Safety check unavailable" },
  approved: { icon: "ph-paper-plane-tilt", tone: "text-amber-400", label: "Approved · waiting for Discord" },
  delivery_failed: { icon: "ph-warning", tone: "text-amber-400", label: "Discord delivery failed" },
  delivered: { icon: "ph-check", tone: "text-green-400", label: "Sent to Discord" },
  discarded: { icon: "ph-prohibit", tone: "text-text-muted", label: "Draft discarded" },
}

function outreachStatus(draft: OutreachDraft): OutreachStatus {
  return draft.status ?? (draft.releasePending ? "approved" : draft.sentinel.available === false ? "review_unavailable" : "held")
}

function outreachReason(sent: DiscordOutboundStatus): string {
  if (sent.available === false) return "The safety check could not review this draft."
  if (sent.outcome === "delivered") return "The edited draft passed the safety check and is ready for your decision."
  const flags = sent.signals ?? []
  if (flags.includes("credential") || flags.includes("image-credential")) return "The draft may contain a credential or secret."
  if (flags.includes("personal-data") || flags.includes("image-personal-data")) return "The draft may expose personal information."
  if (flags.includes("private-conversation") || flags.includes("private-memory")) return "The draft may include details from a private discussion or memory."
  if (flags.includes("workspace-content")) return "The draft may include private workspace material."
  if (flags.includes("image-private-screenshot")) return "An attachment may show private information."
  return heldReplyReason(sent, "draft")
}

function outreachAnchor(draft: OutreachDraft, placement: OutreachPlacement): HTMLElement | null {
  const { rows, root } = placement
  if (!root.current) return null
  const anchors = Array.from(root.current.querySelectorAll<HTMLElement>("[data-discussion-notice-anchor]"))
  const toolUseId = draft.originToolUseId
  if (toolUseId) {
    const tool = anchors.find(node => node.dataset.discussionNoticeTools?.split(" ").includes(toolUseId))
    if (tool) return tool
  }
  const originUid = draft.originMessageUid
  const origin = originUid ? rows.findIndex(row => row.role === "user"
    && [row.uid, ...(row.inputMessageUids ?? [])].includes(originUid)) : -1
  const createdAt = Date.parse(draft.createdAt)
  // Older drafts have no tool identity. Keep them in the corresponding turn
  // when that turn is visible, including when the tool activity is collapsed.
  const nearDraft = rows.findLastIndex((row, i) => i >= origin && Date.parse(row.timestamp) <= createdAt)
  return nearDraft < 0 ? null : anchors.findLast(node => node.dataset.discussionNoticeAnchor?.split(" ").includes(String(nearDraft))) ?? null
}

function OutreachApprovalNotices({ context }: {
  context?: Readonly<Record<string, unknown>>
}) {
  const discussionId = context?.discussionId
  if (typeof discussionId !== "string" || !discussionId || context?.inlineOutreach === true) return null
  const placement = Array.isArray(context?.rows) && context?.root
    ? { rows: context.rows as OutreachPlacement["rows"], root: context.root as OutreachPlacement["root"] } : undefined
  return <DiscussionOutreachApprovals key={discussionId} discussionId={discussionId}
    isStreaming={context?.isStreaming === true} placement={placement} />
}

function DiscussionOutreachApprovals({ discussionId, isStreaming, placement }: {
  discussionId: string
  isStreaming: boolean
  placement?: OutreachPlacement
}) {
  const [items, setItems] = useState<OutreachDraft[]>([])
  const [loadError, setLoadError] = useState("")
  const [anchors, setAnchors] = useState<Record<string, HTMLElement | null>>({})
  const listRequest = useRef<AbortController | null>(null)
  const refresh = useCallback(async () => {
    listRequest.current?.abort()
    const controller = new AbortController()
    listRequest.current = controller
    try {
      const response = await api<{ items: OutreachDraft[] }>(outreachApprovalsPath(discussionId) + "&includeResolved=true", {
        signal: controller.signal,
      })
      if (!controller.signal.aborted) {
        setItems(response.items)
        setLoadError("")
      }
    } catch (err) {
      if (controller.signal.aborted) return
      if (err instanceof DiscordApiError && [403, 404].includes(err.status)) {
        setItems([])
        setLoadError("")
      } else {
        setLoadError("Could not load Discord drafts.")
      }
    }
  }, [discussionId])

  useEffect(() => {
    void refresh()
    return () => listRequest.current?.abort()
  }, [isStreaming, refresh])

  const waiting = items.some(item => !["delivered", "discarded", "delivery_failed"].includes(outreachStatus(item)))
  useEffect(() => {
    if (!isStreaming && !waiting) return
    const tick = window.setInterval(() => {
      if (!document.hidden) void refresh()
    }, 4000)
    return () => window.clearInterval(tick)
  }, [isStreaming, waiting, refresh])

  useLayoutEffect(() => {
    if (!placement) return
    const next = Object.fromEntries(items.map(draft => [draft.messageUid, outreachAnchor(draft, placement)]))
    setAnchors(previous => Object.keys(previous).length === Object.keys(next).length
      && Object.entries(next).every(([uid, element]) => previous[uid] === element) ? previous : next)
  }, [items, placement])

  return (
    <>
      {loadError && <p role="alert" className="text-xs text-text-muted">{loadError}</p>}
      {items.map(draft => {
        const card = <OutreachApprovalCard key={draft.messageUid} draft={draft} discussionId={discussionId} onChanged={refresh} />
        const anchor = anchors[draft.messageUid]
        return anchor?.isConnected ? createPortal(card, anchor, draft.messageUid) : card
      })}
    </>
  )
}

function OutreachApprovalCard({ draft, discussionId, onChanged }: {
  draft: OutreachDraft
  discussionId: string
  onChanged: () => Promise<void>
}) {
  const [editing, setEditing] = useState(false)
  const [text, setText] = useState("")
  const [editRevision, setEditRevision] = useState(0)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const revision = draft.revision ?? 0
  const state = outreachStatus(draft)
  const pending = state === "held" || state === "review_unavailable"
  const settled = state === "delivered" || state === "discarded"
  const destination = draft.channelKind === "dm"
    ? draft.channelName : `${draft.guildName ? `${draft.guildName} / ` : ""}#${draft.channelName}`

  async function decide(action: "release" | "discard" | "edit") {
    setBusy(true)
    setError("")
    try {
      if (action === "edit") {
        const path = `/bindings/${encodeURIComponent(draft.bindingEntityId)}/messages/${encodeURIComponent(draft.messageUid)}/edit?discussionId=${encodeURIComponent(discussionId)}`
        await api(path, { method: "POST", body: JSON.stringify({ content: text, expectedRevision: editRevision }) })
        setEditing(false)
      } else {
        const path = action === "release"
          ? releaseHeldReplyPath(draft.bindingEntityId, draft.messageUid, discussionId)
          : discardHeldOutreachPath(draft.bindingEntityId, draft.messageUid, discussionId)
        await api(path + `&expectedRevision=${revision}`, { method: "POST" })
      }
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not update this Discord draft.")
    } finally {
      await onChanged()
      setBusy(false)
    }
  }

  return (
    <ChatApprovalFrame pending={pending} {...OUTREACH_STATUS[state]} role={pending ? "group" : "status"}
      aria-label={`Discord draft for ${destination}`} data-slot="discord-outreach-approval" aria-busy={busy}>
      <p className="mt-1 break-words text-text-primary">{draft.channelKind === "dm" ? "Discord DM to " : "Discord post in "}{destination}</p>
      {pending && <p className="mt-1 text-text-muted">{outreachReason(draft.sentinel)}</p>}
      {draft.statusAt && settled && <time className="mt-1 block text-text-muted" dateTime={draft.statusAt}>
        {new Date(draft.statusAt).toLocaleString()}
      </time>}
      {editing ? (
        <label className="mt-1 block text-text-muted">
          Draft
          <textarea className="mt-1 block w-full rounded border border-border bg-surface px-2 py-1.5 text-text-primary"
            rows={4} value={text} maxLength={16000} onChange={event => setText(event.target.value)} />
        </label>
      ) : (
        <details className="mt-1 text-text-muted" open={pending || undefined}>
          <summary className="cursor-pointer">Draft</summary>
          <div className="mt-1 max-h-48 overflow-auto rounded bg-overlay-6 px-2 py-1.5 text-text-primary">
            {draft.deliveryChunks.map((chunk, index) => <p key={index} className="whitespace-pre-wrap break-words">{chunk}</p>)}
            {draft.outputAssets.length > 0 && (
              <ul aria-label="Discord attachments" className="mt-2 flex flex-wrap gap-2">
                {draft.outputAssets.map((asset, index) => {
                  const preview = outreachAssetImagePath(asset.assetId)
                  return <li key={`${asset.assetId}-${index}`} className="max-w-40 break-words">
                    {preview && <img className="max-h-24 rounded object-contain" loading="lazy" src={preview} alt="" />}
                    <span>{asset.description || "Attachment"}</span>
                  </li>
                })}
              </ul>
            )}
          </div>
        </details>
      )}
      {pending && !draft.canRelease && <p className="mt-1 text-text-muted">The original Discord session is unavailable.</p>}
      {!settled && (
        <div className="mt-2.5 flex flex-wrap gap-1.5">
          {editing ? (
            <>
              <Button size="sm" disabled={busy || !text.trim() || editRevision !== revision}
                onClick={() => void decide("edit")}>Save and check</Button>
              <Button size="sm" variant="outline" disabled={busy} onClick={() => setEditing(false)}>Cancel</Button>
            </>
          ) : (
            <>
              {draft.canRelease && <Button size="sm" disabled={busy} onClick={() => void decide("release")}>
                {state === "approved" || state === "delivery_failed" ? "Retry release" : "Release to Discord"}
              </Button>}
              {pending && draft.canRelease && draft.canDiscard && draft.revision !== undefined && (
                <Button size="sm" variant="secondary" disabled={busy} onClick={() => {
                  setText(draft.deliveryContent ?? draft.deliveryChunks.join("\n"))
                  setEditRevision(revision)
                  setEditing(true)
                }}>Edit</Button>
              )}
              {draft.canDiscard && <Button size="sm" variant="outline" disabled={busy}
                onClick={() => void decide("discard")}>Discard</Button>}
            </>
          )}
        </div>
      )}
      {editing && editRevision !== revision && <p role="alert" className="mt-2 text-xs text-amber-300">
        This draft changed. Cancel and reopen Edit to review the latest version.
      </p>}
      {error && <p role="alert" className="mt-2 text-xs text-red-400">{error}</p>}
    </ChatApprovalFrame>
  )
}

export function Page() {
  const [bots, setBots] = useState<Bot[]>([])
  const [bindings, setBindings] = useState<Binding[]>([])
  const [bindingCursor, setBindingCursor] = useState<string | null>(null)
  const [bindingCursorHistory, setBindingCursorHistory] = useState<Array<string | null>>([])
  const [bindingNextCursor, setBindingNextCursor] = useState<string | null>(null)
  const [bindingsLoading, setBindingsLoading] = useState(true)
  const [selectedBindingId, setSelectedBindingId] = useState<string | null>(null)
  const [publicThreads, setPublicThreads] = useState<PublicNovaThread[] | null>(null)
  const [selectedPublicRef, setSelectedPublicRef] = useState<string | null>(null)
  const [agentFilter, setAgentFilterState] = useState<string | null>(() =>
    window.localStorage.getItem("leaf-discord-agent-filter"))
  const [mobileTab, setMobileTab] = useState(0)
  const [configuring, setConfiguring] = useState(false)
  const [messages, setMessages] = useState<MessageBlock[]>([])
  const [authors, setAuthors] = useState<Record<string, DiscordAuthor>>({})
  const [outbound, setOutbound] = useState<Record<string, DiscordOutboundStatus>>({})
  const [transcriptLoading, setTranscriptLoading] = useState(false)
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const refreshGeneration = useRef(0)

  const refresh = useCallback(async () => {
    const generation = ++refreshGeneration.current
    const [botResult, bindingResult] = await Promise.all([
      api<{ items: Bot[] }>("/bots"),
      api<BindingPage>(discordBindingsRequestPath(agentFilter, bindingCursor)),
    ])
    const publicAgentId = effectivePublicAgentId(
      agentFilter,
      botResult.items.map((bot) => ({ id: bot.config.agentId })),
    )
    const publicResult = await fetch(publicThreadsRequestUrl(publicAgentId)).then(async (response) => {
        if (response.status === 404 || response.status === 403) return null
        if (!response.ok) throw new Error(`Leaf Community HTTP ${response.status}`)
        return await response.json() as { items: PublicNovaThread[] }
      }).catch(() => null)
    if (generation !== refreshGeneration.current) return
    setBots(botResult.items)
    setBindings(bindingResult.items)
    setBindingNextCursor(bindingResult.nextCursor ?? null)
    setPublicThreads(publicResult
      ? publicThreadsForAgent(publicResult.items, publicAgentId)
      : null)
  }, [agentFilter, bindingCursor])

  useEffect(() => {
    let active = true
    setBindingsLoading(true)
    void refresh()
      .catch((reason) => setError(String(reason.message ?? reason)))
      .finally(() => {
        if (active) setBindingsLoading(false)
      })
    const timer = window.setInterval(() => void refresh().catch(() => {}), 5000)
    return () => {
      active = false
      window.clearInterval(timer)
    }
  }, [refresh])

  const loadTranscript = useCallback(async (bindingId: string, showSpinner = false) => {
    if (showSpinner) setTranscriptLoading(true)
    try {
      const result = await api<{ messages: DiscordTranscriptMessage[] }>(`/bindings/${bindingId}/transcript`)
      const projection = projectDiscordTranscript(result.messages)
      setOutbound(projection.outbound)
      setMessages(projection.messages)
      setAuthors(projection.authors)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : String(reason))
    } finally {
      if (showSpinner) setTranscriptLoading(false)
    }
  }, [])

  const loadPublicTranscript = useCallback(async (threadRef: string, showSpinner = false) => {
    if (showSpinner) setTranscriptLoading(true)
    try {
      const response = await fetch(`/api/apps/leaf-commons/threads/${encodeURIComponent(threadRef)}`)
      const payload = await response.json().catch(() => ({}))
      if (!response.ok) throw new Error(payload.message ?? payload.error ?? `HTTP ${response.status}`)
      const projection = projectPublicNovaMessages((payload as PublicNovaConversation).messages)
      setOutbound({})
      setMessages(projection.messages)
      setAuthors(projection.authors)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : String(reason))
    } finally {
      if (showSpinner) setTranscriptLoading(false)
    }
  }, [])

  useEffect(() => {
    if (!selectedBindingId || selectedPublicRef) {
      setMessages([])
      setAuthors({})
      return
    }
    void loadTranscript(selectedBindingId, true)
    const timer = window.setInterval(() => void loadTranscript(selectedBindingId), 2500)
    return () => window.clearInterval(timer)
  }, [loadTranscript, selectedBindingId, selectedPublicRef])

  useEffect(() => {
    if (!selectedPublicRef) return
    void loadPublicTranscript(selectedPublicRef, true)
    const timer = window.setInterval(() => void loadPublicTranscript(selectedPublicRef), 2500)
    return () => window.clearInterval(timer)
  }, [loadPublicTranscript, selectedPublicRef])

  const resolveDiscordAuthor = useCallback(
    (id: string) => authors[id],
    [authors],
  )

  const selectBinding = useCallback((id: string) => {
    setSelectedBindingId(id)
    setSelectedPublicRef(null)
    setMobileTab(1)
  }, [])

  const selectPublicThread = useCallback((threadRef: string) => {
    setSelectedPublicRef(threadRef)
    setSelectedBindingId(null)
    setConfiguring(false)
    setMobileTab(1)
  }, [])

  const setAgentFilter = useCallback((id: string | null) => {
    setAgentFilterState(id)
    setPublicThreads(null)
    setSelectedPublicRef(null)
    setBindings([])
    setBindingCursor(null)
    setBindingCursorHistory([])
    setBindingNextCursor(null)
    setMessages([])
    setAuthors({})
    if (id) window.localStorage.setItem("leaf-discord-agent-filter", id)
    else window.localStorage.removeItem("leaf-discord-agent-filter")
  }, [])

  const showNextBindingPage = useCallback(() => {
    if (!bindingNextCursor) return
    setBindingCursorHistory((history) => [...history, bindingCursor])
    setBindingCursor(bindingNextCursor)
    setBindingNextCursor(null)
    setBindings([])
    setSelectedBindingId(null)
  }, [bindingCursor, bindingNextCursor])

  const showPreviousBindingPage = useCallback(() => {
    if (bindingCursorHistory.length === 0) return
    setBindingCursor(bindingCursorHistory[bindingCursorHistory.length - 1])
    setBindingCursorHistory(bindingCursorHistory.slice(0, -1))
    setBindingNextCursor(null)
    setBindings([])
    setSelectedBindingId(null)
  }, [bindingCursorHistory])

  const visibleBindings = agentFilter
    ? bindings.filter((binding) => binding.agentId === agentFilter)
    : bindings

  useEffect(() => {
    if (selectedPublicRef) return
    setSelectedBindingId((current) => current
      && visibleBindings.some((binding) => binding.entityId === current)
        ? current : visibleBindings[0]?.entityId ?? null)
  }, [agentFilter, bindings, selectedPublicRef])

  useEffect(() => {
    if (agentFilter && !bots.some((bot) => bot.config.agentId === agentFilter))
      setAgentFilter(null)
  }, [agentFilter, bots, setAgentFilter])

  async function releaseReply(binding: Binding, messageUid: string) {
    setBusy(true)
    setError(null)
    try {
      await api(releaseHeldReplyPath(binding.entityId, messageUid), { method: "POST" })
      await loadTranscript(binding.entityId)
      setNotice("Reply released; it is on its way to Discord.")
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : String(reason))
    } finally {
      setBusy(false)
    }
  }

  async function clearBinding(binding: Binding) {
    setBusy(true)
    setError(null)
    try {
      const cleared = await api<Binding>(`/bindings/${binding.entityId}/clear`, { method: "POST" })
      await refresh()
      setSelectedBindingId(cleared.entityId)
      await loadTranscript(cleared.entityId, true)
      setNotice(`Conversation ${binding.conversationId} now has a fresh generation.`)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : String(reason))
    } finally {
      setBusy(false)
    }
  }

  if (!bots) {
    return <div className="flex h-full items-center justify-center text-sm text-text-muted">Loading Discord bridge...</div>
  }

  const selectedBinding = visibleBindings.find((binding) => binding.entityId === selectedBindingId) ?? null
  const selectedPublicThread = publicThreads?.find((thread) => thread.threadRef === selectedPublicRef) ?? null
  const publicAgentId = effectivePublicAgentId(agentFilter, bots.map((bot) => ({ id: bot.config.agentId })))
  const selectedBot = selectedPublicThread
    ? bots.find((bot) => bot.config.agentId === selectedPublicThread.agentId)
    : selectedBinding
    ? bots.find((bot) => bot.config.applicationId === selectedBinding.applicationId)
    : agentFilter
      ? bots.find((bot) => bot.config.agentId === agentFilter)
      : bots[0]
  const avatarUrl = selectedBot?.config.agentAvatarUrl ?? ""
  const visibleError = error ?? selectedBot?.status.lastError ?? selectedBot?.status.profileWarning
  const agents = bots.map((bot) => ({
    id: bot.config.agentId,
    name: bot.config.agentName ?? bot.config.agentId,
    avatarUrl: bot.config.agentAvatarUrl,
  }))

  const chatHeader = selectedPublicThread ? (
    <PanelHeader>
      <div className="flex min-w-0 flex-1 flex-col">
        <span className="truncate text-[14px] font-medium text-contrast">{selectedPublicThread.title}</span>
        <span className="truncate text-xs text-text-muted">
          {selectedPublicThread.agentName} · Leaf Community / #{selectedPublicThread.channelName} / {selectedPublicThread.scenario}
        </span>
      </div>
    </PanelHeader>
  ) : selectedBinding ? (
    <PanelHeader>
      <div className="flex min-w-0 flex-1 flex-col">
        <span className="truncate text-[14px] font-medium text-contrast">{selectedBinding.conversationName}</span>
        <span className="truncate text-xs text-text-muted">
          {selectedBinding.guildName ? `${selectedBinding.guildName} / ` : ""}
          {selectedBinding.kind.replace("_", " ")} / generation {selectedBinding.generation}
          {selectedBinding.sessionId ? ` / session ${selectedBinding.sessionId}` : ""}
        </span>
      </div>
      <Button variant="ghost" size="sm" disabled={busy} onClick={() => clearBinding(selectedBinding)}>
        <i className="ph-bold ph-arrow-counter-clockwise text-xs" />
        Clear
      </Button>
    </PanelHeader>
  ) : null

  const chatArea = !selectedBinding && !selectedPublicThread ? (
    <div className="flex flex-1 items-center justify-center text-text-muted">
      <div className="text-center">
        <i className="ph-bold ph-discord-logo mb-3 text-3xl opacity-30" />
        <p className="text-sm">Select a Discord discussion.</p>
      </div>
    </div>
  ) : transcriptLoading && messages.length === 0 ? (
    <div className="flex flex-1 items-center justify-center text-text-muted">
      <div className="text-center">
        <i className="ph-bold ph-spinner mb-3 animate-spin text-2xl opacity-40" />
        <p className="text-sm">Loading canonical transcript...</p>
      </div>
    </div>
  ) : (
    <ChatPanel
      messages={messages}
      isStreaming={false}
      isReconnecting={false}
      interrupting={false}
      resumePending={false}
      sessionId={selectedBinding?.sessionId ?? selectedBinding?.entityId ?? selectedPublicThread!.threadRef}
      persistQueue={false}
      disabled
      hideComposer
      header={chatHeader}
      assistantAvatar={avatarUrl}
      resolveAgentInfo={resolveDiscordAuthor}
      renderMessageExtra={selectedPublicThread
        ? (block) => <PublicNovaOutcomeStatus block={block} />
        : (block) => {
          const messageUid = blockMessageUid(block)
          const status = outbound[messageUid]
          return status && selectedBinding
            ? <HeldReplyNotice
              status={status}
              busy={busy}
              onRelease={() => void releaseReply(selectedBinding, messageUid)}
            />
            : null
        }}
    />
  )

  const sidebar = (
    <>
      <PanelHeader title="Discord discussions">
        <AgentFilter
          agents={agents}
          selectedId={agentFilter}
          onSelect={setAgentFilter}
        />
        <div
          role="status"
          aria-label={`Discord ${selectedBot?.status.state ?? "not configured"}`}
          title={`Discord ${selectedBot?.status.state ?? "not configured"}`}
          className="relative size-9 shrink-0"
        >
          {avatarUrl
            ? <img src={avatarUrl} alt={`${selectedBot?.config.agentName ?? "Agent"} Discord bot`} className="size-9 rounded-full object-cover" />
            : <span className="flex size-9 items-center justify-center rounded-full bg-overlay-6 text-text-muted"><i className="ph-bold ph-robot" /></span>}
          <span className={`absolute -bottom-0.5 -right-1 flex h-4 min-w-5 items-center justify-center rounded-full border-2 border-surface px-1 text-[9px] text-white ${selectedBot?.status.state === "connected" ? "bg-accent-teal" : selectedBot?.status.state === "error" ? "bg-destructive" : "bg-text-disabled"}`}>
            <i className="ph-fill ph-discord-logo" aria-hidden="true" />
          </span>
        </div>
        <Button
          variant={configuring ? "secondary" : "ghost"}
          size="icon"
          disabled={!selectedBot}
          aria-label={`Configure ${selectedBot?.config.agentName ?? "Discord Agent"} behavior`}
          title="Configure Agent behavior"
          onClick={() => {
            setConfiguring(true)
            setMobileTab(1)
          }}
        >
          <i className="ph-bold ph-sliders-horizontal text-sm" />
        </Button>
      </PanelHeader>
      {(notice || visibleError) && (
        <div className={`border-b px-4 py-2 text-xs ${visibleError ? "border-destructive-a20 bg-destructive-a10 text-destructive" : "border-accent-teal-a20 bg-accent-teal-a10 text-accent-teal"}`}>
          {visibleError ?? notice}
        </div>
      )}
      <div className="min-h-0 flex-1 overflow-hidden">
        <div className="h-full overflow-y-auto">
          {publicThreads && <section aria-label={publicAgentId
            ? `${selectedBot?.config.agentName ?? "Agent"} Leaf Community discussions`
            : "All Agents Leaf Community discussions"}>
            <div className="px-4 pb-1 pt-3">
              <div className="text-[11px] font-semibold uppercase tracking-wide text-text-muted">
                {DISCORD_PRODUCT_COPY.communityTitle}
              </div>
              <div className="mt-0.5 text-[11px] leading-tight text-text-disabled">
                {DISCORD_PRODUCT_COPY.communitySubtitle}
              </div>
            </div>
            <ItemList
              items={publicThreads}
              keyFn={(thread) => thread.threadRef}
              emptyMessage={DISCORD_PRODUCT_COPY.communityEmpty}
              renderItem={(thread) => <ItemListRow
                selected={thread.threadRef === selectedPublicRef}
                onClick={() => selectPublicThread(thread.threadRef)}
                icon={<i className="ph-bold ph-globe-hemisphere-west" />}
                title={thread.title}
                subtitle={publicThreadListSubtitle(thread, publicAgentId === null)}
                trailing={Boolean(thread.unread)
                  ? <span className="min-w-5 rounded-full bg-primary px-1.5 text-center text-[10px] text-primary-foreground">{typeof thread.unread === "number" ? thread.unread : "•"}</span>
                  : null}
              />}
            />
          </section>}
          <section aria-label="Discord servers and messages">
            <div className="px-4 pb-1 pt-3">
              <div className="text-[11px] font-semibold uppercase tracking-wide text-text-muted">
                {DISCORD_PRODUCT_COPY.conversationsTitle}
              </div>
              <div className="mt-0.5 text-[11px] leading-tight text-text-disabled">
                {DISCORD_PRODUCT_COPY.conversationsSubtitle}
              </div>
            </div>
            <ItemList
              items={visibleBindings}
              keyFn={(binding) => binding.entityId}
              emptyMessage={bindingsLoading
                ? "Loading Discord discussions…"
                : "A discussion appears after its first eligible Discord message."}
              renderItem={(binding) => (
                <ItemListRow
                  selected={binding.entityId === selectedBindingId}
                  onClick={() => selectBinding(binding.entityId)}
                  icon={binding.iconUrl
                    ? <img src={binding.iconUrl} alt="" className="size-full rounded-full object-cover" />
                    : <i className={binding.kind === "dm" ? "ph-bold ph-user" : binding.kind === "thread" ? "ph-bold ph-chats-teardrop" : "ph-bold ph-hash"} />}
                  title={binding.conversationName}
                  subtitle={binding.guildName
                    ? `${binding.guildName} / ${binding.kind.replace("_", " ")}`
                    : binding.kind.replace("_", " ")}
                  trailing={<span className={`size-2 rounded-full ${binding.sessionId ? "bg-accent-teal" : "bg-overlay-15"}`} title={binding.sessionId ? "Persistent session attached; resumes on demand" : "Waiting for first message"} />}
                />
              )}
            />
            {(bindingCursorHistory.length > 0 || bindingNextCursor) && (
              <div className="flex items-center justify-between border-t border-border px-3 py-2">
                <Button
                  variant="ghost"
                  size="xs"
                  disabled={bindingsLoading || bindingCursorHistory.length === 0}
                  onClick={showPreviousBindingPage}
                >
                  <i className="ph-bold ph-caret-left" aria-hidden="true" />
                  Previous
                </Button>
                <span className="text-[11px] text-text-disabled">
                  Page {bindingCursorHistory.length + 1}
                </span>
                <Button
                  variant="ghost"
                  size="xs"
                  disabled={bindingsLoading || !bindingNextCursor}
                  onClick={showNextBindingPage}
                >
                  Next
                  <i className="ph-bold ph-caret-right" aria-hidden="true" />
                </Button>
              </div>
            )}
          </section>
        </div>
      </div>
    </>
  )

  return (
    <div className="h-full min-h-0">
      <MasterDetailLayout
        layoutKey="leaf-discord-discussions"
        mobileLabels={["Discussions", "Chat"]}
        mobileTab={mobileTab}
        onMobileTabChange={setMobileTab}
        sidebar={sidebar}
        detail={configuring && selectedBot
          ? <DiscordBehaviorPanel
              botId={selectedBot.config.botId}
              onClose={() => setConfiguring(false)}
            />
          : chatArea}
      />
    </div>
  )
}

function AgentFilter({ agents, selectedId, onSelect }: {
  agents: Array<{ id: string; name: string; avatarUrl?: string }>
  selectedId: string | null
  onSelect: (id: string | null) => void
}) {
  const unique = Array.from(new Map(agents.map((agent) => [agent.id, agent])).values())
  const selected = unique.find((agent) => agent.id === selectedId)
  if (unique.length < 2) return null
  return <DropdownMenu>
    <DropdownMenuTrigger className="flex items-center gap-1.5 rounded-md px-2 py-1 text-xs font-medium text-text-muted transition-colors hover:bg-overlay-5 hover:text-text">
      {selected?.avatarUrl
        ? <img src={selected.avatarUrl} alt="" className="size-4 rounded-full object-cover" />
        : <i className="ph-bold ph-users text-[10px]" />}
      <span>{selected?.name ?? "All agents"}</span>
      <i className="ph-bold ph-caret-down text-[8px] opacity-50" />
    </DropdownMenuTrigger>
    <DropdownMenuContent align="start" sideOffset={4}>
      <DropdownMenuItem onClick={() => onSelect(null)} className={!selectedId ? "text-primary" : ""}>
        <i className="ph-bold ph-users size-4 text-center" />
        All agents
      </DropdownMenuItem>
      {unique.map((agent) => <DropdownMenuItem
        key={agent.id}
        onClick={() => onSelect(agent.id)}
        className={selectedId === agent.id ? "text-primary" : ""}
      >
        {agent.avatarUrl
          ? <img src={agent.avatarUrl} alt="" className="size-4 rounded-full object-cover" />
          : <i className="ph-bold ph-user-circle size-4 text-center" />}
        {agent.name}
      </DropdownMenuItem>)}
    </DropdownMenuContent>
  </DropdownMenu>
}

export const plugin: LeafAppPlugin = {
  id: "leaf-discord",
  extensions: { discord: Page, "discord-outreach-approvals": OutreachApprovalNotices, "discord-outreach-inline": OutreachApprovalNotices },
  settingsPanel: { Component: DiscordSettingsPanel },
}
