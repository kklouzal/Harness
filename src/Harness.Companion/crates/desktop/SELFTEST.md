# Self-tests a person runs

Automated tests cover what can run headless (see below). These cover what needs a real desktop.

## Windows workstation

Everything for Windows has only been compiled. Build on Linux and copy the file over:

    cargo build --release --target x86_64-pc-windows-gnu -p harness-companion-desktop --example desktop_selftest

Then, in a normal unelevated session:

    desktop_selftest.exe describe
    desktop_selftest.exe windows-input
    desktop_selftest.exe record out.mp4 10 15

`windows-input` opens its own window, moves it to every display, and checks: capture size on each; Desktop
Duplication against GDI on each, which catches a wrong rotation; that a click lands on the exact pixel on each,
including displays with negative origins and mixed DPI; the right button; wheel direction; literal and Unicode
text; paste; and Ctrl+A then Delete. It then prints a table of typing rates: put the highest rate that says
`exact` into `INPUT-RATES.md`, halve it, and set `TYPING_RATE` in `src/windows_backend/mod.rs`. Leave the
mouse and keyboard alone while it runs; a person's input would land in the test window too.

To check by hand, because no program can arrange them:

1. A UAC prompt: `describe` while it is showing, from a process started before it, must say the secure desktop
   is showing. Locking the session must say so too.
2. With an elevated window in front, any input command must refuse with `permission_required`.
3. A monitor set to portrait: rerun `windows-input`.
4. A Remote Desktop session: capture should fall back to GDI, and `windows-input` still pass.
5. `ffprobe out.mp4`: one H.264 stream with a duration.

## Plasma Wayland on Dev-01

`tests/wayland_session.sh` runs a real KWin, portal, dialog and PipeWire in a private headless session, so it
covers capture, recording and pointer only with these limits: no panel, a virtual output, and its own
permission store. To see what a person's session does, log in to the `plasma` Wayland session at the seat, then
in a terminal:

    desktop_selftest wait-ready 120       # approve the dialog; select the screens
    desktop_selftest capture frame.ppm
    desktop_selftest bench-capture 40
    desktop_selftest record out.mp4 10 15
    desktop_selftest click X Y            # with a throwaway window at X, Y
    desktop_selftest describe             # after restarting: must be ready with no dialog

Also try what a virtual output cannot show: a real output scale, a rotated output, a laptop panel beside an
external monitor, and revoking the grant in System Settings.

## Results in the virtual session

Run on Dev-01 on 2026-11-03 with KWin 6.6.6 compositing in OpenGL on the NVIDIA render node:
5 of 5 debug runs and each release run below passed.

| Check | Result |
| --- | --- |
| Frame content | The client's two colored halves in the right places and channel order |
| Capture, frame already held, release build, 1280x720 | Median 0.6-0.9 ms, max 1.4-2.4 ms over 40, in 4 runs |
| Same, 2560x1440 | Median 2.8 ms, p90 4.1 ms, max 7.9 ms over 40 |
| Click to a captured frame showing its effect, release | 23 ms; 70 ms at 2560x1440 |
| Pointer | Motion, left and right press reported by the client at the exact pixel |
| Scrolling | 1 tick right and 2 down arrived as 1.0 and 2.0; positive pixels went right and down |
| Recording | H.264 MP4 that passes `ffprobe`; decoded first and last frames show the screen before and after a click |
| Real dialog, full session | Up: `permission_required`. Enter approved it and stored a token. Escape refused on an input-only session |
| Restore token, full session | With the store no longer answering yes and no one to answer: ready, with frames, about 1 s after restart |
| Damaged or unknown token | Not ready, `permission_required`, the dialog is shown again. A damaged token is deleted |
| Two outputs | Both listed with their positions; each delivers its own frame, and the pointer reaches each |
| Software compositing, no render node | A full session is refused with a reason, without hanging; 2 of 2 runs |

The test decides which of the last and the others applies from whether a render node opens and what KWin says
it composites with, and fails when those disagree. `--scale 2` gave a plain 2560x1440 output at scale 1, so a real
output scale has **not** been exercised, nor has a rotated output.

## PipeWire without a session manager

Dev-01 has no `wireplumber`, and it was not installed. **Frames arrive without it.** The cause and the fix, from
evidence (`review/companion-20261102/wayland-no-frames-before-link-fix.log`):

- With no session manager nothing links the portal's stream: `pw-dump` showed both nodes suspended and no link.
- The stream cannot link itself on the portal's connection, which hides everything but its own nodes. The attempt
  failed with `unknown factory name link-factory`.
- So after waiting one second for a session manager, the capture thread links the two nodes on a second
  connection to this user's PipeWire socket. Frames then flow.

A session with a session manager has not been run. There the link should already exist, so the thread does
nothing. Here a restored session's first frame took about 1.0 s, consistent with that one-second wait.

## Automated

    cargo test -p harness-companion-desktop -p harness-companion-ui
    HARNESS_TEST_XSERVER=xorgxrdp cargo test -p harness-companion-desktop --test x11_xvfb -- --test-threads=1 --skip losing_the_display --skip the_generation_follows
    crates/desktop/tests/wayland_session.sh "$(cargo test -p harness-companion-desktop --test wayland_portal --no-run --message-format=json | jq -r 'select(.executable).executable')" --test-threads=1 --nocapture

The third runs the OpenGL case when the user can open a render node, and otherwise the refusal case; it prints
`compositor case:` so the log says which. A shell started before the user joined the `render` group has stale
groups: run it from a new login. `HARNESS_TEST_KWIN_ARGS="--output-count 2"` adds outputs, and
`HARNESS_TEST_WAYLAND_RATES=100,200` adds the typing sweep. The second needs `xorgxrdp` installed. `the_generation_follows` uses RandR 1.5 monitors, which `xorgxrdp`,
at RandR 1.3, does not have. Set `HARNESS_TEST_LIVE_DISPLAY=:10` with its `XAUTHORITY` to add a read-only
capture check on a live session.
