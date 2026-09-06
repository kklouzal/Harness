# Cloak SDK: Harness P0/P1 handoff

Based on the **0.5.0 audit dated 2026-09-06**, not a new SDK-release check.
These are proposed Harness-impact priorities, not Cloak's assigned severities.
Evidence, affected methods and verification limits are in the
[full findings ledger](cloak-sdk-deficiencies.md). An upstream bug can also be a
Harness blocker; those are separate classifications, not competing categories.

## P1 presence follow-up — investigation and feature blocker

Follow-up presence requirements (2026-09-06, SDK latest still 0.5.0):
**P1 investigation:** bot is reported offline despite Harness awaiting an
acknowledged online base status and reporting a ready runtime. Upstream cause is
not established. **P1 feature blocker:** no documented custom-status text setter
for the requested `Operating SkyNet..`. See tracking entries PR1/PR2 in the full
ledger. Neither is a confirmed P0.

## P0 — confirmed production emergency

**None established by this audit.** No production outage, compromise or live
data-loss incident was demonstrated. Some defects are serious, but local
workarounds and source-level findings do not justify calling them active P0s.

## P1 — unresolved blockers to specific Harness guarantees

These do not mean all Cloak integration is blocked. They prevent the stated
reliability/resource guarantees; current mitigations are not complete fixes.

| ID | Actual defect / missing contract | Harness impact today | Required upstream fix |
| --- | --- | --- | --- |
| **H1** | History cursors discard identity at equal timestamps. | Cannot guarantee complete conversation recovery at saturated timestamp boundaries. A warning cannot recover missing messages. | Stable identity-bearing/opaque pagination cursor and explicit completeness metadata. |
| **F4** | Downloads buffer the entire response before the application can enforce its size limit. | Cannot enforce a pre-allocation download memory bound through the supported SDK. The 10 MiB accepted-file limit and HTTP timeout do not solve this. | Bounded streaming or `maxBytes` enforced while reading, with encryption overhead accounted for. |
| **F1** | File cancellation does not cover queue acquisition, final send and cleanup. | Cannot guarantee operation-wide cancellation/deadlines. Harness retains files and treats uncertain outcomes conservatively; work can outlive its caller. | Propagate cancellation through every phase, bound cleanup, and report definitely-unsent versus indeterminate outcomes. |
| **V4** | Voice attachment/native connection has no effective caller cancellation contract. | Cannot reliably cancel an individual stalled voice setup. Child termination is the final reclamation boundary, not graceful per-operation cancellation. | Cancellable attachment with bounded completion and cleanup of late native completion. |

## P1 — actual bugs requiring Harness workarounds or disabling a useful path

| ID | Actual bug | Harness workaround / affected functionality | Required upstream fix |
| --- | --- | --- | --- |
| **V1** | LiveKit key setter omits the required key. | Encrypted voice key installation requires a pinned, guarded first-party adapter using private runtime layout. **LiveKit owns the underlying defect; Cloak owns its supported-runtime/setup contract.** | Publish/support a working setter and public compatibility contract; retire instructions requiring vendor patching. |
| **V2** | Initial audio subscriptions can precede receive-handler registration. | Harness forces targeted unsubscribe/resubscribe to recover initially missed speakers. | Install handlers before connection or seed existing subscriptions with deduplication. |
| **V3** | Partial native connection failure can escape attachment cleanup. | Harness wraps connection itself in a cleanup boundary to avoid retaining native rooms after failure. | Own and clean up the room across every setup path, including `connect()` failures. |
| **H2** | Container point reads decode the child as its own parent; returned message actions inherit the wrong route. | Harness cannot use the new point-read path for thread/forum cards and activity. It retains bounded parent-addressed history reads instead. | Preserve actual parent and child identities in decoding and action closures. |
| **F3** | Raw transport errors omit delivery-certainty classification. | Harness must classify generic post-call errors as indeterminate, losing safe retries where a failure could have been proven pre-dispatch. | Typed definitely-unsent/indeterminate errors at the transport boundary. Truly ambiguous delivery must remain ambiguous. |

## P1 — bug plus incorrect documentation

**F2: incomplete upload rollback.** Some definitely-unsent local failures after
upload leave blobs behind, while the documentation promises broader rollback.
Suppressed deletion failures further hide cleanup problems. Harness validates
early but cannot guarantee SDK-owned remote cleanup. Fix the cleanup branches and
expose bounded cleanup failures; correct the documentation immediately. Do **not**
delete uploads belonging to an indeterminate send that may have succeeded.

Two further documentation corrections should accompany the relevant P1 fixes:

- **V1 setup instructions:** provide a supported working runtime instead of an
  installed-dependency patch prerequisite.
- **Receipt capability wording:** `sendAck: false` does not disable legacy echo
  receipts. State this explicitly so consumers do not discard working persistence
  confirmation. This is a documentation correction, not a broken receipt feature.

## Not P0/P1 for Harness today — keep in the full ledger

- **H3 is a real initialization bug**, but the bounded cold-DM history warm-up
  restores functionality. Recommend **P2** given its current limited extra-read
  cost; it is not an unresolved Harness feature blocker.
- **`fetchMembers()` is a real, documented backend bug.** Recommend **P2 for
  Harness** because current functionality does not require full enumeration;
  bounded name search is available. Other consumers may prioritize it higher.
- Typing-route documentation contradictions, clearer not-found error docs and
  scoped canonical-ID guidance are **P2 documentation/API usability** work.
- Per-participant decrypt diagnostics and native component expiry/retirement are
  **enhancement requests**, not demonstrated regressions. They would improve
  health reporting and stale-card UX; existing authorization remains enforced.
- Group DMs/video and disabled backend capabilities are **platform constraints**,
  not bugs to silently work around. Elevated moderation/administration features
  are not automatically Harness requirements.

Suggested first batch: **V1, H1, F4**, then **V2/V3/H2** and the operation-lifecycle
items **F1/V4/F2/F3**. This ordering is a judgment about foundational functionality
and reliability, not an assertion of observed production severity. Verification
remains source inspection and isolated tests; live encrypted/audio compatibility
tests still require an authorized test environment.
