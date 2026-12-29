//! Pixel work of the recording pipeline: area-averaged downscale and RGBA to I420.

/// Largest even size that fits within the bounds, keeps the aspect ratio and never upscales.
pub fn fit_even(width: u32, height: u32, max_width: u32, max_height: u32) -> (u32, u32) {
    let scale = (f64::from(max_width) / f64::from(width)).min(f64::from(max_height) / f64::from(height)).min(1.0);
    let even = |value: f64| ((value.floor() as u32) & !1).max(2);
    (even(f64::from(width) * scale), even(f64::from(height) * scale))
}

/// Area-averaged resize of tightly packed RGBA8; an axis that grows repeats source pixels.
// `as_chunks` made this loop about 5% slower (2560x1440 to 1920x1080, rustc 1.101.0, x86-64).
#[expect(clippy::chunks_exact_to_as_chunks)]
pub fn downscale_rgba(source: &[u8], from: (u32, u32), to: (u32, u32)) -> Vec<u8> {
    let (from_width, from_height) = (from.0 as usize, from.1 as usize);
    let (to_width, to_height) = (to.0 as usize, to.1 as usize);
    debug_assert_eq!(source.len(), from_width * from_height * 4);
    let spans = |from: usize, to: usize| -> Vec<(u32, u32)> {
        (0..to)
            .map(|index| {
                let start = index * from / to;
                let end = ((index + 1) * from / to).max(start + 1).min(from);
                (start as u32, end as u32)
            })
            .collect()
    };
    let columns = spans(from_width, to_width);
    let rows = spans(from_height, to_height);
    let mut out = vec![0u8; to_width * to_height * 4];
    let mut accumulated = vec![0u32; to_width * 4];
    for (&(row_start, row_end), out_row) in rows.iter().zip(out.chunks_exact_mut(to_width * 4)) {
        accumulated.fill(0);
        for row in row_start..row_end {
            let line = &source[row as usize * from_width * 4..(row as usize + 1) * from_width * 4];
            for (&(start, end), sum) in columns.iter().zip(accumulated.chunks_exact_mut(4)) {
                for pixel in line[start as usize * 4..end as usize * 4].chunks_exact(4) {
                    sum[0] += u32::from(pixel[0]);
                    sum[1] += u32::from(pixel[1]);
                    sum[2] += u32::from(pixel[2]);
                    sum[3] += u32::from(pixel[3]);
                }
            }
        }
        let rows_in = row_end - row_start;
        for ((&(start, end), sum), pixel) in columns.iter().zip(accumulated.chunks_exact(4)).zip(out_row.chunks_exact_mut(4)) {
            let count = (end - start) * rows_in;
            for channel in 0..4 {
                pixel[channel] = ((sum[channel] + count / 2) / count) as u8;
            }
        }
    }
    out
}

/// BT.709 limited-range planar 4:2:0, matching the color description written in the stream.
pub struct I420 {
    pub y: Vec<u8>,
    pub u: Vec<u8>,
    pub v: Vec<u8>,
}

impl I420 {
    pub fn new(width: u32, height: u32) -> Self {
        let (width, height) = (width as usize, height as usize);
        Self { y: vec![0; width * height], u: vec![0; width / 2 * (height / 2)], v: vec![0; width / 2 * (height / 2)] }
    }

    /// `rgba` is tightly packed; width and height are even.
    pub fn read_rgba(&mut self, rgba: &[u8], width: u32, height: u32) {
        let (width, height) = (width as usize, height as usize);
        debug_assert!(width % 2 == 0 && height % 2 == 0 && rgba.len() == width * height * 4);
        let stride = width * 4;
        let chroma_width = width / 2;
        for row in 0..height / 2 {
            let (top, bottom) = rgba[row * 2 * stride..(row * 2 + 2) * stride].split_at(stride);
            let (y_top, y_bottom) = self.y[row * 2 * width..(row * 2 + 2) * width].split_at_mut(width);
            let u_row = &mut self.u[row * chroma_width..(row + 1) * chroma_width];
            let v_row = &mut self.v[row * chroma_width..(row + 1) * chroma_width];
            for column in 0..chroma_width {
                let (mut red, mut green, mut blue) = (0i32, 0i32, 0i32);
                for (line, luma) in [(top, &mut *y_top), (bottom, &mut *y_bottom)] {
                    for offset in 0..2 {
                        let at = (column * 2 + offset) * 4;
                        let (r, g, b) = (i32::from(line[at]), i32::from(line[at + 1]), i32::from(line[at + 2]));
                        luma[column * 2 + offset] = (((47 * r + 157 * g + 16 * b + 128) >> 8) + 16) as u8;
                        red += r;
                        green += g;
                        blue += b;
                    }
                }
                // Coefficients are Q8 and the sum covers four pixels, so shift by ten.
                u_row[column] = (((-26 * red - 87 * green + 112 * blue + 512) >> 10) + 128) as u8;
                v_row[column] = (((112 * red - 102 * green - 10 * blue + 512) >> 10) + 128) as u8;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fit_never_upscales_keeps_aspect_and_is_even() {
        assert_eq!(fit_even(2560, 1440, 1920, 1080), (1920, 1080));
        assert_eq!(fit_even(1000, 1000, 1920, 1080), (1000, 1000));
        assert_eq!(fit_even(1001, 777, 1920, 1080), (1000, 776));
        assert_eq!(fit_even(3840, 1080, 1920, 1080), (1920, 540));
        assert_eq!(fit_even(1, 1, 16, 16), (2, 2));
    }

    #[test]
    fn known_colors_convert_to_bt709_limited_range() {
        let mut frame = I420::new(2, 2);
        for ((r, g, b), (y, u, v)) in [
            ((0, 0, 0), (16, 128, 128)),
            ((255, 255, 255), (235, 128, 128)),
            ((255, 0, 0), (63, 102, 240)),
            ((0, 255, 0), (173, 42, 26)),
            ((0, 0, 255), (32, 240, 118)),
        ] {
            let pixels: Vec<u8> = [r, g, b, 255].repeat(4);
            frame.read_rgba(&pixels, 2, 2);
            for (actual, expected, name) in [(frame.y[0], y, "y"), (frame.u[0], u, "u"), (frame.v[0], v, "v")] {
                assert!((i32::from(actual) - expected).abs() <= 1, "{name} of {r},{g},{b}: {actual} vs {expected}");
            }
        }
    }

    #[test]
    fn downscale_averages_and_identity_is_exact() {
        let source = [10, 20, 30, 255, 30, 40, 50, 255];
        assert_eq!(downscale_rgba(&source, (2, 1), (1, 1)), [20, 30, 40, 255]);
        assert_eq!(downscale_rgba(&source, (2, 1), (2, 1)), source);
    }
}
