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
| Windows | 100/s | **Not measured.** A cautious value, until `desktop_selftest windows-input` reports the real one |

## Paste threshold

The specification's 4 KiB stays. At these rates 4,096 characters take 10 s on X11, 20 s on Wayland and 41 s on
Windows, well inside the 120-second RPC, and no measurement suggested typing gets less reliable at that size.
At the 61,440-byte limit typing would take 154 s on X11 and over 5 minutes on Wayland, so a large `method:
type` is correctly refused by prevalidation and needs `paste`.

## Characters, keys and clipboards

- **X11:** characters not on the layout use a spare keycode mapped for the purpose. Those stay mapped for at
  least 200 ms after use, because a client translates a key when it reads it. Characters with no key
  (control characters) are refused before anything is typed.
- **Wayland scrolling:** KDE's portal passes "discrete" steps through as axis values, where a wheel click is 10,
  and negates a smooth vertical value. The backend corrects both for KDE: one tick reached GTK as exactly one
  unit, and positive went down in both units.
- **Wayland:** the portal takes keysyms. KWin 6.6 produced every character tried: `é € 日本語 😀 Ω`. The portal
  cannot say in advance which characters a compositor can produce; other compositors are not advertised.
- **Windows:** `KEYEVENTF_UNICODE`, with surrogate pairs sent in one call. Not run.
- **Paste chord:** Ctrl+V on every backend, so terminals, whose paste is Ctrl+Shift+V, do not paste. That is
  the case `method: type` exists for, and the model verifies with a screenshot.
- **Clipboard restore** covers text. Other formats are named in the returned note. On Wayland the restored
  text is served by the portal session, and KDE's portal clears the selection when that session closes.
- **Wayland paste size:** 58,000 bytes arrived exactly. 84,000 bytes, over the 61,440-byte batch limit, did not
  arrive on either kind of compositing, and the portal reported no error. The batch limit keeps this out of reach; 61,440 itself has not been
  tried, only 58,000.
