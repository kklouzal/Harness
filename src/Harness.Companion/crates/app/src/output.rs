//! Retained process output by absolute byte offset (spec 15.2): rolling segment files, oldest bytes
//! discarded with explicit truncation, so a child can always keep writing and the newest output of
//! a long-running or interactive job stays readable.
use std::collections::VecDeque;
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};

#[derive(Debug)]
struct Segment {
    start: u64,
    length: u64,
    path: PathBuf,
}

#[derive(Debug)]
pub struct OutputLog {
    dir: PathBuf,
    prefix: &'static str,
    segment_size: u64,
    segments: VecDeque<Segment>,
    total: u64,
    file: Option<std::fs::File>,
    lost: bool,
}

/// Segment size for a retention limit: fine enough that eviction stays close to the limit.
pub fn segment_size_for(limit: u64) -> u64 {
    (limit / 16).clamp(4096, 1024 * 1024)
}

impl OutputLog {
    pub fn new(dir: &Path, prefix: &'static str, segment_size: u64) -> Self {
        Self { dir: dir.to_path_buf(), prefix, segment_size, segments: VecDeque::new(), total: 0, file: None, lost: false }
    }

    /// Rebuilds the index from the files of a previous run.
    pub fn reopen(dir: &Path, prefix: &'static str, segment_size: u64) -> Self {
        let mut log = Self::new(dir, prefix, segment_size);
        let mut found: Vec<(u64, u64, PathBuf)> = Vec::new();
        if let Ok(reader) = std::fs::read_dir(dir) {
            for entry in reader.flatten() {
                let name = entry.file_name().to_string_lossy().into_owned();
                if let Some(start) = name.strip_prefix(prefix).and_then(|s| s.strip_prefix('.')).and_then(|s| s.parse::<u64>().ok())
                    && let Ok(meta) = entry.metadata()
                {
                    found.push((start, meta.len(), entry.path()));
                }
            }
        }
        found.sort();
        for (start, length, path) in found {
            log.total = start + length;
            log.segments.push_back(Segment { start, length, path });
        }
        log
    }

    pub fn total(&self) -> u64 {
        self.total
    }

    pub fn retained(&self) -> u64 {
        self.segments.iter().map(|s| s.length).sum()
    }

    pub fn earliest(&self) -> u64 {
        self.segments.front().map(|s| s.start).unwrap_or(self.total)
    }

    pub fn truncated(&self) -> bool {
        self.lost || self.earliest() > 0
    }

    /// Never fails the child: a disk failure counts its bytes as lost, explicitly.
    pub fn append(&mut self, mut bytes: &[u8]) {
        while !bytes.is_empty() {
            let open = self.file.is_some() && self.segments.back().is_some_and(|s| s.length < self.segment_size);
            if !open && !self.roll() {
                self.lost = true;
                self.total += bytes.len() as u64;
                return;
            }
            let Some(segment) = self.segments.back_mut() else { return };
            let take = ((self.segment_size - segment.length) as usize).min(bytes.len());
            let written = self.file.as_mut().map(|f| f.write_all(&bytes[..take]));
            match written {
                Some(Ok(())) => {
                    segment.length += take as u64;
                    self.total += take as u64;
                    bytes = &bytes[take..];
                }
                _ => {
                    self.lost = true;
                    self.file = None;
                    self.total += bytes.len() as u64;
                    return;
                }
            }
        }
    }

    fn roll(&mut self) -> bool {
        self.file = None;
        let path = self.dir.join(format!("{}.{}", self.prefix, self.total));
        match std::fs::File::create(&path) {
            Ok(file) => {
                self.segments.push_back(Segment { start: self.total, length: 0, path });
                self.file = Some(file);
                true
            }
            Err(_) => false,
        }
    }

    /// Drops the oldest segment. False if nothing is retained.
    pub fn evict_oldest(&mut self) -> bool {
        let Some(segment) = self.segments.pop_front() else { return false };
        let _ = std::fs::remove_file(&segment.path);
        if self.segments.is_empty() {
            self.file = None;
        }
        true
    }

    /// Reads from `offset`, or from the next byte retained if that one is not: the oldest are discarded, and
    /// bytes the disk refused leave a gap.
    /// Returns the actual start and up to `max` bytes.
    pub fn read(&self, offset: u64, max: usize) -> std::io::Result<(u64, Vec<u8>)> {
        let next = self.segments.iter().find(|s| offset < s.start + s.length).map(|s| s.start);
        let start = offset.max(next.unwrap_or(self.earliest()));
        let mut out = Vec::with_capacity(max.min(self.total.saturating_sub(start) as usize));
        let mut position = start;
        for segment in &self.segments {
            if out.len() >= max {
                break;
            }
            let end = segment.start + segment.length;
            if position < segment.start || position >= end {
                continue;
            }
            let mut file = std::fs::File::open(&segment.path)?;
            file.seek(SeekFrom::Start(position - segment.start))?;
            let take = ((end - position) as usize).min(max - out.len());
            let before = out.len();
            out.resize(before + take, 0);
            file.read_exact(&mut out[before..])?;
            position += take as u64;
        }
        Ok((start, out))
    }
}

/// Enforces one combined cap over two streams, evicting from the one retaining more.
pub fn enforce_limit(stdout: &mut OutputLog, stderr: &mut OutputLog, limit: u64) {
    while stdout.retained() + stderr.retained() > limit {
        let target = if stdout.retained() >= stderr.retained() { &mut *stdout } else { &mut *stderr };
        if !target.evict_oldest() {
            return;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn dir() -> PathBuf {
        let dir = std::env::temp_dir().join(format!("harness-output-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn a34_offsets_stay_absolute_past_the_cap_and_truncation_is_explicit() {
        let dir = dir();
        let mut out = OutputLog::new(&dir, "stdout", 16);
        let mut err = OutputLog::new(&dir, "stderr", 16);
        let data: Vec<u8> = (0..200u8).collect();
        for chunk in data.chunks(7) {
            out.append(chunk);
            enforce_limit(&mut out, &mut err, 48);
        }
        assert_eq!(out.total(), 200, "all bytes are accounted for even when discarded");
        assert!(out.retained() <= 48);
        assert!(out.truncated());
        let earliest = out.earliest();
        assert!(earliest > 0);
        let (start, bytes) = out.read(0, 1000).unwrap();
        assert_eq!(start, earliest, "a read before the window starts at the earliest retained byte");
        assert_eq!(bytes, data[earliest as usize..]);
        let (start, bytes) = out.read(195, 3).unwrap();
        assert_eq!((start, bytes.as_slice()), (195, &data[195..198]));
        assert_eq!(out.read(200, 10).unwrap().1, Vec::<u8>::new());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn reopened_log_serves_the_same_bytes() {
        let dir = dir();
        let mut out = OutputLog::new(&dir, "stdout", 8);
        out.append(b"0123456789abcdefXYZ");
        drop(out);
        let reopened = OutputLog::reopen(&dir, "stdout", 8);
        assert_eq!(reopened.total(), 19);
        assert_eq!(reopened.read(4, 100).unwrap().1, b"456789abcdefXYZ");
        assert!(!reopened.truncated());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_failed_disk_counts_bytes_as_lost_and_keeps_accepting() {
        let dir = dir();
        let mut out = OutputLog::new(&dir.join("missing"), "stdout", 8);
        out.append(b"abc");
        assert_eq!(out.total(), 3);
        assert!(out.truncated());
        assert_eq!(out.read(0, 10).unwrap().1, Vec::<u8>::new());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn output_after_a_gap_the_disk_left_is_still_reached() {
        let dir = dir();
        let mut out = OutputLog::new(&dir, "stdout", 8);
        out.append(b"abc");
        // The disk refuses what follows, and then recovers.
        out.file = None;
        out.dir = dir.join("missing");
        out.append(b"lost");
        out.dir = dir.clone();
        out.append(b"xyz");
        assert_eq!(out.read(0, 10).unwrap(), (0, b"abc".to_vec()));
        assert_eq!(out.read(3, 10).unwrap(), (7, b"xyz".to_vec()));
        assert_eq!(out.read(10, 10).unwrap(), (10, Vec::new()));
        assert!(out.truncated());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
