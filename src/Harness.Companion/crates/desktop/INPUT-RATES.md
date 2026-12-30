# Typing rates and the paste threshold

`typing_rate_per_second` is both the pace and the assumption used to prevalidate a typed-text batch
(spec 15.3). Measured on Dev-01 on 2026-11-02, typing 1,500 random characters (1,000 and 600 for the Qt runs, 1,380 and
520 on Wayland) and comparing what the client received with what was sent. "Mixed" has letters, accented
letters, CJK, symbols and emoji, so on X11 it goes through spare-keycode remapping.

| Backend | Client | Text | Requested rate per second, achieved, result |
| --- | --- | --- | --- |
| X11, Xvfb | GTK3 | ASCII | 100, 200, 400, 800 exact; 1600 achieved 982, exact |
| X11, Xvfb | GTK3 | Mixed | 100, 200, 400 exact |
| X11, Xvfb | Qt (Konsole), under `kwin_x11` | ASCII | 200, 400 exact |
| X11, Xvfb | Qt (Konsole), under `kwin_x11` | Mixed | 100, 200, 400 exact |
| X11, private `xorgxrdp` | GTK3 | ASCII | 200, 400, 800, 1600 exact |
| X11, private `xorgxrdp` | GTK3 | Mixed | 200, 400 exact |
| Wayland, virtual KWin, software compositing, run 1 | GTK3 | ASCII | 100, 200 exact; 400 achieved 353, exact; 800 achieved 267, exact |
| | | Mixed | 100 exact; 200 achieved 174, exact; 400 exact |
| Wayland, software compositing, run 2 | GTK3 | ASCII | 100, 200, 400, 800 exact |
| | | Mixed | 100, 200, 400 exact; **800 lost characters** (766 of 880 bytes) |
| Wayland, virtual KWin, GPU compositing, release build | GTK3 | ASCII | 100, 200, 400, 800 exact |
| | | Mixed | 100, 200, 400 exact; **800 lost characters** (587 of 880 bytes) |

The Wayland losses at 800/s with mixed text are the only ones seen, on both kinds of compositing. Software
compositing also varied in speed: the same 200/s reached 174/s in one run and 200/s in another. That case
cannot capture at all, so it does not limit the rate of a working session.

All Wayland numbers come from a headless virtual KWin, with its session started for the test. The owner's real
Plasma session has not been measured.

## Selected

| Backend | Rate | Why |
| --- | --- | --- |
| X11 | 400/s | Half of the highest rate exact on every X11 server and toolkit tried with ASCII, and the highest tried with remapping |
| Wayland | 200/s | Half of the highest rate exact with mixed text on the GPU session, and achieved in full there |
| Windows | 200/s | Measured in a VM (below): the highest rate at which real Notepad kept up. Nothing was lost at any rate tried |

## Paste threshold

The specification's 4 KiB stays. At these rates 4,096 characters take 10 s on X11 and 20 s on Wayland and
Windows, well inside the 120-second RPC, and no measurement suggested typing gets less reliable at that size.
At the 61,440-byte limit typing would take 154 s on X11 and over 5 minutes on Wayland and Windows, so a large `method:
type` is correctly refused by prevalidation and needs `paste`.

## Characters, keys and clipboards

- **X11:** characters not on the layout use a spare keycode mapped for the purpose. Those stay mapped for at
  least 200 ms after use, because a client translates a key when it reads it. Characters with no key
  (control characters) are refused before anything is typed.
- **Wayland scrolling:** KDE's portal passes "discrete" steps through as axis values, where a wheel click is 10,
  and negates a smooth vertical value. The backend corrects both for KDE: one tick reached GTK as exactly one
  unit, and positive went down in both units.
- **Wayland:** the portal takes keysyms. KWin 6.6 and 6.8 produced every character tried: `é € 日本語 😀 Ω`. The portal
  cannot say in advance which characters a compositor can produce. GNOME drops the ones its current layout lacks,
  so the backend reads that layout and refuses them before typing.
- **Hyprland and Sway:** the backend gives the compositor its own keymap holding the characters of the text, so
  the person's layout does not matter. At the Wayland rate every printable ASCII character and `é ü € 漢字 жук`
  arrived in order in a GTK3 window. Higher rates were not tried.
- **Windows:** `KEYEVENTF_UNICODE`, with surrogate pairs sent in one call. Letters, accents, CJK and emoji arrived exactly in an edit control and in real Notepad.
- **Paste chord:** Ctrl+V on every backend, so terminals, whose paste is Ctrl+Shift+V, do not paste. That is
  the case `method: type` exists for, and the model verifies with a screenshot.
- **Clipboard restore** covers text. Other formats are named in the returned note. On Wayland the restored
  text is served by the portal session, and KDE's portal clears the selection when that session closes.
  Windows: see below.
- **Wayland paste size:** 58,000 bytes arrived exactly. 84,000 bytes, over the 61,440-byte batch limit, did not
  arrive on either kind of compositing, and the portal reported no error. The batch limit keeps this out of reach; 61,440 itself has not been
  tried, only 58,000.

## Windows, measured in a VM

Windows 11 Enterprise Evaluation 26H2, build 26300.9457, under KVM with 8 vCPUs and the Microsoft Basic Display
Adapter at 1280x800. Host load was 2 to 5 of 16 threads. A VM has no real GPU, so the owner's workstation should
confirm these.

### Typing

1,200 characters into real Notepad, in its own process, read back through UI Automation once the text stopped
changing (`typing_real.log`).

| Requested per second | Achieved | ASCII | Mixed | Time for the text to settle |
| --- | --- | --- | --- | --- |
| 100 | 100 | exact | exact | 9 s, the cost of the reading loop |
| 200 | 200 | exact | exact | 9 s, so no backlog |
| 400 | 400 | exact | exact | 12 to 13 s |
| 800 | 798 | exact | exact | 15 s |
| 1600 | 1596 | exact | exact | 15 to 18 s |

An earlier read 1.5 s after the tool returned looked like loss, 982 of 1200 at 400/s. It was Notepad still working
through its queue. So the limit here is not loss but backlog: above about 200/s the tool returns while the text is
still appearing, and a screenshot then shows part of it. The self-test's own edit control stayed exact up to the
highest rate it reached, about 665/s at host load 4 (`st_input_base.log`).

### Paste and the clipboard restore

The text is offered by delayed rendering, and the restore follows the reader. Three builds against a target of known
speed, 2 trials per delay and mode, where `read` reads late and `busy` stalls its UI thread first (`paste_base.log`,
`paste_timed.log`, `paste_signal.log`):

| Target reads after | The code before this | The same with its bug fixed, fixed 750 ms | Selected: delayed rendering |
| --- | --- | --- | --- |
| 0 to 700 ms | right text, never restored | right text, restored | right text, restored as soon as read |
| 800 ms to 2.5 s | right text, never restored | **the previous clipboard pasted, no error** | right text, restored as soon as read |
| 6 s | right text, never restored | not run | right text, not restored, and the note says so |

- The code before this compared the sequence number from before `CloseClipboard`, which changes it, so every paste
  reported that something else had used the clipboard, and none restored.
- Real applications, Clipboard History off and on: Notepad read in 2 ms and the terminal in 10 to 40 ms, and the whole
  paste took 20 to 60 ms. Edge read in 10 to 14 ms with no window named, which cannot be told from a clipboard manager, so
  it gets the timed wait: about 770 ms, right text, restored (`paste_real_off.log`, `paste_real_on.log`).
- A reader that keeps the clipboard open delays the restore, which waits up to 3 s behind it and then notes that it could
  not restore (`finding1_hold.log`). 60 KB into a .NET text box held it past the first 500 ms this waited.
- A foreground window that never reads is reported, not hidden. A first-run tip in Notepad held the focus and took
  no paste, and the note said the text may not have been pasted (seen on the way to the runs above).
- Clipboard History, on, read back through the WinRT API (`clipboard_history.log`). The fixed-wait build put the agent's
  text into it, and the restored text again. The selected build left both out, with the documented
  `ExcludeClipboardContentFromMonitorProcessing`, and the read was still credited to Notepad. So the history service did not
  spend the signal, against what was expected when delayed rendering was first set aside.

What remains: a third-party clipboard manager that ignores those formats and reads with no window spends the signal,
and a target slower than 750 ms after that would paste the restored text. Not observed; none was installed.
