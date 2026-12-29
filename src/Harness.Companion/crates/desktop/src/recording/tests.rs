//! Recording round trips, validated by `ffprobe` the way Harness's `media_view` validates a file.
use super::*;
use crate::{CaptureRegion, DesktopError, RecordingRequest};
use std::process::Command;
use std::sync::atomic::AtomicU32;

struct FakeSource {
    width: u32,
    height: u32,
    grabs: AtomicU32,
    fail_after: Option<u32>,
    change_generation_after: Option<u32>,
    noisy: bool,
    delay: Duration,
    /// From this grab on, frames claim this size while holding the true one's bytes.
    wrong_size_after: Option<(u32, u32, u32)>,
}

impl FakeSource {
    fn new(width: u32, height: u32) -> Self {
        Self { width, height, grabs: AtomicU32::new(0), fail_after: None, change_generation_after: None, noisy: false, delay: Duration::ZERO, wrong_size_after: None }
    }
}

impl FrameSource for FakeSource {
    fn grab(&self, _: &CaptureRegion) -> Result<RawFrame, DesktopError> {
        let count = self.grabs.fetch_add(1, Ordering::SeqCst);
        if self.fail_after.is_some_and(|limit| count >= limit) {
            return Err(DesktopError::Failed { code: errors::NO_INTERACTIVE_DESKTOP, message: "gone".into() });
        }
        std::thread::sleep(self.delay);
        let mut rgba = vec![0u8; (self.width * self.height * 4) as usize];
        for (index, pixel) in rgba.as_chunks_mut::<4>().0.iter_mut().enumerate() {
            let (x, y) = (index as u32 % self.width, index as u32 / self.width);
            let value = if self.noisy {
                // A cheap generator; incompressible enough to drive the rate controller.
                (x.wrapping_mul(2654435761) ^ y.wrapping_mul(40503) ^ count.wrapping_mul(16777619)) >> 13
            } else {
                x.wrapping_add(count * 7) ^ y
            };
            pixel.copy_from_slice(&[value as u8, (value >> 3) as u8, (value >> 5) as u8, 255]);
        }
        let generation = if self.change_generation_after.is_some_and(|limit| count >= limit) { 2 } else { 1 };
        let (width, height) = self.wrong_size_after.filter(|(limit, ..)| count >= *limit).map_or((self.width, self.height), |(_, width, height)| (width, height));
        Ok(RawFrame { width, height, rgba, display_id: "fake".into(), origin_x: 0, origin_y: 0, generation })
    }
}

fn request(path: &std::path::Path, seconds: f64, fps: u32, byte_cap: u64) -> RecordingRequest {
    RecordingRequest {
        region: CaptureRegion::default(),
        max_duration: Duration::from_secs_f64(seconds),
        fps,
        max_width: 1920,
        max_height: 1080,
        byte_cap,
        output: path.to_path_buf(),
    }
}

/// A file in a directory of its own, both removed with the test.
struct ScratchFile(PathBuf);

impl std::ops::Deref for ScratchFile {
    type Target = std::path::Path;
    fn deref(&self) -> &Self::Target {
        &self.0
    }
}

impl AsRef<std::path::Path> for ScratchFile {
    fn as_ref(&self) -> &std::path::Path {
        &self.0
    }
}

impl Drop for ScratchFile {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.0);
        if let Some(parent) = self.0.parent() {
            let _ = std::fs::remove_dir(parent);
        }
    }
}

fn scratch(name: &str) -> ScratchFile {
    let dir = std::env::temp_dir().join(format!("harness-companion-rec-{}-{}", std::process::id(), name.replace('/', "-")));
    std::fs::create_dir_all(&dir).unwrap();
    ScratchFile(dir.join(name))
}

struct Probe {
    codec: String,
    video_streams: usize,
    other_streams: usize,
    width: u32,
    height: u32,
    duration: f64,
    format: String,
    frames: u64,
}

/// Same questions `VideoMediaReader` asks: stream kinds, size and a positive known duration. Also
/// decodes every frame, because a header can parse while the samples are damaged.
fn probe(path: &std::path::Path) -> Probe {
    let output = Command::new("ffprobe")
        .args(["-v", "error", "-count_frames", "-show_entries", "stream=codec_type,codec_name,width,height,nb_read_frames:format=duration,format_name", "-of", "default=noprint_wrappers=1"])
        .arg(path)
        .output()
        .expect("ffprobe is required for these tests");
    assert!(output.status.success() && output.stderr.is_empty(), "ffprobe: {}", String::from_utf8_lossy(&output.stderr));
    let text = String::from_utf8(output.stdout).unwrap();
    let mut probe = Probe { codec: String::new(), video_streams: 0, other_streams: 0, width: 0, height: 0, duration: 0.0, format: String::new(), frames: 0 };
    for line in text.lines() {
        let Some((key, value)) = line.split_once('=') else { continue };
        match key {
            "codec_type" if value == "video" => probe.video_streams += 1,
            "codec_type" => probe.other_streams += 1,
            "codec_name" => probe.codec = value.into(),
            "width" => probe.width = value.parse().unwrap(),
            "height" => probe.height = value.parse().unwrap(),
            "duration" => probe.duration = value.parse().unwrap_or(0.0),
            "format_name" => probe.format = value.into(),
            "nb_read_frames" => probe.frames = value.parse().unwrap_or(0),
            _ => {}
        }
    }
    probe
}

#[test]
fn a_complete_recording_passes_ffprobe() {
    let path = scratch("complete.mp4");
    let mut session = start(Arc::new(FakeSource::new(640, 360)), request(&path, 2.0, 10, 8 << 20)).unwrap();
    let started = Instant::now();
    let outcome = loop {
        if let Some(outcome) = session.poll() {
            break outcome;
        }
        assert!(started.elapsed() < Duration::from_secs(20));
        std::thread::sleep(Duration::from_millis(20));
    };
    assert_eq!(outcome.state, "complete", "{:?}", outcome.reason);
    assert_eq!(outcome.mime_type, "video/mp4");
    assert_eq!(std::fs::metadata(&path).unwrap().len(), outcome.bytes);
    let probe = probe(&path);
    assert_eq!((probe.video_streams, probe.other_streams), (1, 0));
    assert_eq!(probe.codec, "h264");
    assert!(probe.format.contains("mp4"), "{}", probe.format);
    assert_eq!((probe.width, probe.height), (640, 360));
    assert!((probe.duration - 2.0).abs() < 0.5, "duration {}", probe.duration);
    assert!((outcome.seconds - probe.duration).abs() < 0.01, "{} vs {}", outcome.seconds, probe.duration);
    assert!(probe.frames >= 10, "frames {}", probe.frames);
}

#[test]
fn large_sources_are_scaled_to_even_bounds_with_timing_preserved() {
    let path = scratch("scaled.mp4");
    let mut request = request(&path, 1.5, 15, 16 << 20);
    (request.max_width, request.max_height) = (320, 180);
    let mut session = start(Arc::new(FakeSource::new(1001, 563)), request).unwrap();
    let outcome = session.stop(Duration::from_secs(10));
    // Stopped at once: at least the first frame, in the fitted size.
    assert_eq!(outcome.state, "complete", "{:?}", outcome.reason);
    let probe = probe(&path);
    assert_eq!((probe.width, probe.height), (320, 178));
    assert!(probe.duration > 0.0);
}

#[test]
fn the_byte_cap_stops_with_a_valid_file_under_the_cap() {
    let path = scratch("capped.mp4");
    let cap = 400_000;
    let mut source = FakeSource::new(1280, 720);
    source.noisy = true;
    // A bitrate far over what the cap allows: only the hard stop can hold the file under it.
    let mut session = start_with_bitrate(Arc::new(source), request(&path, 30.0, 30, cap), Some(20_000_000)).unwrap();
    let started = Instant::now();
    let outcome = loop {
        if let Some(outcome) = session.poll() {
            break outcome;
        }
        assert!(started.elapsed() < Duration::from_secs(60), "the cap never stopped the recording");
        std::thread::sleep(Duration::from_millis(20));
    };
    assert_eq!(outcome.state, "capped", "{:?}", outcome.reason);
    assert!(outcome.reason.as_deref().unwrap().contains("byte cap"));
    let size = std::fs::metadata(&path).unwrap().len();
    assert_eq!(size, outcome.bytes);
    assert!(size <= cap, "{size} over {cap}");
    assert!(size >= cap / 2, "{size} is well below {cap}: the cap stopped too early");
    let probe = probe(&path);
    assert_eq!(probe.video_streams, 1);
    assert!(probe.duration > 0.0);
    assert!(probe.frames >= 1);
}

#[test]
fn a_cap_smaller_than_one_frame_fails_and_leaves_no_file() {
    let path = scratch("tiny.mp4");
    let mut source = FakeSource::new(1280, 720);
    source.noisy = true;
    let mut session = start(Arc::new(source), request(&path, 5.0, 10, 600)).unwrap();
    let outcome = session.stop(Duration::from_secs(10));
    assert_eq!(outcome.state, "failed", "{outcome:?}");
    assert!(!path.exists());
}

/// Taken for encoded, it would be left out of the file for as long as the screen then stayed still.
#[test]
fn a_changed_frame_that_rate_control_skips_is_tried_again() {
    let path = scratch("skipped.mp4");
    let job = EncodeJob { width: 640, height: 480, byte_cap: 64 << 20, output: path.to_path_buf(), fps: 30 };
    let mut encoder = VideoEncoder::new(50_000, 30).unwrap();
    let mut state = EncodeState { job: &job, picture: I420::new(640, 480), writer: None, out: Some(File::create(&path).unwrap()), sps: None, pps: None, previous: Vec::new(), last_encoded_at: None, last_at: Duration::ZERO };
    let source = FakeSource { noisy: true, ..FakeSource::new(640, 480) };
    for index in 0..300 {
        let at = Duration::from_millis(index * 33);
        let frame = source.grab(&CaptureRegion::default()).unwrap();
        let pixels = frame.rgba.clone();
        state.encode_frame(&mut encoder, Timed { frame, at }).unwrap();
        if state.last_encoded_at != Some(at) {
            assert!(state.previous != pixels);
            return;
        }
    }
    panic!("rate control skipped nothing");
}

#[test]
fn stop_ends_acquisition_at_once_and_finalizes_within_the_deadline() {
    let path = scratch("stop.mp4");
    let mut session = start(Arc::new(FakeSource::new(1280, 720)), request(&path, 60.0, 15, 64 << 20)).unwrap();
    std::thread::sleep(Duration::from_millis(1200));
    assert!(session.poll().is_none());
    let stopped = Instant::now();
    let outcome = session.stop(Duration::from_secs(5));
    let took = stopped.elapsed();
    assert_eq!(outcome.state, "complete", "{:?}", outcome.reason);
    assert!(took < Duration::from_secs(1), "finalizing took {took:?}");
    assert!((outcome.seconds - 1.2).abs() < 0.5, "seconds {}", outcome.seconds);
    assert!(probe(&path).duration > 0.5);
    // A later stop reports the same outcome.
    assert_eq!(session.stop(Duration::ZERO).bytes, outcome.bytes);
}

#[test]
fn a_force_stop_reports_failure_and_removes_the_unfinished_file() {
    let path = scratch("force.mp4");
    let mut source = FakeSource::new(640, 360);
    source.noisy = true;
    let mut session = start(Arc::new(source), request(&path, 10.0, 30, 64 << 20)).unwrap();
    let outcome = session.stop(Duration::ZERO);
    assert_eq!(outcome.state, "failed", "{outcome:?}");
    let started = Instant::now();
    while path.exists() && started.elapsed() < Duration::from_secs(5) {
        std::thread::sleep(Duration::from_millis(10));
    }
    assert!(!path.exists());
}

#[test]
fn losing_the_desktop_midway_is_partial_with_a_valid_file() {
    let path = scratch("lost.mp4");
    let mut source = FakeSource::new(320, 180);
    source.fail_after = Some(8);
    let mut session = start(Arc::new(source), request(&path, 30.0, 20, 8 << 20)).unwrap();
    let started = Instant::now();
    let outcome = loop {
        if let Some(outcome) = session.poll() {
            break outcome;
        }
        assert!(started.elapsed() < Duration::from_secs(20));
        std::thread::sleep(Duration::from_millis(10));
    };
    assert_eq!(outcome.state, "partial", "{outcome:?}");
    assert!(outcome.reason.as_deref().unwrap().contains(errors::NO_INTERACTIVE_DESKTOP));
    assert!(probe(&path).frames >= 1);
}

#[test]
fn a_layout_change_stops_with_display_changed() {
    let path = scratch("layout.mp4");
    let mut source = FakeSource::new(320, 180);
    source.change_generation_after = Some(5);
    let mut session = start(Arc::new(source), request(&path, 30.0, 20, 8 << 20)).unwrap();
    let started = Instant::now();
    let outcome = loop {
        if let Some(outcome) = session.poll() {
            break outcome;
        }
        assert!(started.elapsed() < Duration::from_secs(20));
        std::thread::sleep(Duration::from_millis(10));
    };
    assert_eq!(outcome.state, "partial");
    assert!(outcome.reason.as_deref().unwrap().contains(errors::DISPLAY_CHANGED));
    assert!(probe(&path).duration > 0.0);
}

#[test]
fn a_slow_source_keeps_real_time_rather_than_nominal_time() {
    let path = scratch("slow.mp4");
    let mut source = FakeSource::new(320, 180);
    source.delay = Duration::from_millis(200);
    let mut session = start(Arc::new(source), request(&path, 2.0, 30, 8 << 20)).unwrap();
    let started = Instant::now();
    let outcome = loop {
        if let Some(outcome) = session.poll() {
            break outcome;
        }
        assert!(started.elapsed() < Duration::from_secs(20));
        std::thread::sleep(Duration::from_millis(10));
    };
    assert_eq!(outcome.state, "complete");
    let probe = probe(&path);
    assert!((probe.duration - 2.0).abs() < 0.5, "duration {}", probe.duration);
    assert!(probe.frames <= 14, "frames {}", probe.frames);
}

/// A bad frame from a backend ended the process: a release build aborts on a panic, and these index by
/// the frame's claimed size.
#[test]
fn a_first_frame_with_no_pixels_or_the_wrong_bytes_is_refused_and_leaves_no_file() {
    for (name, width, height, wrong) in [("zero-w.mp4", 0, 16, None), ("zero-h.mp4", 16, 0, None), ("zero.mp4", 0, 0, None), ("short.mp4", 64, 64, Some((0, 64, 65))), ("huge.mp4", 64, 64, Some((0, 65_535, 65_535)))] {
        let path = scratch(name);
        let mut source = FakeSource::new(width, height);
        source.wrong_size_after = wrong;
        let error = start(Arc::new(source), request(&path, 5.0, 10, 1 << 20)).err().expect(name);
        assert!(error.to_string().starts_with(errors::RECORDING_FAILED), "{name}: {error}");
        assert!(!path.exists(), "{name}");
    }
}

#[test]
fn a_later_frame_with_the_wrong_bytes_ends_as_partial_with_a_valid_file() {
    let path = scratch("later-short.mp4");
    let mut source = FakeSource::new(320, 180);
    // The size it started with, so only the byte count can tell: the layout check would pass this.
    source.wrong_size_after = Some((6, 320, 182));
    let mut session = start(Arc::new(source), request(&path, 30.0, 20, 8 << 20)).unwrap();
    let started = Instant::now();
    let outcome = loop {
        if let Some(outcome) = session.poll() {
            break outcome;
        }
        assert!(started.elapsed() < Duration::from_secs(20));
        std::thread::sleep(Duration::from_millis(10));
    };
    assert_eq!(outcome.state, "partial", "{outcome:?}");
    assert!(outcome.reason.as_deref().unwrap().contains("inconsistent"), "{outcome:?}");
    assert!(probe(&path).frames >= 1);
}

/// What a crop can ask for. Below the encoder's minimum the answer names the limit when it starts, not
/// as OpenH264's "Native:5" from a recording already reported as running.
#[test]
fn a_region_below_the_encoders_minimum_is_refused_with_the_limit_named() {
    for (index, (width, height)) in [(1, 1), (2, 2), (3, 5), (15, 15), (17, 3), (3, 1000), (1000, 3), (8192, 2), (4096, 16)].into_iter().enumerate() {
        let path = scratch(&format!("tiny-{index}.mp4"));
        let error = start(Arc::new(FakeSource::new(width, height)), request(&path, 0.5, 10, 8 << 20)).err().unwrap_or_else(|| panic!("{width}x{height}"));
        assert!(error.to_string().contains("at least 16 pixels"), "{width}x{height}: {error}");
        assert!(!path.exists());
    }
}

#[test]
fn the_smallest_regions_the_encoder_takes_end_in_a_valid_file() {
    for (index, (width, height)) in [(16, 16), (17, 17), (16, 1080), (1920, 16)].into_iter().enumerate() {
        let path = scratch(&format!("small-{index}.mp4"));
        let mut session = start(Arc::new(FakeSource::new(width, height)), request(&path, 0.5, 10, 8 << 20)).unwrap();
        let started = Instant::now();
        let outcome = loop {
            if let Some(outcome) = session.poll() {
                break outcome;
            }
            assert!(started.elapsed() < Duration::from_secs(20));
            std::thread::sleep(Duration::from_millis(10));
        };
        assert_eq!(outcome.state, "complete", "{width}x{height}: {outcome:?}");
        let probe = probe(&path);
        assert!(probe.frames >= 1 && probe.duration > 0.0, "{width}x{height}");
    }
}

#[test]
fn a_cap_that_holds_the_header_but_no_frame_says_so() {
    // The header fits: the first frame is what does not.
    let path = scratch("header-only.mp4");
    let mut source = FakeSource::new(1280, 720);
    source.noisy = true;
    let mut session = start(Arc::new(source), request(&path, 5.0, 10, 1200)).unwrap();
    let outcome = session.stop(Duration::from_secs(10));
    assert_eq!(outcome.state, "failed", "{outcome:?}");
    assert!(outcome.reason.as_deref().unwrap().contains("cannot hold even one frame"), "{outcome:?}");
    assert!(!path.exists());
}

#[test]
fn invalid_requests_are_refused_before_starting() {
    let path = scratch("invalid.mp4");
    for bad in [request(&path, 0.0, 10, 100), request(&path, 1.0, 0, 100), request(&path, 1.0, 10, 0)] {
        assert!(start(Arc::new(FakeSource::new(16, 16)), bad).is_err());
    }
    let missing = scratch("no/such/dir/file.mp4");
    let error = start(Arc::new(FakeSource::new(16, 16)), request(&missing, 1.0, 10, 100)).err().unwrap();
    assert!(error.to_string().starts_with(errors::STORAGE_LIMIT));
}

#[test]
fn the_bitrate_follows_the_cap_and_duration_up_to_the_ceiling() {
    // 25 MiB over 60 s is about 2.97 Mbit/s at the 85 % budget share.
    let bitrate = target_bitrate(25 << 20, Duration::from_secs(60), 1920, 1080, 15);
    assert!((2_900_000..3_100_000).contains(&bitrate), "{bitrate}");
    // 256 MiB is far more than screen content can use, so the ceiling applies.
    let bitrate = target_bitrate(256 << 20, Duration::from_secs(10), 1920, 1080, 15);
    assert_eq!(bitrate, (1920.0 * 1080.0 * 15.0 * CEILING_BITS_PER_PIXEL) as u32);
}

/// Runs in a child process, because a file-size limit applies to the whole process.
#[test]
fn a_full_disk_finishes_as_partial_with_the_last_commit_intact() {
    const CHILD: &str = "HARNESS_RECORDING_FSIZE_CHILD";
    let Some(child_path) = std::env::var_os(CHILD).map(PathBuf::from) else {
        let path = scratch("fsize.mp4");
        let status = Command::new(std::env::current_exe().unwrap())
            .args(["recording::tests::a_full_disk_finishes_as_partial_with_the_last_commit_intact", "--exact", "--nocapture"])
            .env(CHILD, &*path)
            .status()
            .unwrap();
        assert!(status.success());
        let probe = probe(&path);
        assert!(probe.frames >= 1 && probe.duration > 0.0);
        return;
    };
    #[cfg(not(unix))]
    drop(child_path);
    #[cfg(unix)]
    {
        let path = child_path;
        const LIMIT: u64 = 2 << 20;
        let limit = libc::rlimit { rlim_cur: LIMIT, rlim_max: LIMIT };
        // SAFETY: plain libc calls with valid arguments, before this process starts other work.
        unsafe {
            libc::signal(libc::SIGXFSZ, libc::SIG_IGN);
            assert_eq!(libc::setrlimit(libc::RLIMIT_FSIZE, &limit), 0);
        }
        let mut source = FakeSource::new(1280, 720);
        source.noisy = true;
        // A rate whose one-second fragments fit well under the limit, so at least one always commits. What ends this must be
        // the limit, not the duration, however slowly a loaded machine encodes: about 7 s when idle, and a duration of 30 s
        // was once too short, finishing "complete" with the limit never reached.
        const SECONDS: u64 = 600;
        let mut session = start_with_bitrate(Arc::new(source), request(&path, SECONDS as f64, 30, 64 << 20), Some(4_000_000)).unwrap();
        let started = Instant::now();
        let outcome = loop {
            if let Some(outcome) = session.poll() {
                break outcome;
            }
            assert!(started.elapsed() < Duration::from_secs(SECONDS + 60));
            std::thread::sleep(Duration::from_millis(20));
        };
        assert_eq!(outcome.state, "partial", "{outcome:?}");
        assert!(outcome.reason.as_deref().unwrap().contains(errors::STORAGE_LIMIT));
        assert!(outcome.bytes <= LIMIT);
    }
}

/// Pipeline cost at the largest recording size. Not a pass or fail: run with `--release --ignored
/// --nocapture` to compare builds. The source repeats a precomputed frame sequence, so its own cost
/// stays out of the numbers.
#[test]
#[ignore = "a measurement, not a check"]
fn measure_pipeline_at_1080p() {
    const FRAMES: usize = 120;
    let (from, to) = ((2560u32, 1440u32), (1920u32, 1080u32));
    let frames: Vec<Vec<u8>> = (0..8u32)
        .map(|shift| {
            let mut rgba = vec![255u8; (from.0 * from.1 * 4) as usize];
            for (index, pixel) in rgba.as_chunks_mut::<4>().0.iter_mut().enumerate() {
                let (x, y) = (index as u32 % from.0, index as u32 / from.0);
                // Text-like edges over a flat background, with a band that moves.
                let band = (x / 7 + shift * 40) % 200 < 20 && y % 24 < 14;
                let value = if band { 30 } else { 240 };
                pixel[..3].copy_from_slice(&[value, value, value.saturating_sub(10)]);
            }
            rgba
        })
        .collect();
    let mut encoder = VideoEncoder::new(target_bitrate(256 << 20, Duration::from_secs(60), to.0, to.1, 15), 15).unwrap();
    let mut picture = I420::new(to.0, to.1);
    let (mut scale, mut convert, mut encode) = (Duration::ZERO, Duration::ZERO, Duration::ZERO);
    let mut bytes = 0usize;
    for index in 0..FRAMES {
        let started = Instant::now();
        let pixels = downscale_rgba(&frames[index % frames.len()], from, to);
        let scaled = Instant::now();
        picture.read_rgba(&pixels, to.0, to.1);
        let converted = Instant::now();
        let (w, h) = (to.0 as usize, to.1 as usize);
        let source = YUVSlices::new((&picture.y, &picture.u, &picture.v), (w, h), (w, w / 2, w / 2));
        bytes += encoder.encoder.encode(&source).unwrap().to_vec().len();
        let encoded = Instant::now();
        scale += scaled - started;
        convert += converted - scaled;
        encode += encoded - converted;
    }
    let per_frame = |total: Duration| total / FRAMES as u32;
    println!("per frame: scale {:?}, convert {:?}, encode {:?}; {} kB/s at 15 fps", per_frame(scale), per_frame(convert), per_frame(encode), bytes * 15 / FRAMES / 1000);
}
