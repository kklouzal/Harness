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

Real capture has not run, because a virtual KWin needs `/dev/dri/renderD128` to composite in OpenGL and the
user has no access to it. Log in to the `plasma` Wayland session at the seat, or give the user the `render`
group and rerun `tests/wayland_session.sh`, then in a terminal:

    desktop_selftest wait-ready 120       # approve the dialog; select the screens
    desktop_selftest capture frame.ppm
    desktop_selftest bench-capture 40
    desktop_selftest record out.mp4 10 15
    desktop_selftest click X Y            # with a throwaway window at X, Y
    desktop_selftest describe             # after restarting: must be ready with no dialog

Dev-01 has no PipeWire session manager installed (`wireplumber`). The capture code links its own stream in
that case, which is tested against a private daemon. Whether a portal's restricted connection may do the
same is part of what this run shows. If frames do not arrive, install `wireplumber`.

## Automated

    cargo test -p harness-companion-desktop -p harness-companion-ui
    HARNESS_TEST_XSERVER=xorgxrdp cargo test -p harness-companion-desktop --test x11_xvfb -- --test-threads=1 --skip losing_the_display --skip the_generation_follows
    crates/desktop/tests/wayland_session.sh "$(cargo test -p harness-companion-desktop --test wayland_portal --no-run --message-format=json | jq -r 'select(.executable).executable')" --test-threads=1 --nocapture

The second needs `xorgxrdp` installed. `the_generation_follows` uses RandR 1.5 monitors, which `xorgxrdp`,
at RandR 1.3, does not have. Set `HARNESS_TEST_LIVE_DISPLAY=:10` with its `XAUTHORITY` to add a read-only
capture check on a live session.
