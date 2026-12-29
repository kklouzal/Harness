//! Pixel layouts of Windows capture: BGRA rows and DXGI's unrotated desktop image. Pure, so the tests
//! run on every host.

/// Converts top-down BGRA rows to tightly packed opaque RGBA.
pub(crate) fn bgra_rows_to_rgba(source: &[u8], pitch: usize, width: usize, height: usize) -> Vec<u8> {
    let mut rgba = vec![0u8; width * height * 4];
    for (row, out) in source.chunks(pitch).take(height).zip(rgba.chunks_exact_mut(width * 4)) {
        for (from, to) in row.as_chunks::<4>().0.iter().zip(out.as_chunks_mut::<4>().0) {
            to.copy_from_slice(&[from[2], from[1], from[0], 255]);
        }
    }
    rgba
}

/// Turns DXGI's desktop image upright: `degrees` is the clockwise rotation the output applies, from
/// `DXGI_OUTDUPL_DESC.Rotation`. Returns the pixels and the displayed size.
pub(crate) fn rotate_to_display(rgba: Vec<u8>, width: usize, height: usize, degrees: u32) -> (Vec<u8>, usize, usize) {
    let (out_width, out_height) = match degrees {
        90 | 270 => (height, width),
        180 => (width, height),
        _ => return (rgba, width, height),
    };
    let mut out = vec![0u8; rgba.len()];
    for source_y in 0..height {
        for source_x in 0..width {
            let (x, y) = match degrees {
                90 => (height - 1 - source_y, source_x),
                180 => (width - 1 - source_x, height - 1 - source_y),
                _ => (source_y, width - 1 - source_x),
            };
            let from = (source_y * width + source_x) * 4;
            let to = (y * out_width + x) * 4;
            out[to..to + 4].copy_from_slice(&rgba[from..from + 4]);
        }
    }
    (out, out_width, out_height)
}

/// Copies `(x, y, width, height)` out of a tightly packed RGBA image.
pub(crate) fn crop_rgba(rgba: &[u8], image_width: usize, x: usize, y: usize, width: usize, height: usize) -> Vec<u8> {
    let mut out = Vec::with_capacity(width * height * 4);
    for row in y..y + height {
        let start = (row * image_width + x) * 4;
        out.extend_from_slice(&rgba[start..start + width * 4]);
    }
    out
}

/// `SendInput` absolute coordinates: 0..=65535 across the virtual desktop. Windows maps a value back as
/// `value * size / 65536`, truncating, so only the rounded-up value lands on the pixel asked for: rounding
/// to nearest missed 43% of a 1280x800 desktop by one pixel, measured with `desktop_selftest pointer-sweep`.
pub(crate) fn normalize_to_virtual_desktop(position: i32, origin: i32, size: i32) -> i32 {
    let offset = i64::from(position) - i64::from(origin);
    let size = i64::from(size.max(1));
    ((offset * 65536 + size - 1) / size).clamp(0, 65535) as i32
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A 3x2 image whose red channel identifies each source pixel.
    fn sample() -> Vec<u8> {
        (0..6u8).flat_map(|value| [value, 0, 0, 255]).collect()
    }

    fn reds(image: &[u8]) -> Vec<u8> {
        image.as_chunks::<4>().0.iter().map(|pixel| pixel[0]).collect()
    }

    #[test]
    fn rotation_turns_the_image_clockwise() {
        // Source:  0 1 2
        //          3 4 5
        let (image, width, height) = rotate_to_display(sample(), 3, 2, 90);
        assert_eq!((width, height), (2, 3));
        assert_eq!(reds(&image), [3, 0, 4, 1, 5, 2]);
        let (image, width, height) = rotate_to_display(sample(), 3, 2, 180);
        assert_eq!((width, height), (3, 2));
        assert_eq!(reds(&image), [5, 4, 3, 2, 1, 0]);
        let (image, width, height) = rotate_to_display(sample(), 3, 2, 270);
        assert_eq!((width, height), (2, 3));
        assert_eq!(reds(&image), [2, 5, 1, 4, 0, 3]);
        assert_eq!(rotate_to_display(sample(), 3, 2, 0).0, sample());
    }

    #[test]
    fn rows_respect_the_pitch_and_channels_swap() {
        let source = [1, 2, 3, 0, 9, 9, 9, 9, 4, 5, 6, 0, 9, 9, 9, 9];
        assert_eq!(bgra_rows_to_rgba(&source, 8, 1, 2), [3, 2, 1, 255, 6, 5, 4, 255]);
    }

    #[test]
    fn crop_selects_the_window() {
        assert_eq!(reds(&crop_rgba(&sample(), 3, 1, 1, 2, 1)), [4, 5]);
    }

    #[test]
    fn normalized_coordinates_cover_a_virtual_desktop_with_a_negative_origin() {
        // Windows maps a normalized value back with `value * size / 65536`, truncating. Every pixel of every
        // size must come back exactly, including negative origins and the far edge.
        let map_back = |value: i32, origin: i32, size: i32| origin + ((i64::from(value) * i64::from(size)) / 65536) as i32;
        for (origin, size) in [(0, 1280), (0, 800), (0, 1920), (-1920, 1920 + 2560), (-3840, 7680), (-1200, 1200 + 1440), (0, 65535), (0, 1)] {
            for position in origin..origin + size {
                let normalized = normalize_to_virtual_desktop(position, origin, size);
                assert!((0..=65535).contains(&normalized));
                assert_eq!(map_back(normalized, origin, size), position, "{position} in {size} from {origin} maps to {normalized}");
            }
        }
    }
}
