# Recording encoder and container

**Selected:** OpenH264 2.x, built from source by the `openh264` crate (0.9, `source` feature), with
the crate's own fragmented-MP4 writer (`src/recording/mux.rs`). Output: `video/mp4`, one H.264 stream,
no audio.

## Requirements

Builds for `x86_64-unknown-linux-gnu` and `x86_64-pc-windows-gnu` from Cargo alone; no system FFmpeg;
keeps up at the recording maximum of 1920x1080 at 15 fps; a valid file at the byte cap and after an
interruption; accepted by `media_view`, which needs MP4, Matroska or WebM with one video stream and a
positive known duration (`ffprobe`).

## Evidence

Measured on Dev-01 (8 logical cores, 2026-11-02) on two synthetic 1080p, 60-frame clips: scrolling text
(`ui`) and `testsrc2` (`motion`). OpenH264 and rav1e ran through their Rust crates in a release build;
libvpx ran through the system FFmpeg, whose overhead is small but nonzero. Y-PSNR is against the source,
frame by frame.

| Candidate | Clip, 2 Mbit/s target | Encode fps | Actual kbit/s | Mean / min Y-PSNR | Builds for both targets |
| --- | --- | --- | --- | --- | --- |
| OpenH264, screen-content mode | ui | 83 | 75 | 55.0 / 52.8 | Yes, from the crate alone |
| | motion | 86 | 2104 | 40.3 / 39.7 | |
| libvpx VP8, realtime, cpu-used 8, 2 threads | ui | 73 | 191 | 64.3 / 43.9 | Needs vendored source and an autotools cross-build |
| | motion | 64 | 2026 | 39.7 / 35.1 | |
| libvpx VP9, same settings | ui | 134 | 438 | 69.7 / 49.4 | Same |
| | motion | 86 | 1798 | 38.7 / 32.5 | |
| rav1e AV1, speed 10, 2 or 8 threads | ui | 14 | 123 | not measured | Yes, with `nasm` |
| | motion | 5.8 | 6394 | not measured | |

Dispositions:

- **rav1e: inferior.** It misses 15 fps at 1080p on this machine, and missed the rate target by a factor of
  three. Otherwise attractive: pure Rust and royalty-free.
- **libvpx: constraint-ruled-out for now, and the alternative if H.264 is refused.** On motion it has
  lower quality per bit and far worse minimum quality, though on `ui` it has a higher mean at a higher bitrate.
  No maintained crate builds it from source, so it would add vendored source and a cross-build step.
- **System encoders** (Media Foundation, VA-API): not selected. Availability varies by edition and driver,
  and one encoder on both platforms keeps one set of tests.
- **x264, FFmpeg:** GPL or an external binary, so not bundled.

Integrated cost in the release profile at the largest size, 2560x1440 scaled to 1920x1080 (`cargo test
--release -p harness-companion-desktop --lib measure_pipeline -- --ignored --nocapture`): 18 ms scale, 4 ms
convert, 12 ms encode, 35 ms per frame in all against the 66 ms a 15 fps frame allows. With the workspace's
`opt-level = "s"` the same work took 45 ms, hence the `opt-level = 3` override for this crate in the root
`Cargo.toml`. An override for OpenH264 itself made no measurable difference, so there is none.

## Container

Fragmented MP4, written by about 400 lines in this crate, over a classic `moov`-at-end file and over
`muxide` (MIT/Apache):

- A fragment is committed whole, so the file is valid after every commit. A failed write truncates back to
  the last commit, and finalizing only overwrites bytes already on disk, so a recording can finish on a full
  disk, tested with a file-size limit.
- The size of the next fragment is known before writing, so the byte cap is exact: the file is never larger.
- `muxide`'s fragmented writer has no `mehd` duration, and its segments cannot be sized before they are
  committed, so it meets neither the duration nor the cap requirement without changes.

## Licenses and patents

- OpenH264 is BSD-2-Clause; include its notice with the release:
  `Copyright (c) 2013, Cisco Systems. All rights reserved.` and the BSD-2-Clause text. The `openh264` and
  `openh264-sys2` crates are BSD-2-Clause as well.
- **H.264 is patent-encumbered, and the code license does not cover that.** Cisco pays royalties only for
  the binaries it distributes itself. The OpenH264 binaries Harness distributes are built from source, so
  **they are not covered by Cisco's patent license.**

  The owner has kept H.264 from source selected, and plans to open source Harness at some point. VP9 with
  libvpx (above) stays the recorded alternative if this needs revisiting before public release. The
  `libloading` feature of the `openh264` crate, which fetches Cisco's own binary at run time, is the other
  known route, and would change the one-executable payload.

## Payload effects

- Windows: `build.rs` makes `-lstdc++` link statically, so the executable needs no `libstdc++-6.dll`.
  Checked with `objdump -p`: every remaining import is a Windows system DLL.
- Linux: the executable links `libstdc++.so.6`, and through PipeWire `libpipewire-0.3.so.0`, so the package
  must require them. Both are present on Dev-01 and in any Plasma installation.
