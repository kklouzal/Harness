# Feedback

The **Feedback** button, the right-most item in the Harness header on every page, opens a dialog for reporting a problem or suggesting an improvement. Administrators read every submission in Settings → Feedback and track it by status. The design and its rationale are in [`design/feedback.md`](design/feedback.md); the routes are in the [API catalogue](api.md#feedback).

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

Each account may send 10 submissions in 10 minutes. A refused submission keeps the draft and says when to try again.

Screenshots are stored without their embedded metadata (PNG text, EXIF, color profiles and timestamps). A screenshot shows whatever was on the screen, so check it before sending if the page showed something you would not want Administrators to see.

## Your feedback

**Account → Feedback** lists what you sent, newest first, with its status: *New*, *Triaged*, *Planned*, *Done*, *Declined* or *Duplicate*. Open one to see what you sent and its screenshots. Administrators' notes and which submission a duplicate repeats are visible to Administrators only.

## Triage (Administrators)

**Settings → Feedback** lists every account's submissions, newest first, with who sent them; filter by category and status. The Settings entry in the header and the Feedback entry in Settings show how many submissions are still *New* (reread once a minute while the page is visible).

Open a submission to read it, its diagnostic details and its screenshots (select one for a larger view, or open it full size). Change its **status** and **note for Administrators**, then **Save**. *Duplicate* needs the original chosen from the list; the original cannot itself be a duplicate, and choosing another status removes the link. If another Administrator saved the same submission after you opened it, the save is refused; reload and apply your change again. Every change is recorded in the account audit log (`feedback.update`).

The database enforces the access, not only the page: a submitter's own database transaction reads only their submissions, and only an active Administrator's reads all of them or changes a status or note. No one can delete a submission through Harness.

## Account deletion

Deleting an account deletes its feedback and screenshots with the rest of its data ([Accounts](accounts.md)). Another account's submission marked as a duplicate of a deleted one stays a duplicate, without the link. An Administrator's past status changes survive the Administrator's own deletion, without their name.
