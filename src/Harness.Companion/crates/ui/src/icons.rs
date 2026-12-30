//! State icons and Harness's logo, drawn in code so there is nothing to ship or look up. Each state has its own color and
//! shape, so they differ without relying on color vision.
use crate::TrayState;

/// Supersamples per side when deciding a pixel's coverage.
const SAMPLES: u32 = 4;

/// One state's icon as `size` x `size` straight-alpha RGBA.
pub fn render_icon(state: TrayState, size: u32) -> Vec<u8> {
    let fill = match state {
        TrayState::Idle => [46, 160, 67],
        TrayState::Working => [31, 111, 235],
        TrayState::Controlling => [219, 109, 40],
        TrayState::Stopped => [207, 34, 46],
        TrayState::Disconnected => [110, 118, 129],
    };
    draw(size, fill, [255; 3], |u, v| (u * u + v * v <= 0.92 * 0.92).then(|| in_mark(state, u, v)))
}

/// Harness's logo, as `web/public/favicon.svg` has it: for the program itself, where a state would be out of date.
pub fn render_logo(size: u32) -> Vec<u8> {
    draw(size, [0x09, 0x10, 0x0f], [0x5d, 0xd7, 0xc1], |u, v| {
        let (u, v) = (u.abs(), v.abs());
        let inside = (u - 0.5625).max(0.0).hypot((v - 0.5625).max(0.0)) <= 0.4375;
        inside.then_some(if u < 0.1875 { v <= 0.125 } else { u <= 0.4375 && v <= 0.53125 })
    })
}

/// A picture of two colors. `at` says for a point whether it is in the shape, and then whether it is in the mark on it.
fn draw(size: u32, fill: [u8; 3], ink: [u8; 3], at: impl Fn(f64, f64) -> Option<bool>) -> Vec<u8> {
    let mut rgba = Vec::with_capacity((size * size * 4) as usize);
    for y in 0..size {
        for x in 0..size {
            let (mut shape, mut mark) = (0u32, 0u32);
            for sub_y in 0..SAMPLES {
                for sub_x in 0..SAMPLES {
                    // Unit coordinates with the origin at the center, each axis -1 to 1.
                    let u = ((f64::from(x) + (f64::from(sub_x) + 0.5) / f64::from(SAMPLES)) / f64::from(size)).mul_add(2.0, -1.0);
                    let v = ((f64::from(y) + (f64::from(sub_y) + 0.5) / f64::from(SAMPLES)) / f64::from(size)).mul_add(2.0, -1.0);
                    if let Some(marked) = at(u, v) {
                        shape += 1;
                        mark += u32::from(marked);
                    }
                }
            }
            let total = SAMPLES * SAMPLES;
            let blend = |channel: usize| ((u32::from(fill[channel]) * (shape - mark) + u32::from(ink[channel]) * mark) / shape.max(1)) as u8;
            rgba.extend_from_slice(&[blend(0), blend(1), blend(2), (shape * 255 / total) as u8]);
        }
    }
    rgba
}

/// The white glyph inside the disc.
fn in_mark(state: TrayState, u: f64, v: f64) -> bool {
    match state {
        // A check mark.
        TrayState::Idle => {
            let long = distance_to_segment(u, v, (-0.05, 0.38), (0.48, -0.32));
            let short = distance_to_segment(u, v, (-0.05, 0.38), (-0.4, 0.05));
            long.min(short) < 0.11
        }
        // Three dots: work under way.
        TrayState::Working => [-0.42, 0.0, 0.42].iter().any(|&center| (u - center).powi(2) + v * v < 0.15 * 0.15),
        // A pointer arrow: the screen and input are in use.
        TrayState::Controlling => {
            let head = distance_to_segment(u, v, (-0.32, -0.5), (-0.32, 0.28)).min(distance_to_segment(u, v, (-0.32, -0.5), (0.3, 0.1))).min(distance_to_segment(u, v, (-0.32, 0.28), (0.3, 0.1))) < 0.07;
            let inside = point_in_triangle((u, v), (-0.32, -0.5), (-0.32, 0.28), (0.3, 0.1));
            let tail = distance_to_segment(u, v, (-0.08, 0.15), (0.14, 0.55)) < 0.08;
            head || inside || tail
        }
        // A stop square.
        TrayState::Stopped => u.abs() < 0.42 && v.abs() < 0.42,
        // A broken link: a slash across a ring.
        TrayState::Disconnected => {
            let radius = (u * u + v * v).sqrt();
            ((0.34..0.5).contains(&radius)) || distance_to_segment(u, v, (-0.6, 0.6), (0.6, -0.6)) < 0.08
        }
    }
}

fn distance_to_segment(u: f64, v: f64, a: (f64, f64), b: (f64, f64)) -> f64 {
    let (dx, dy) = (b.0 - a.0, b.1 - a.1);
    let along = (((u - a.0) * dx + (v - a.1) * dy) / (dx * dx + dy * dy)).clamp(0.0, 1.0);
    (u - a.0 - along * dx).hypot(v - a.1 - along * dy)
}

fn point_in_triangle(point: (f64, f64), a: (f64, f64), b: (f64, f64), c: (f64, f64)) -> bool {
    let side = |from: (f64, f64), to: (f64, f64)| (to.0 - from.0) * (point.1 - from.1) - (to.1 - from.1) * (point.0 - from.0);
    let (first, second, third) = (side(a, b), side(b, c), side(c, a));
    (first >= 0.0 && second >= 0.0 && third >= 0.0) || (first <= 0.0 && second <= 0.0 && third <= 0.0)
}

#[cfg(test)]
mod tests {
    use super::*;

    const STATES: [TrayState; 5] = [TrayState::Idle, TrayState::Working, TrayState::Controlling, TrayState::Stopped, TrayState::Disconnected];

    #[test]
    fn every_state_has_its_own_icon_at_every_tray_size() {
        for size in [16, 22, 32, 64] {
            let icons: Vec<Vec<u8>> = STATES.iter().map(|state| render_icon(*state, size)).collect();
            for (index, icon) in icons.iter().enumerate() {
                assert_eq!(icon.len() as u32, size * size * 4);
                assert!(!icons[..index].contains(icon), "state {index} repeats an earlier icon at {size}");
            }
        }
    }

    /// The glyph must survive at the smallest size, or the states differ only by color.
    #[test]
    fn the_glyph_differs_without_color_at_tray_size() {
        let shape = |state| -> Vec<bool> { render_icon(state, 22).as_chunks::<4>().0.iter().map(|pixel| pixel[0] > 200 && pixel[1] > 200 && pixel[2] > 200).collect() };
        let shapes: Vec<Vec<bool>> = STATES.iter().map(|state| shape(*state)).collect();
        for (index, shape) in shapes.iter().enumerate() {
            assert!(shape.iter().filter(|&&white| white).count() >= 10, "state {index} has almost no glyph");
            for other in &shapes[..index] {
                let different = shape.iter().zip(other).filter(|(a, b)| a != b).count();
                assert!(different >= 10, "state {index} looks like an earlier one without color");
            }
        }
    }

    #[test]
    fn the_corners_are_transparent_and_the_center_opaque() {
        let icon = render_icon(TrayState::Stopped, 32);
        assert_eq!(icon[3], 0);
        assert_eq!(icon[(16 * 32 + 16) * 4 + 3], 255);
        let logo = render_logo(32);
        assert_eq!((logo[3], &logo[(16 * 32 + 16) * 4..][..4]), (0, &[0x5d, 0xd7, 0xc1, 255][..]), "the bar of the H");
    }
}
