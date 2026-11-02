//! Minimal fragmented-MP4 writer for one H.264 video track.
//!
//! Selected over a classic `moov`-at-end file and over the `muxide` crate (see `ENCODER.md`): a
//! fragment is committed as one unit, so the file is a valid recording after every commit, a failed
//! write rolls back to the last commit by truncation, and finalizing only overwrites bytes that are
//! already allocated. That last property is what lets a recording finalize on a full disk. The size
//! of the next fragment is known before it is written, which makes the byte cap exact.
use std::io::{self, Seek, SeekFrom, Write};

/// Ticks per second of every timestamp in the file.
pub const TIMESCALE: u32 = 90_000;
/// A fragment is committed once it covers this much time, bounding memory and the loss on failure.
const FRAGMENT_TICKS: u64 = TIMESCALE as u64;
const FRAGMENT_BYTES: usize = 4 * 1024 * 1024;
const TRACK_ID: u32 = 1;
const FRAG_FIXED_BYTES: u64 = 8 + 16 + 8 + 16 + 20 + 20 + 8; // moof, mfhd, traf, tfhd, tfdt, trun, mdat headers.
const FRAG_SAMPLE_BYTES: u64 = 12; // trun entry: duration, size, flags.

struct Sample {
    size: u32,
    sync: bool,
    /// Presentation time; its duration is known once the following sample or the end time is.
    pts: u64,
}

/// One access unit in length-prefixed form, as the file stores it.
pub struct AccessUnit {
    pub data: Vec<u8>,
    pub sync: bool,
}

/// Splits one Annex B access unit, returning the length-prefixed slices and any SPS and PPS removed
/// from it; parameter sets are stored once, in the sample description.
pub fn annexb_to_avcc(annexb: &[u8], sps: &mut Option<Vec<u8>>, pps: &mut Option<Vec<u8>>) -> AccessUnit {
    let mut data = Vec::with_capacity(annexb.len() + 16);
    let mut sync = false;
    for nal in annexb_nals(annexb) {
        match nal[0] & 0x1f {
            7 => *sps = Some(nal.to_vec()),
            8 => *pps = Some(nal.to_vec()),
            nal_type => {
                sync |= nal_type == 5;
                data.extend_from_slice(&(nal.len() as u32).to_be_bytes());
                data.extend_from_slice(nal);
            }
        }
    }
    AccessUnit { data, sync }
}

fn annexb_nals(data: &[u8]) -> impl Iterator<Item = &[u8]> {
    let mut starts = Vec::new();
    let mut index = 0;
    while index + 3 <= data.len() {
        if data[index] == 0 && data[index + 1] == 0 && data[index + 2] == 1 {
            starts.push(index + 3);
            index += 3;
        } else {
            index += 1;
        }
    }
    let ends: Vec<usize> = starts
        .iter()
        .skip(1)
        .map(|&next| {
            // A four-byte start code leaves one zero that belongs to it, not to the NAL before it.
            let code = next - 3;
            if code > 0 && data[code - 1] == 0 { code - 1 } else { code }
        })
        .chain(std::iter::once(data.len()))
        .collect();
    starts
        .into_iter()
        .zip(ends)
        .map(|(start, end)| &data[start..end])
        .filter(|nal| !nal.is_empty())
}

pub struct Fmp4Writer<W: Write + Seek> {
    out: W,
    /// File offsets of the fields finalization patches.
    mvhd_duration_at: u64,
    tkhd_duration_at: u64,
    mehd_duration_at: u64,
    committed: u64,
    sequence: u32,
    samples: Vec<Sample>,
    pending: Vec<u8>,
    fragment_start: u64,
    committed_end_pts: u64,
    committed_samples: u64,
    byte_cap: u64,
}

impl<W: Write + Seek> Fmp4Writer<W> {
    /// Writes the file header. Returns `Ok(None)` when `byte_cap` cannot hold it.
    pub fn create(mut out: W, width: u32, height: u32, sps: &[u8], pps: &[u8], byte_cap: u64) -> io::Result<Option<Self>> {
        let mut header = Vec::with_capacity(1024);
        let ftyp_len = {
            let mut ftyp = Vec::new();
            ftyp.extend_from_slice(b"isom");
            ftyp.extend_from_slice(&0x200u32.to_be_bytes());
            for brand in [b"isom", b"iso6", b"mp41", b"avc1"] {
                ftyp.extend_from_slice(brand);
            }
            boxed(&mut header, b"ftyp", &ftyp);
            header.len() as u64
        };
        let moov = moov(width, height, sps, pps);
        let moov_start = ftyp_len + 8;
        boxed(&mut header, b"moov", &moov.bytes);
        if header.len() as u64 > byte_cap {
            return Ok(None);
        }
        out.seek(SeekFrom::Start(0))?;
        out.write_all(&header)?;
        out.flush()?;
        Ok(Some(Self {
            out,
            mvhd_duration_at: moov_start + moov.mvhd_duration,
            tkhd_duration_at: moov_start + moov.tkhd_duration,
            mehd_duration_at: moov_start + moov.mehd_duration,
            committed: header.len() as u64,
            sequence: 0,
            samples: Vec::new(),
            pending: Vec::new(),
            fragment_start: 0,
            committed_end_pts: 0,
            committed_samples: 0,
            byte_cap,
        }))
    }

    /// Bytes the file will occupy once what is buffered has been committed.
    pub fn projected_bytes(&self) -> u64 {
        self.committed + self.fragment_bytes(self.samples.len(), self.pending.len())
    }

    fn fragment_bytes(&self, samples: usize, payload: usize) -> u64 {
        if samples == 0 {
            0
        } else {
            FRAG_FIXED_BYTES + samples as u64 * FRAG_SAMPLE_BYTES + payload as u64
        }
    }

    fn fragment_due(&self, pts: u64) -> bool {
        self.samples.first().is_some_and(|first| pts.saturating_sub(first.pts) >= FRAGMENT_TICKS || self.pending.len() >= FRAGMENT_BYTES)
    }

    /// True when `unit`, stamped `pts`, still fits under the byte cap.
    pub fn fits(&self, unit: &AccessUnit, pts: u64) -> bool {
        let size = if self.fragment_due(pts) {
            self.projected_bytes() + self.fragment_bytes(1, unit.data.len())
        } else {
            self.committed + self.fragment_bytes(self.samples.len() + 1, self.pending.len() + unit.data.len())
        };
        size <= self.byte_cap
    }

    /// Buffers one access unit, first committing the current fragment when it is due. The caller
    /// checks `fits` first.
    pub fn push(&mut self, unit: &AccessUnit, pts: u64) -> io::Result<()> {
        if self.fragment_due(pts) {
            self.commit(pts)?;
        }
        if self.samples.is_empty() {
            self.fragment_start = pts;
        }
        self.pending.extend_from_slice(&unit.data);
        self.samples.push(Sample { size: unit.data.len() as u32, sync: unit.sync, pts });
        Ok(())
    }

    fn commit(&mut self, end_pts: u64) -> io::Result<()> {
        if self.samples.is_empty() {
            return Ok(());
        }
        let result = self.write_fragment(end_pts);
        if result.is_err() {
            self.pending.clear();
            self.samples.clear();
        }
        result
    }

    fn write_fragment(&mut self, end_pts: u64) -> io::Result<()> {
        let sequence = self.sequence + 1;
        let mut trun = Vec::with_capacity(8 + self.samples.len() * 12);
        trun.extend_from_slice(&(self.samples.len() as u32).to_be_bytes());
        let data_offset = FRAG_FIXED_BYTES - 8 + self.samples.len() as u64 * FRAG_SAMPLE_BYTES + 8;
        trun.extend_from_slice(&(data_offset as i32).to_be_bytes());
        for (index, sample) in self.samples.iter().enumerate() {
            let next = self.samples.get(index + 1).map_or(end_pts, |next| next.pts);
            let duration = next.saturating_sub(sample.pts).max(1);
            trun.extend_from_slice(&u32::try_from(duration).unwrap_or(u32::MAX).to_be_bytes());
            trun.extend_from_slice(&sample.size.to_be_bytes());
            // sample_depends_on: 2 for sync samples, 1 otherwise; non-sync flag where it applies.
            let flags: u32 = if sample.sync { 0x0200_0000 } else { 0x0101_0000 };
            trun.extend_from_slice(&flags.to_be_bytes());
        }
        let mut traf = Vec::with_capacity(64 + trun.len());
        // default-base-is-moof, so the file offset of the fragment never enters the box.
        full_box(&mut traf, b"tfhd", 0, 0x02_0000, &TRACK_ID.to_be_bytes());
        full_box(&mut traf, b"tfdt", 1, 0, &self.fragment_start.to_be_bytes());
        full_box(&mut traf, b"trun", 0, 0x000701, &trun);
        let mut moof = Vec::with_capacity(32 + traf.len());
        full_box(&mut moof, b"mfhd", 0, 0, &sequence.to_be_bytes());
        boxed(&mut moof, b"traf", &traf);
        let mut fragment = Vec::with_capacity(16 + moof.len());
        boxed(&mut fragment, b"moof", &moof);
        debug_assert_eq!(fragment.len() as u64 + 8, FRAG_FIXED_BYTES + self.samples.len() as u64 * FRAG_SAMPLE_BYTES);
        fragment.extend_from_slice(&((self.pending.len() + 8) as u32).to_be_bytes());
        fragment.extend_from_slice(b"mdat");
        self.out.seek(SeekFrom::Start(self.committed))?;
        self.out.write_all(&fragment)?;
        self.out.write_all(&self.pending)?;
        self.out.flush()?;
        self.committed += fragment.len() as u64 + self.pending.len() as u64;
        self.committed_end_pts = end_pts;
        self.committed_samples += self.samples.len() as u64;
        self.sequence = sequence;
        self.samples.clear();
        self.pending.clear();
        Ok(())
    }

    /// Commits what is buffered and records the total duration. On a write failure the buffered
    /// fragment is dropped and the file is still finalized to its last commit by `finish_committed`.
    pub fn finish(&mut self, end_pts: u64) -> io::Result<()> {
        self.commit(end_pts)?;
        self.finish_committed()
    }

    /// Records the duration of what has been committed. Writes only inside the existing header, so
    /// it needs no new disk space. The caller truncates the file to `committed_bytes()`.
    pub fn finish_committed(&mut self) -> io::Result<()> {
        let duration = self.committed_end_pts;
        for (at, bytes) in [
            (self.mvhd_duration_at, duration.to_be_bytes()),
            (self.tkhd_duration_at, duration.to_be_bytes()),
            (self.mehd_duration_at, duration.to_be_bytes()),
        ] {
            self.out.seek(SeekFrom::Start(at))?;
            self.out.write_all(&bytes)?;
        }
        self.out.flush()
    }

    /// Time of the last access unit accepted, committed or not.
    pub fn last_pts(&self) -> u64 {
        self.samples.last().map_or(self.committed_end_pts, |sample| sample.pts)
    }

    pub fn committed_bytes(&self) -> u64 {
        self.committed
    }

    pub fn committed_samples(&self) -> u64 {
        self.committed_samples
    }

    pub fn committed_seconds(&self) -> f64 {
        self.committed_end_pts as f64 / f64::from(TIMESCALE)
    }

    pub fn into_inner(self) -> W {
        self.out
    }
}

fn boxed(out: &mut Vec<u8>, kind: &[u8; 4], payload: &[u8]) {
    out.extend_from_slice(&((payload.len() + 8) as u32).to_be_bytes());
    out.extend_from_slice(kind);
    out.extend_from_slice(payload);
}

fn full_box(out: &mut Vec<u8>, kind: &[u8; 4], version: u8, flags: u32, payload: &[u8]) {
    out.extend_from_slice(&((payload.len() + 12) as u32).to_be_bytes());
    out.extend_from_slice(kind);
    out.extend_from_slice(&((u32::from(version) << 24) | flags).to_be_bytes());
    out.extend_from_slice(payload);
}

struct Moov {
    bytes: Vec<u8>,
    /// Offsets of the 64-bit duration fields, relative to the start of the `moov` payload.
    mvhd_duration: u64,
    tkhd_duration: u64,
    mehd_duration: u64,
}

const UNITY_MATRIX: [u32; 9] = [0x0001_0000, 0, 0, 0, 0x0001_0000, 0, 0, 0, 0x4000_0000];

fn moov(width: u32, height: u32, sps: &[u8], pps: &[u8]) -> Moov {
    let mut moov = Vec::with_capacity(1024);

    let mut mvhd = Vec::new();
    mvhd.extend_from_slice(&[0; 16]); // Creation and modification times.
    mvhd.extend_from_slice(&TIMESCALE.to_be_bytes());
    let mvhd_duration = (moov.len() + 12 + mvhd.len()) as u64;
    mvhd.extend_from_slice(&0u64.to_be_bytes());
    mvhd.extend_from_slice(&0x0001_0000u32.to_be_bytes()); // Rate.
    mvhd.extend_from_slice(&0x0100u16.to_be_bytes()); // Volume.
    mvhd.extend_from_slice(&[0; 10]);
    for value in UNITY_MATRIX {
        mvhd.extend_from_slice(&value.to_be_bytes());
    }
    mvhd.extend_from_slice(&[0; 24]);
    mvhd.extend_from_slice(&(TRACK_ID + 1).to_be_bytes());
    full_box(&mut moov, b"mvhd", 1, 0, &mvhd);

    let mut stbl = Vec::new();
    stbl.extend_from_slice(&stsd(width, height, sps, pps));
    for kind in [b"stts", b"stsc"] {
        full_box(&mut stbl, kind, 0, 0, &0u32.to_be_bytes());
    }
    full_box(&mut stbl, b"stsz", 0, 0, &[0; 8]);
    full_box(&mut stbl, b"stco", 0, 0, &0u32.to_be_bytes());

    let mut dref = Vec::new();
    dref.extend_from_slice(&1u32.to_be_bytes());
    full_box(&mut dref, b"url ", 0, 1, &[]);
    let mut dinf = Vec::new();
    full_box(&mut dinf, b"dref", 0, 0, &dref);
    let mut minf = Vec::new();
    full_box(&mut minf, b"vmhd", 0, 1, &[0; 8]);
    boxed(&mut minf, b"dinf", &dinf);
    boxed(&mut minf, b"stbl", &stbl);

    let mut mdhd = Vec::new();
    mdhd.extend_from_slice(&[0; 16]);
    mdhd.extend_from_slice(&TIMESCALE.to_be_bytes());
    mdhd.extend_from_slice(&0u64.to_be_bytes()); // Unknown; the fragments carry the media time.
    mdhd.extend_from_slice(&0x55c4u16.to_be_bytes()); // Language "und".
    mdhd.extend_from_slice(&[0; 2]);
    let mut hdlr = Vec::new();
    hdlr.extend_from_slice(&[0; 4]);
    hdlr.extend_from_slice(b"vide");
    hdlr.extend_from_slice(&[0; 12]);
    hdlr.extend_from_slice(b"VideoHandler\0");
    let mut mdia = Vec::new();
    full_box(&mut mdia, b"mdhd", 1, 0, &mdhd);
    full_box(&mut mdia, b"hdlr", 0, 0, &hdlr);
    boxed(&mut mdia, b"minf", &minf);

    let mut tkhd = Vec::new();
    tkhd.extend_from_slice(&[0; 16]);
    tkhd.extend_from_slice(&TRACK_ID.to_be_bytes());
    tkhd.extend_from_slice(&[0; 4]);
    let tkhd_duration_in_tkhd = tkhd.len();
    tkhd.extend_from_slice(&0u64.to_be_bytes());
    tkhd.extend_from_slice(&[0; 16]); // Reserved, layer, alternate group, volume, reserved.
    for value in UNITY_MATRIX {
        tkhd.extend_from_slice(&value.to_be_bytes());
    }
    tkhd.extend_from_slice(&(width << 16).to_be_bytes());
    tkhd.extend_from_slice(&(height << 16).to_be_bytes());
    let mut trak = Vec::new();
    full_box(&mut trak, b"tkhd", 1, 3, &tkhd);
    boxed(&mut trak, b"mdia", &mdia);
    let tkhd_duration = (moov.len() + 8 + 12 + tkhd_duration_in_tkhd) as u64;
    boxed(&mut moov, b"trak", &trak);

    let mut mvex = Vec::new();
    full_box(&mut mvex, b"mehd", 1, 0, &0u64.to_be_bytes());
    let mut trex = Vec::new();
    trex.extend_from_slice(&TRACK_ID.to_be_bytes());
    trex.extend_from_slice(&1u32.to_be_bytes()); // Sample description index.
    trex.extend_from_slice(&[0; 12]);
    full_box(&mut mvex, b"trex", 0, 0, &trex);
    let mehd_duration = (moov.len() + 8 + 12) as u64;
    boxed(&mut moov, b"mvex", &mvex);

    Moov { bytes: moov, mvhd_duration, tkhd_duration, mehd_duration }
}

fn stsd(width: u32, height: u32, sps: &[u8], pps: &[u8]) -> Vec<u8> {
    let mut avcc = vec![1, sps.get(1).copied().unwrap_or(66), sps.get(2).copied().unwrap_or(0), sps.get(3).copied().unwrap_or(30), 0xff, 0xe1];
    avcc.extend_from_slice(&(sps.len() as u16).to_be_bytes());
    avcc.extend_from_slice(sps);
    avcc.push(1);
    avcc.extend_from_slice(&(pps.len() as u16).to_be_bytes());
    avcc.extend_from_slice(pps);

    let mut avc1 = Vec::new();
    avc1.extend_from_slice(&[0; 6]);
    avc1.extend_from_slice(&1u16.to_be_bytes()); // Data reference index.
    avc1.extend_from_slice(&[0; 16]);
    avc1.extend_from_slice(&(width as u16).to_be_bytes());
    avc1.extend_from_slice(&(height as u16).to_be_bytes());
    avc1.extend_from_slice(&0x0048_0000u32.to_be_bytes());
    avc1.extend_from_slice(&0x0048_0000u32.to_be_bytes());
    avc1.extend_from_slice(&[0; 4]);
    avc1.extend_from_slice(&1u16.to_be_bytes()); // Frame count.
    avc1.extend_from_slice(&[0; 32]); // Compressor name.
    avc1.extend_from_slice(&0x0018u16.to_be_bytes());
    avc1.extend_from_slice(&0xffffu16.to_be_bytes());
    boxed(&mut avc1, b"avcC", &avcc);

    let mut entries = Vec::new();
    entries.extend_from_slice(&1u32.to_be_bytes());
    boxed(&mut entries, b"avc1", &avc1);
    let mut stsd = Vec::new();
    full_box(&mut stsd, b"stsd", 0, 0, &entries);
    stsd
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn splits_three_and_four_byte_start_codes_and_removes_parameter_sets() {
        let stream = [0, 0, 0, 1, 0x67, 1, 2, 0, 0, 1, 0x68, 3, 0, 0, 0, 1, 0x65, 9, 9, 0, 0, 1, 0x41, 7];
        let (mut sps, mut pps) = (None, None);
        let unit = annexb_to_avcc(&stream, &mut sps, &mut pps);
        assert_eq!(sps.as_deref(), Some(&[0x67, 1, 2][..]));
        assert_eq!(pps.as_deref(), Some(&[0x68, 3][..]));
        assert!(unit.sync);
        assert_eq!(unit.data, [0, 0, 0, 3, 0x65, 9, 9, 0, 0, 0, 2, 0x41, 7]);
    }

    fn writer(cap: u64) -> Fmp4Writer<std::io::Cursor<Vec<u8>>> {
        Fmp4Writer::create(std::io::Cursor::new(Vec::new()), 16, 16, &[0x67, 0x42, 0, 30], &[0x68, 1], cap).unwrap().unwrap()
    }

    #[test]
    fn projected_size_matches_committed_size() {
        let mut writer = writer(1 << 20);
        let unit = AccessUnit { data: vec![0, 0, 0, 1, 0x65], sync: true };
        writer.push(&unit, 0).unwrap();
        writer.push(&unit, 3000).unwrap();
        let projected = writer.projected_bytes();
        writer.finish(6000).unwrap();
        assert_eq!(writer.committed_bytes(), projected);
        assert_eq!(writer.into_inner().into_inner().len() as u64, projected);
    }

    #[test]
    fn header_over_the_cap_is_refused_and_fits_respects_the_cap() {
        assert!(Fmp4Writer::create(std::io::Cursor::new(Vec::new()), 16, 16, &[0x67], &[0x68], 10).unwrap().is_none());
        let writer = writer(4000);
        let free = 4000 - writer.committed_bytes();
        let fits = free - FRAG_FIXED_BYTES - FRAG_SAMPLE_BYTES;
        assert!(writer.fits(&AccessUnit { data: vec![0; fits as usize], sync: true }, 0));
        assert!(!writer.fits(&AccessUnit { data: vec![0; fits as usize + 1], sync: true }, 0));
    }

    #[test]
    fn the_cap_counts_the_fragment_a_new_sample_would_open() {
        let mut writer = writer(4000);
        let unit = AccessUnit { data: vec![0; 8], sync: true };
        writer.push(&unit, 0).unwrap();
        let used = writer.projected_bytes();
        let free = 4000 - used;
        let next_fragment = FRAG_FIXED_BYTES + FRAG_SAMPLE_BYTES;
        let due = u64::from(TIMESCALE);
        assert!(writer.fits(&AccessUnit { data: vec![0; (free - next_fragment) as usize], sync: false }, due));
        assert!(!writer.fits(&AccessUnit { data: vec![0; (free - next_fragment + 1) as usize], sync: false }, due));
    }

    #[test]
    fn a_failed_write_keeps_the_last_commit() {
        struct Limited(std::io::Cursor<Vec<u8>>, usize);
        impl Write for Limited {
            fn write(&mut self, buffer: &[u8]) -> io::Result<usize> {
                if self.0.position() as usize + buffer.len() > self.1 {
                    return Err(io::Error::from_raw_os_error(28));
                }
                self.0.write(buffer)
            }
            fn flush(&mut self) -> io::Result<()> {
                Ok(())
            }
        }
        impl Seek for Limited {
            fn seek(&mut self, position: SeekFrom) -> io::Result<u64> {
                self.0.seek(position)
            }
        }
        let mut writer = Fmp4Writer::create(Limited(std::io::Cursor::new(Vec::new()), 900), 16, 16, &[0x67, 0x42, 0, 30], &[0x68, 1], 1 << 20).unwrap().unwrap();
        let unit = AccessUnit { data: vec![0; 40], sync: true };
        writer.push(&unit, 0).unwrap();
        writer.commit(100).unwrap();
        let committed = writer.committed_bytes();
        let huge = AccessUnit { data: vec![0; 4000], sync: true };
        writer.push(&huge, 100).unwrap();
        assert!(writer.commit(200).is_err());
        assert_eq!(writer.committed_bytes(), committed);
        writer.finish_committed().unwrap();
        assert_eq!(writer.committed_samples(), 1);
    }
}
