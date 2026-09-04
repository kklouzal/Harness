# User attention and notifications

Harness treats `ask_user` as durable interaction state. A successful terminal
`ask_user` call atomically completes its run and records one pending question for
the conversation. That row remains until user input is durably accepted (as a
normal turn, standalone user message, or provider-acknowledged steering
follow-up) or the question is explicitly dismissed. Internal timer, cron, and
job-completion turns do not clear or supersede it.

The web UI opens one owner-scoped global SSE stream. It receives the current
pending-question set on every connection, updates the Chat badge and document
title, and shows short in-page toasts for new questions and terminal turns. This
works over the existing HTTP deployment and does not require notification
permission. SSE is a live presentation path, not a durable event replay log;
pending attention is recovered from PostgreSQL whenever the stream reconnects.

Exactly one reminder becomes due 900 seconds after a question is persisted. The
worker records that reminder durably before publishing it. It is notification
only: it never creates a conversation run, wakes a provider, or spends model
tokens. Answering or dismissing the question removes queued notification retries
for it. Questions themselves do not expire automatically.

## Web Push

Web Push is optional. When configured, Settings lets a user enable notifications
for the current browser and independently select questions, completed turns, and
failed/cancelled turns. Subscriptions and retry state are durable in PostgreSQL.
A browser endpoint belongs to one Harness identity at a time, and each identity
is limited to 32 browser subscriptions.
Harness retries transient push-service failures at most five times, removes
endpoints rejected as expired (`404` or `410`), retains question pushes for at
most 24 hours at the push service, and retains other turn pushes for at most one
hour. Payloads contain only agent/conversation display names, a concise status,
opaque IDs, and an in-app deep link—never prompt or answer text.

The server accepts only HTTPS endpoints belonging to the mainstream browser push
services used by Chromium, Firefox, Safari, and Windows. This avoids turning the
subscription API into an arbitrary server-side request primitive. Notification
permission is requested only by the explicit **Enable desktop notifications**
button. The service worker shows the native notification whether the page is
open or closed; the independent in-page toast remains available without Web
Push.

Configure a stable VAPID P-256 key pair and contact URI together:

- `WebPush:PublicKey`: URL-safe base64, uncompressed 65-byte public point.
- `WebPush:PrivateKey`: URL-safe base64, 32-byte private scalar.
- `WebPush:Subject`: absolute `https:` or `mailto:` contact URI.

The private key must remain in a secret store. Rotating the pair invalidates
existing browser subscriptions; users can enable notifications again to replace
a subscription whose application-server key no longer matches.

Service workers, PushManager, and the browser Notifications API require a secure
context. `http://localhost` is suitable for local development, but a LAN IP over
plain HTTP is not. A production deployment therefore needs an HTTPS origin whose
certificate is trusted by the user's browser. See the Kubernetes deployment
guide for the VAPID Secret and ingress prerequisites.
