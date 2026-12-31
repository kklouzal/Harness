# Attention and browser notifications

## Durable questions

`ask_user` asks 1 to 96 questions in one call and ends the current turn. Each question has a `prompt`, optional `choices` (2 to 12) and optional `allow_multiple`; without choices it asks for text. A typed answer is always possible, whatever the choices, so the model offers no "Other" choice. Surrounding whitespace is trimmed; a bare string choice is read as its label and an empty or `null` choice description as omitted, with a result `note` naming the canonical object form. Rejections name the question and the field (and choice number) to change. The earlier form with one question at the top level (`prompt`, `choices`, `allow_multiple` and its aliases) is still read, and `allow_custom_response` is ignored.

Each call is one pending record (`pending_user_questions`). It survives reconnects and restarts and ends only when it is answered, when the user dismisses it, when its turn is rewound or deleted, or when the context is cleared. Any other message, from the web, a channel, the queue, steering, a command or a timer, is an ordinary turn and leaves it open. The new turn's [status block](context.md#context_status) then says in one line which questions are still unanswered, so the agent neither asks again nor takes the message for an answer. While a question is open Harness does not continue a [goal](commands.md#goals) or the [task ledger](coding.md#the-task-ledger) by itself.

A conversation can have several open calls, at most 20; the next one is refused with that reason. The web shows them together above the message box, oldest first ([answering a question](api.md#answering-a-question)); channels show one question at a time ([channels](channels.md#answering-a-question)).

The browser’s owner-scoped attention stream refreshes its pending-question set on connection and drives the Chat badge, title and in-page toasts. The badge and title count calls ("1 question needs an answer"); the conversation list shows each waiting conversation once, with the number of its open questions when there are several. This works without browser push permission. SSE is transient presentation; PostgreSQL retains pending attention.

A [device confirmation](companion.md#device-protections) waiting for the owner needs attention the same way: it sends a `needs_input` notification (push and in-page toast, under the question preference) when it is created, pushed only while it is still pending; the event carries `deviceConfirmationId`, so the toast says the agent needs approval (the push shows Harness's fixed text, as every push does), and the attention state lists the conversations holding pending confirmations (`deviceConfirmations`), which the web UI counts in the navigation badge and the tab title with the questions and lists under **Needs approval** in the conversation rail. Its notification has no run, so it never takes the place of the run's own notification, and it gets no reminder: the confirmation expires first.

A failed explicit memory request (a remember, revise or forget the user or the agent asked for, which a requeue in Memory status would schedule) is counted the same way (`memoryRequests`) and listed under **Memory requests failed** as "A memory request failed: …" with the next step; it opens Memory Wiki → Memory status for its agent, and leaves the list when it is requeued or superseded by a new identical request (the user's or the agent's `memory_edit`), while that one waits and after it is curated. It sends no push. There is no separate dismissal.

An agent's [heartbeat](execution.md#agent-heartbeat) notifies only when it has a report (`turn_completed`), when five failures in a row switched it off (`turn_failed`), and when it asks a question. A quiet or failed beat creates no event. The two events carry `heartbeat: true`, so the in-page toast names the heartbeat; the push shows Harness's fixed text.

A turn that Harness continues by itself sends no completion notification: one that a [goal](commands.md#goals) or the [task ledger](coding.md#the-task-ledger) sends on. The turn that ends or pauses the goal sends its usual one, so a goal of many turns notifies once.

One reminder becomes due **900 seconds** after a question is saved, one for each call. The worker persists that reminder before publication. It is notification-only: it does not wake an LLM or create a run. Answer/dismissal removes that call's notification retries; pending questions do not age-expire on their own.

## Web Push setup

Configure the full stable VAPID tuple: a URL-safe base64 uncompressed 65-byte P-256 public point, matching 32-byte private scalar, and absolute `https:` or `mailto:` contact URI. The private key belongs in the server’s secret store, not the web bundle or documentation. Replacing the pair invalidates old subscriptions; re-enable on affected browsers.

Use a trustworthy origin: `http://localhost` for local development, otherwise correctly trusted HTTPS. A plain LAN-IP HTTP site or a clicked-through certificate warning is not equivalent. The [Kubernetes runbook](../deploy/kubernetes/sites/home/README.md#https-and-browser-notifications) covers its private-CA setup.

Once enabled, **Send test notification** (Account → Notifications) asks the server for one push to this browser and reports the push service's answer; the notification reads "Test notification: desktop notifications work in this browser." It creates no attention event. If the push service accepted it and nothing appears, the cause is the site permission or the operating system's notification settings.

The **Enable desktop notifications** button requests permission through explicit user action. Registration waits for that specific service worker to have an active worker before subscribing; it does not wait indefinitely for an unrelated worker. Native browser/OS notification settings remain independent of Harness’s preference.

Each identity can have up to 32 subscriptions. An endpoint belongs to one Harness identity at a time; endpoints are validated against supported browser push services rather than permitting arbitrary HTTPS server-side requests. Transient sends retry at most five times, expired 404/410 endpoints are removed, and payloads contain bounded status/display metadata and an in-app deep link—not prompt/answer text. Question TTL is at most 24 hours at the push service, other turn TTL at most one hour.

## On computers with the companion

A connected [native companion](companion.md#notifications) shows the same events as notifications of the desktop, with no browser open and no Web Push. It needs no VAPID keys and sends nothing over the internet: the events travel over the companion's own connection. The person switches them in the companion's **Settings**, for that computer. The companion's own window takes no Web Push, and **Account → Notifications** there says so. A browser with push enabled on the same computer shows its own beside them.

## Preferences and disabling

Browser preferences independently select question, completion and failure/cancellation categories. Local cache writes are best effort; a successful subscription is not reported as absent merely because storage is blocked. Browser unsubscription occurs before bounded server cleanup, so an offline server or inaccessible local storage does not prevent the user from disabling that endpoint. Actual browser-unsubscribe failure stays visible.

A native notification and an in-page toast are separate channels. A completed HTTP push operation is not proof that the OS displayed it or the user read it.

Push delivery does not follow service redirects. Responses are classified by status and headers; error bodies are discarded rather than retained or read without a deadline. The worker owns its HTTP client and VAPID signer until outstanding delivery work has stopped, then releases both. These transport receipts still do not prove notification display.

## Troubleshooting

Check the HTTPS trust chain and secure-context status, site notification permission, the exact service-worker activation stage, VAPID consistency, endpoint validation and OS/enterprise notification policy. Distinguish browser subscription rejection from server registration failure. Do not repeatedly invoke LLM work to test a notification or bypass managed policy.

## Implementation reference

[`UserNotifications.cs`](../src/Harness.Server/UserNotifications.cs); [`notifications.ts`](../web/src/notifications.ts); [`service-worker.js`](../web/public/service-worker.js).

[Documentation index](README.md) · [Project README](../README.md)
