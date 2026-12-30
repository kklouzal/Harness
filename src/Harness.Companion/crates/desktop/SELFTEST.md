# Self-tests a person runs

Automated tests cover what can run headless (see below). These cover what needs a real desktop.

## Windows workstation

Build on Linux and copy the file over:

    cargo build --release --target x86_64-pc-windows-gnu -p harness-companion-desktop --example desktop_selftest

Then, in a normal unelevated session:

    desktop_selftest.exe describe
    desktop_selftest.exe windows-input
    desktop_selftest.exe pointer-sweep
    desktop_selftest.exe capture-compare 12 %TEMP%
    desktop_selftest.exe record out.mp4 10 15
    desktop_selftest.exe glow 20

`windows-input` opens its own window, moves it to every display, and checks: capture size on each; Desktop
Duplication against GDI on each, which catches a wrong rotation; that a click lands on the exact pixel on each,
including displays with negative origins and mixed DPI; the right button; wheel direction; literal and Unicode
text; paste; and Shift+Home then Delete. It then prints a table of typing rates. Leave the mouse and keyboard alone
while it runs; a person's input would land in the test window too. `pointer-sweep` moves to every pixel of each axis
and reads the pointer back. `capture-compare` makes a new duplication each round and compares it with GDI.

To check by hand, because no program can arrange them:

1. A UAC prompt: `describe` while it is showing, from a process started before it, must say the secure desktop
   is showing. Locking the session must say so too.
2. With an elevated window in front, any input command must refuse with `permission_required`.
3. A monitor set to portrait: rerun `windows-input`.
4. A Remote Desktop session: capture should fall back to GDI, and `windows-input` still pass.
5. `ffprobe out.mp4`: one H.264 stream with a duration.
6. The glow, see below, on a real graphics card: several monitors, mixed scales, a monitor left of the main one, a game in
   exclusive full screen, and HDR.

### Results in a VM, to compare with

Measured, not on real hardware: Windows 11 Enterprise Evaluation 26H2, build 26300.9457, under KVM, one 1280x800 output on
the Microsoft Basic Display Adapter. Paste and typing in full:
`INPUT-RATES.md`.

| Check | Result in the VM | What to compare on a real machine |
| --- | --- | --- |
| `windows-input` | All passed, on the fixed build | The same, on every display |
| `pointer-sweep` | 0 of 2080 positions missed; 896 before the fix | 0, on the whole virtual desktop |
| `capture-compare` | 0 of 12 differ; before the fix 30 of 30 first frames were black on an idle screen | 0, and brightness close to GDI's |
| Paste into a target that reads at once | About 20 ms, read in 2 to 19 ms, clipboard restored | Same order |
| Paste into a target that reads after 2.5 s | Right text, restored, tool takes 2.5 s | The same |
| Paste into a target that reads after 6 s | Right text. The tool returns at 5 s with a note that the window did not read the clipboard within 5 s; the clipboard still holds the text and is not restored | The same |
| Typing | No loss at any rate to 1600/s; real Notepad falls behind above about 200/s | Whether a real GPU's Notepad keeps up at 200/s |

The VM ran one monitor at 100% and 150% and rotated by 90 degrees. It cannot show a real GPU's Desktop Duplication, a second
monitor, mixed scales, a monitor left of the main one, or a real monitor's scaling.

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
output scale has **not** been exercised there, nor has a rotated output.

## Results on Arch Linux

Run on 2026-12-29 and 2026-12-30 in a KVM virtual machine with one 1280x800 output on a virtual graphics card that
renders on the host's. A person's steps were made on the machine's console. Packages of that day: Plasma and KWin
6.8.4, GNOME Shell 51.2, Hyprland 0.57.2, Sway 1.12, PipeWire 1.6.12, xdg-desktop-portal 1.22.2.

| Check | Plasma | GNOME | Hyprland | Sway |
| --- | --- | --- | --- | --- |
| Setup: password window, root, browser policies, hourly timer | Passed | Passed | Passed, with `hyprpolkitagent` | Passed, with `polkit-kde-agent` |
| Starts at sign-in | Passed | Passed | Only with the startup line | Only with the startup line |
| Screen permission asked, and kept for the next sign-in | Passed | Passed | Passed | Passed |
| Mouse and keyboard | With that permission | With that permission | Refused until Direct control was on | Refused until Direct control was on |
| Click, right click, wheel, pixel scrolling | Passed | Passed | Passed | Passed |
| Text | ASCII and Unicode | What the layout has (us, de and ru tried); the rest refused | ASCII and Unicode | ASCII and Unicode |
| Paste, with emoji, and the clipboard restored | Passed | Passed | Passed | Passed |
| Lock while typing | Stopped, resumed after unlocking, 6 of 6 | Stopped every time; see below | Stopped and resumed, with `hyprlock`, 8 of 8; nothing reached its password field | The same, with `swaylock`, 6 of 6 |
| Direct control off, or sharing ended, while typing | Not applicable | Not applicable | Off stopped it at once | Both stopped it at once |
| Recording | See the KWin test | H.264 | H.264 | H.264 |
| Update | Passed | Passed, and a broken one was rolled back | Passed | Passed |

`tests/wayland_session.sh` passed 3 of 3 against that KWin. Plasma was also started at 150% scale: the pointer landed
where it was sent. After the scale changed **during** a session the pointer landed in the wrong place until the
next sign-in, because the portal reports a screen's size only when the sharing starts.

On GNOME the lock itself ends the sharing. A key that is on its way at that moment crashes `xdg-desktop-portal-gnome` 51.0:
11 of 25 rounds, with text typed at full speed. No character came late in any of them. After such a crash
`xdg-desktop-portal` reports no devices and no screens until the next sign-in, for every program. Without a crash the work
resumed after unlocking. Holding input back at GNOME's own signal did not help (7 crashes in 17 rounds, against 4 in 8
without), so the companion does not do that. The permission window crashed the same program when it was answered after a
lock, so the companion closes it at the lock and asks again after it.

Not tried on Arch: a real graphics card, several screens, a rotated screen.

## The glow

    desktop_selftest glow 20

It lights each display in turn for 20 seconds, then prints the color of one pixel at its left edge as a capture has it,
without and with the glow. On Wayland it asks for the screen first. While it shows:

1. The light is even along all four edges, on that display only, also over a full-screen window. It fades in and out.
2. Clicks on the outermost pixels reach what is under them. Screen corners react. The window in front keeps the focus.
3. It is in no window list. Ending the program by force takes it away at once.
4. The two colors are the same on Windows and on Plasma 6.6 or later. Elsewhere the second is tinted.
5. With animations switched off in the desktop's settings it comes and goes without a fade.

Run on 2026-12-30 in KVM virtual machines: Arch Linux with the packages above on one 1920x1080 output, seen on the machine's own
display, and the Windows 11 of the results above.

| Check | Plasma | GNOME, by XWayland | Hyprland | Sway | Windows 11 |
| --- | --- | --- | --- | --- | --- |
| Even on all edges | Passed | Passed | Passed | Passed | Passed |
| Over panels, and over a window that fills the screen | Passed | Passed | Passed | Passed | Passed |
| Clicks on the outermost pixels reach the window | Passed | Passed | Passed | Passed | Passed |
| Focus stays | Passed | Passed | Passed | Passed | Passed |
| The hot corner | Opens the overview | Opens the activities, and the glow is hidden there | None | None | None |
| In a capture | Not there | Tinted | Tinted | Tinted | Not there |
| Animations off | No fade | No fade | Not tried | Not tried | No fade |
| Another scale | 150% | 150% | 150% | 150%, and 125% on a second screen | 150% |
| Two screens, one shared | Not tried | Not tried | Not tried | Only that one glows | Not tried |
| The screen rotates, or one comes or goes, meanwhile | Not tried | Not tried | Not tried | Followed | Rotation followed |
| Program killed | Gone | Gone | Gone | Gone | Gone |

`windows-input` passed at 150% while the glow of a second `desktop_selftest` was on. On X11, `tests/x11_xvfb.rs` checks the
glow on Xvfb, with and without a compositing manager. While it stood still on Sway, its process used no measurable processor
time in 5 seconds. Not tried anywhere: a real graphics card, HDR, and a game in exclusive full screen.

## PipeWire without a session manager

Dev-01 has no `wireplumber`, and it was not installed. **Frames arrive without it.** The cause and the fix, from
the recorded evidence:

- With no session manager nothing links the portal's stream: `pw-dump` showed both nodes suspended and no link.
- The stream cannot link itself on the portal's connection, which hides everything but its own nodes. The attempt
  failed with `unknown factory name link-factory`.
- So after waiting one second for a session manager, the capture thread links the two nodes on a second
  connection to this user's PipeWire socket. Frames then flow.

With a session manager, as in the sessions on Arch, the link already exists and the thread does nothing. Here a restored session's first frame took about 1.0 s, consistent with that one-second wait.

## Automated

    cargo test -p harness-companion-desktop -p harness-companion-ui
    HARNESS_TEST_XSERVER=xorgxrdp cargo test -p harness-companion-desktop --test x11_xvfb -- --test-threads=1 --skip losing_the_display --skip the_generation_follows
    crates/desktop/tests/wayland_session.sh "$(cargo test -p harness-companion-desktop --test wayland_portal --no-run --message-format=json | jq -r 'select(.executable).executable')" --test-threads=1 --nocapture

The third runs the OpenGL case when the user can open a render node, and otherwise the refusal case; it prints
`compositor case:` so the log says which. On Arch set `HARNESS_TEST_KWIN_WIDTH=1920 HARNESS_TEST_KWIN_HEIGHT=1080`:
KWin 6.8's virtual output draws the pointer into the picture as if the screen had that size, and the check of the
pointer's place fails at any other. A real session does not do this. A shell started before the user joined the `render` group has stale
groups: run it from a new login. `HARNESS_TEST_DIRECT_CONTROL=1` runs the direct control test in a Hyprland or Sway session: it asks for the
screen and waits two minutes for a person to choose one. `HARNESS_TEST_KWIN_ARGS="--output-count 2"` adds outputs, and
`HARNESS_TEST_WAYLAND_RATES=100,200` adds the typing sweep. The second needs `xorgxrdp` installed. `the_generation_follows` uses RandR 1.5 monitors, which `xorgxrdp`,
at RandR 1.3, does not have. Set `HARNESS_TEST_LIVE_DISPLAY=:10` with its `XAUTHORITY` to add a read-only
capture check on a live session.
