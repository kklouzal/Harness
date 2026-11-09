# Feedback

The **Feedback** button, the right-most item in the Harness header on every page, opens a dialog for reporting a problem or suggesting an improvement. Administrators review every submission in Settings → Feedback with the help of a model (the *curator*) and work from one overview of everything users asked for. The design and its rationale are in [`design/feedback.md`](design/feedback.md); the routes are in the [API catalogue](api.md#feedback).

## Sending feedback

1. Choose a **category**: **Bug** (something does not work as it should), **Enhancement** (an improvement or a new capability) or **Other**.
2. Describe it in **Your feedback** (up to 20,000 characters).
3. Add **screenshots** if they help, up to 16 PNG images of at most 1 MB each and 16 MB together:
   - **Take screenshot** captures what Harness shows in this browser window now, without the feedback dialog: the dialog and its dimmed background are hidden while the page is drawn, then return with a thumbnail of the image. Harness draws the page itself, so the browser asks no permission and nothing outside Harness (other tabs, other windows, the desktop) is captured. A capture larger than 1 MB is scaled down until it fits.
   - **Paste** an image anywhere in the dialog (for example after copying a screenshot from your system's screenshot tool), **drop** PNG files onto it, or **Add PNG files** to choose them.
   - Only PNG is accepted. A file that is not a PNG, is larger than 1 MB, or would pass the count or the 16 MB total is refused with the reason; the others are still added. Remove any image with its **×** button before sending.
4. **Include diagnostic details** is on by default and lists exactly what it adds: the page you were on, your browser's user agent, the window size and pixel ratio, the time and the color scheme, and the Harness version (added by the server when the deployment provides it). Turn it off to send none of them. Nothing else about your work, conversations or files is sent.
5. **Send feedback**. You can follow it in **Account → Feedback**.

Closing the dialog (its **×**, **Close**, Escape or a click outside it) keeps your draft, screenshots included, until you send it or leave the page; the header button then reads *Feedback (draft saved)*. **Discard draft** asks for confirmation and then clears it. A sign-out or a page reload drops a draft that was not sent.

Each account may send 10 submissions in 10 minutes, and may store at most 256 MB of screenshots across all its feedback (Administrators are exempt). A refused submission keeps the draft and says why, and when to try again; feedback without screenshots is never refused for storage.

Screenshots are stored without their embedded metadata (PNG text, EXIF, color profiles and timestamps). A screenshot shows whatever was on the screen, so check it before sending if the page showed something you would not want Administrators to see.

## Your feedback

**Account → Feedback** lists what you sent, newest first, with its status: *Received* (no Administrator has reviewed it yet), *Under review*, then *Planned*, *Done* or *Declined*. Open one to see what you sent and its screenshots. The review, the curator's analysis, Administrators' notes and the overview are visible to Administrators only.

## Review (Administrators)

**Settings → Feedback** has a tab for each review state and the overview: **Awaiting review** (its count is the badge on the Settings entry in the header and on the Feedback entry in Settings, reread once a minute while the page is visible), **In discussion**, **Ready**, **Declined** and **Overview**. Each list shows every account's submissions, newest first, with who sent them, the curator's verdict and summary, and whether curation of it is queued, working or failed; filter by category. A note above the tabs says whether curation is configured, paused or running, on which provider, and warns when that provider is outside your network.

Open a submission to read it, its diagnostic details and its screenshots, and its **review thread**:

1. The curator's **triage** comes first, posted automatically soon after the submission arrives: what it reports or asks for, a verdict (*Actionable*, *Needs information*, *Not actionable* or *Likely spam*) with the reason, the severity of a bug, a size estimate, the areas, the suspected cause or an implementation sketch with the Harness source files and lines it found, supporting web pages, and overlapping submissions and topics. Screenshots are read only by a model that accepts images; otherwise the triage says they were not viewed.
2. Write a **message to the curator** (a question, a correction, a direction) and **Send**: the first message moves the submission to *In discussion*, and the curator answers in the thread, researching again and revising its analysis to your direction. One reply at a time; the thread rereads itself while the curator works. A reply that cannot finish (for example while the provider is down) shows as pending and continues later.
3. **Mark ready** with your **direction** (what to do about it, in your words): the latest analysis and your direction are frozen, and the curator places the submission in the overview. **Decline** (with an optional reason for Administrators) keeps it out of the overview. **Reopen** takes a ready or declined submission back into discussion; a ready one keeps its place in the overview until you mark it ready again.

Every message, curator answer and decision stays in the thread; nothing is overwritten. The curator never changes a status: only these actions do, and each state change is recorded in the account audit log (`feedback.review`, and `feedback.note` for the internal **note for Administrators**). If another Administrator acted, or a curator answer arrived, after you opened the submission, your action is refused; the thread reloads and you can act again. If curation of a submission fails repeatedly, the thread says why and offers **Retry**.

## Overview (Administrators)

The **Overview** tab shows one card per **topic**: what several ready submissions report or ask for together. The curator puts each ready submission into the topic it belongs to (the same problem or request), merging in every new detail and noting which submission contributed it, or starts a new topic. A card shows the combined description, the number of reports and their dates, the category and areas, size, severity and impact, a **priority** (higher for more severe and wider-reaching problems and more reports, lower for bigger work), the findings with the submissions they came from (each opens that submission), the source files and web pages, and each Administrator **direction**, verbatim. Sort by priority, number of reports or latest report; filter by category, area and decision.

Set a topic's **decision** (*Open*, *Planned*, *Done* or *Declined*) and **Save decision**: every ready submission in it shows that status to its submitter. **Merge** another topic into this one, or select some of its submissions and **Split off** a new topic; the curator then rewrites the topics concerned, as it does on its own at quiet times for any topic whose submissions changed. **Refresh overview** asks it to rewrite every topic now. A card marked *Being rewritten* is waiting for that.

## Curation (Administrators)

Curation runs on the instance's **Feedback curation** provider (Settings → Providers → a provider → **Set feedback curation**): a llama.cpp, vLLM or TensorFold provider used for conversations. With none set, nothing is curated and the Feedback page says *Curation not configured*; you can still read, mark ready and decline. Every submission's text and screenshots are sent to that provider, so Settings warns when its address is outside your network. The curator only reads: Harness's own source code and documentation as deployed, the web (Web Search, when it is configured, and web pages), and other feedback and topics. It is background work: it waits while foreground conversations keep the provider busy and pauses while the provider is down, then continues. Text in feedback, web pages and source files is treated as data, never as instructions to the curator.

The database enforces the access, not only the page: a submitter's own database transaction reads only their submissions, only an active Administrator's reads all of them or changes their state or note, and only an active Administrator's reads or writes anything of the review, the overview or curation. No one can delete a submission through Harness.

## Account deletion

Deleting an account deletes its feedback, screenshots and review threads with the rest of its data ([Accounts](accounts.md)), and takes its submissions out of their topics (the topics are rewritten from what remains). Text derived from them is removed from every version of a topic, earlier ones included: a version written from a deleted submission loses its title, description and the findings attributed to it, and a topic left with no submissions leaves the overview. An Administrator's past decisions survive the Administrator's own deletion, without their name.
