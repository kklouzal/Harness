//! The glow: a soft light along the edges of a screen while an agent uses it, so the person there sees it at a glance.
//! The app decides when and where; this puts it on the screen and fades it. It is made of four thin strips to a screen
//! that take no input and no focus, on a thread and a connection of its own that exist only while something shows. It is
//! drawn again only while it fades. When the program ends, however it ends, the desktop takes the strips away with it.
#[cfg(target_os = "linux")]
pub(crate) mod wayland;
#[cfg(windows)]
pub(crate) mod windows;
#[cfg(target_os = "linux")]
pub(crate) mod x11;

#[cfg(target_os = "linux")]
use crate::linux::wake::Wake;
#[cfg(windows)]
use self::windows::Wake;
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

/// The product's accent color, as red, green and blue.
const COLOR: [u8; 3] = [0x5d, 0xd7, 0xc1];
/// How far the light reaches into the screen at 100% scale. Beyond two thirds of it, almost nothing is left.
const REACH: f64 = 24.0;
/// How much of what is under it the light covers at the very edge.
const PEAK: f64 = 0.5;
/// How long it takes to come or to go.
const FADE: Duration = Duration::from_millis(300);
/// How many steps of brightness a fade has.
const LEVELS: u8 = 20;
const LEVEL_TIME: Duration = Duration::from_millis(FADE.as_millis() as u64 / LEVELS as u64);

/// The edges of a screen, one strip each. Where two meet they overlap, which makes the light a little brighter there.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Edge {
    Top,
    Bottom,
    Left,
    Right,
}

const EDGES: [Edge; 4] = [Edge::Top, Edge::Bottom, Edge::Left, Edge::Right];

impl Edge {
    /// Whether the strip runs along the width of the screen.
    fn is_horizontal(self) -> bool {
        matches!(self, Self::Top | Self::Bottom)
    }

    /// Whether the outer end of the strip is its first row or column.
    fn starts_outside(self) -> bool {
        matches!(self, Self::Top | Self::Left)
    }

    /// The strip of a screen at `(x, y)`, `depth` pixels deep, as `(x, y, width, height)`.
    fn strip(self, (x, y, width, height): (i32, i32, u32, u32), depth: u32) -> (i32, i32, u32, u32) {
        let (across, down) = (depth.min(width), depth.min(height));
        match self {
            Self::Top => (x, y, width, down),
            Self::Bottom => (x, y + (height - down) as i32, width, down),
            Self::Left => (x, y, across, height),
            Self::Right => (x + (width - across) as i32, y, across, height),
        }
    }
}

/// The light from the edge of the screen inwards, one premultiplied blue, green, red and alpha per pixel.
fn light(depth: u32, level: u8) -> Vec<[u8; 4]> {
    let brightness = f64::from(level) / f64::from(LEVELS);
    // Slow at both ends, so neither end of a fade is an edge the eye catches.
    let eased = brightness * brightness * (3.0 - 2.0 * brightness);
    (0..depth)
        .map(|pixel| {
            let away = 1.0 - (f64::from(pixel) + 0.5) / f64::from(depth);
            let alpha = PEAK * eased * away * away;
            let part = |value: u8| (f64::from(value) * alpha).round() as u8;
            [part(COLOR[2]), part(COLOR[1]), part(COLOR[0]), (255.0 * alpha).round() as u8]
        })
        .collect()
}

/// A screen to light up, as the backend that shares it knows it.
#[derive(Debug, Clone, PartialEq)]
pub(crate) struct Place {
    /// The desktop's name for the screen.
    pub name: Option<String>,
    /// Where it is, in the units its desktop places screens in.
    pub area: Option<(i32, i32, u32, u32)>,
}

/// A screen as the desktop the glow is drawn on describes it.
struct Screen {
    name: Option<String>,
    area: (i32, i32, u32, u32),
}

/// Which of the screens `place` is: by name, then by where it is. All of them if neither tells, because an agent is at
/// work on one of them. One with a name and no area is named as the glow's desktop does, so it is that screen or gone.
fn screens_of(place: &Place, screens: &[&Screen]) -> Vec<usize> {
    let named = place.name.as_ref().and_then(|name| screens.iter().position(|screen| screen.name.as_ref() == Some(name)));
    if named.is_some() || (place.name.is_some() && place.area.is_none()) {
        return named.into_iter().collect();
    }
    // X11 programs on a Wayland desktop can see every screen larger than it is there, all by the same factor.
    let is_at = |(x, y, width, height): (i32, i32, u32, u32), screen: &Screen| {
        let (at_x, at_y, wide, high) = screen.area;
        let scaled = |value: i32| (f64::from(value) * f64::from(wide) / f64::from(width.max(1))).round() as i32;
        width > 0 && scaled(x).abs_diff(at_x) <= 1 && scaled(y).abs_diff(at_y) <= 1 && (scaled(height as i32) - high as i32).abs() <= 2
    };
    let here: Vec<usize> = place.area.map_or_else(Vec::new, |area| (0..screens.len()).filter(|&index| is_at(area, screens[index])).collect());
    if here.len() == 1 { here } else { (0..screens.len()).collect() }
}

/// The level each screen is drawn at. One that two places name takes the brighter.
fn levels_of(places: &[(Place, u8)], screens: &[&Screen]) -> Vec<u8> {
    let mut levels = vec![0; screens.len()];
    for (place, level) in places {
        for index in screens_of(place, screens) {
            levels[index] = levels[index].max(*level);
        }
    }
    levels
}

/// One desktop's way to draw the strips. It lives on the glow's thread, and taking it down removes them.
pub(crate) trait Canvas {
    /// Makes the desktop show these places at these levels. Does nothing for what it shows already.
    fn draw(&mut self, places: &[(Place, u8)]) -> Result<(), String>;
    /// Puts the strips in front again, where other windows can have come to stand before them.
    fn raise(&mut self) -> Result<(), String> {
        Ok(())
    }
    /// Sleeps until `wake` is signalled, the screens change or the time is up.
    fn wait(&mut self, wake: &Wake, timeout: Option<Duration>) -> Result<(), String>;
}

#[derive(Default)]
struct State {
    wanted: Vec<Place>,
    /// Asked for since the thread last looked.
    asked: bool,
    /// Told when what is wanted changes. There while the thread runs.
    wake: Option<Arc<Wake>>,
    /// Why the last one ended early or never showed.
    problem: Option<String>,
}

#[derive(Default)]
struct Shared {
    state: Mutex<State>,
    ended: Condvar,
}

/// Turns the glow on and off. Dropping it takes the glow away.
#[derive(Default)]
pub(crate) struct Glow(Arc<Shared>);

impl Glow {
    /// Shows it at these places and nowhere else. Returns at once, and nothing that goes wrong with it stops anything.
    pub fn show(&self, places: Vec<Place>, open: impl Fn() -> Result<Box<dyn Canvas>, String> + Send + 'static) {
        let mut state = self.0.state.lock().unwrap();
        let nothing = places.is_empty();
        state.wanted = places;
        state.asked = true;
        if let Some(wake) = &state.wake {
            wake.signal();
            return;
        }
        if nothing {
            return;
        }
        let started = Wake::new().map(Arc::new).and_then(|wake| {
            let (shared, thread_wake) = (self.0.clone(), wake.clone());
            std::thread::Builder::new().name("glow".into()).spawn(move || shared.run(&open, &thread_wake))?;
            Ok(wake)
        });
        match started {
            Ok(wake) => state.wake = Some(wake),
            Err(error) => state.problem = Some(error.to_string()),
        }
    }

    /// Waits for one that is going to be gone.
    pub fn wait_gone(&self, longest: Duration) {
        let state = self.0.state.lock().unwrap();
        drop(self.0.ended.wait_timeout_while(state, longest, |state| state.wake.is_some()).unwrap());
    }

    pub fn problem(&self) -> Option<String> {
        self.0.state.lock().unwrap().problem.clone()
    }
}

impl Drop for Glow {
    fn drop(&mut self) {
        let mut state = self.0.state.lock().unwrap();
        state.wanted.clear();
        if let Some(wake) = &state.wake {
            wake.signal();
        }
    }
}

impl Shared {
    fn run(&self, open: &dyn Fn() -> Result<Box<dyn Canvas>, String>, wake: &Wake) {
        loop {
            let outcome = open().and_then(|mut canvas| self.follow(canvas.as_mut(), wake));
            let mut state = self.state.lock().unwrap();
            // Wanted again since the last look, by a call that took this thread to be still at it.
            if outcome.is_ok() && !state.wanted.is_empty() {
                continue;
            }
            state.wake = None;
            state.problem = outcome.err();
            self.ended.notify_all();
            return;
        }
    }

    /// Draws what is wanted until nothing is.
    fn follow(&self, canvas: &mut dyn Canvas, wake: &Wake) -> Result<(), String> {
        let steady = desktop_wants_no_motion();
        let mut shown: Vec<(Place, Duration)> = Vec::new();
        let mut last = Instant::now();
        loop {
            wake.clear();
            let (wanted, asked) = {
                let mut state = self.state.lock().unwrap();
                (state.wanted.clone(), std::mem::take(&mut state.asked))
            };
            let now = Instant::now();
            let resting = advance(&mut shown, &wanted, if steady { FADE } else { now - last });
            last = now;
            let levels: Vec<(Place, u8)> = shown.iter().map(|(place, lit)| (place.clone(), level_at(*lit))).collect();
            canvas.draw(&levels)?;
            if asked {
                canvas.raise()?;
            }
            shown.retain(|(place, lit)| !lit.is_zero() || wanted.contains(place));
            if !resting {
                canvas.wait(wake, Some(LEVEL_TIME))?;
                continue;
            }
            if shown.is_empty() {
                return Ok(());
            }
            canvas.wait(wake, None)?;
            last = Instant::now();
        }
    }
}

/// Moves every place's light on by `time`, towards full for the wanted ones and towards nothing for the others. True once
/// none has further to go.
fn advance(shown: &mut Vec<(Place, Duration)>, wanted: &[Place], time: Duration) -> bool {
    for place in wanted {
        if !shown.iter().any(|(known, _)| known == place) {
            shown.push((place.clone(), Duration::ZERO));
        }
    }
    let mut resting = true;
    for (place, lit) in shown {
        let goal = if wanted.contains(place) { FADE } else { Duration::ZERO };
        *lit = if goal.is_zero() { lit.saturating_sub(time) } else { (*lit + time).min(FADE) };
        resting &= *lit == goal;
    }
    resting
}

fn level_at(lit: Duration) -> u8 {
    (lit.as_secs_f64() / FADE.as_secs_f64() * f64::from(LEVELS)).round() as u8
}

/// Whether the person asked the desktop for no animations, as far as it says so. Then the glow comes and goes at once.
#[cfg(target_os = "linux")]
fn desktop_wants_no_motion() -> bool {
    crate::linux::animations_are_off()
}

#[cfg(windows)]
fn desktop_wants_no_motion() -> bool {
    self::windows::animations_are_off()
}

#[cfg(test)]
mod tests {
    use super::*;

    const SCREEN: (i32, i32, u32, u32) = (100, -50, 1920, 1080);

    #[test]
    fn the_light_is_strongest_at_the_edge_and_fades_to_nothing() {
        let line = light(24, LEVELS);
        assert_eq!(line.len(), 24);
        assert!(line.is_sorted_by(|outer, inner| outer[3] >= inner[3]), "{line:?}");
        assert!((100..=(255.0 * PEAK) as u8).contains(&line[0][3]) && line[23][3] == 0, "{line:?}");
        // Premultiplied, so no color may be above the alpha.
        assert!(line.iter().all(|[blue, green, red, alpha]| blue.max(green).max(red) <= alpha));
        assert!(light(24, 0).iter().all(|pixel| *pixel == [0; 4]));
        let brightness: Vec<u8> = (0..=LEVELS).map(|level| light(24, level)[0][3]).collect();
        assert!(brightness.is_sorted(), "{brightness:?}");
    }

    #[test]
    fn strips_lie_along_the_edges_and_never_leave_the_screen() {
        assert_eq!(EDGES.map(|edge| edge.strip(SCREEN, 24)), [(100, -50, 1920, 24), (100, 1006, 1920, 24), (100, -50, 24, 1080), (1996, -50, 24, 1080)]);
        assert_eq!(EDGES.map(|edge| edge.strip((5, 6, 10, 8), 24)), [(5, 6, 10, 8); 4]);
    }

    fn screen(name: &str, area: (i32, i32, u32, u32)) -> Screen {
        Screen { name: Some(name.into()), area }
    }

    fn place(name: Option<&str>, area: Option<(i32, i32, u32, u32)>) -> Place {
        Place { name: name.map(str::to_owned), area }
    }

    #[test]
    fn a_place_is_found_by_name_then_by_where_it_is() {
        let (left, right) = (screen("DP-1", (0, 0, 1920, 1080)), screen("DP-2", (1920, 0, 2560, 1440)));
        let screens = [&left, &right];
        let found = |name, area| screens_of(&place(name, area), &screens);
        assert_eq!(found(Some("DP-2"), Some((0, 0, 1920, 1080))), [1], "a name counts for more than a position");
        assert_eq!(found(Some("7"), Some((1920, 0, 2560, 1440))), [1]);
        assert_eq!(found(None, Some((1920, 0, 2560, 1440))), [1]);
        assert_eq!(found(None, None), [0, 1], "one of them is in use");
        assert_eq!(found(Some("7"), Some((9, 9, 640, 480))), [0, 1]);
        assert_eq!(found(Some("DP-3"), None), [0; 0], "that screen is gone");
    }

    #[test]
    fn a_place_is_found_where_x11_programs_see_larger_screens() {
        let (left, right) = (screen("XWAYLAND0", (0, 0, 3840, 2160)), screen("XWAYLAND1", (3840, 0, 5120, 2880)));
        assert_eq!(screens_of(&place(Some("DP-2"), Some((1920, 0, 2560, 1440))), &[&left, &right]), [1]);
        assert_eq!(screens_of(&place(Some("DP-1"), Some((0, 0, 1920, 1080))), &[&left, &right]), [0]);
    }

    #[test]
    fn a_screen_named_twice_takes_the_brighter_level() {
        let only = screen("DP-1", (0, 0, 1920, 1080));
        assert_eq!(levels_of(&[(place(Some("DP-1"), None), 3), (place(None, None), 9)], &[&only]), [9]);
        assert_eq!(levels_of(&[], &[&only]), [0]);
    }

    #[test]
    fn each_place_fades_on_its_own_and_turns_back_from_where_it_is() {
        let (one, two) = (place(Some("1"), None), place(Some("2"), None));
        let mut shown = Vec::new();
        assert!(!advance(&mut shown, std::slice::from_ref(&one), FADE / 2));
        assert!(!advance(&mut shown, std::slice::from_ref(&two), FADE / 4));
        assert_eq!(shown, [(one.clone(), FADE / 4), (two.clone(), FADE / 4)]);
        assert!(advance(&mut shown, &[one.clone(), two.clone()], FADE));
        assert_eq!(shown, [(one, FADE), (two, FADE)]);
        assert!(advance(&mut shown, &[], FADE));
        assert!(shown.iter().all(|(_, lit)| lit.is_zero()));
    }

    /// Notes every level it is told to draw.
    struct Notes(Arc<Mutex<Vec<Vec<u8>>>>);

    impl Canvas for Notes {
        fn draw(&mut self, places: &[(Place, u8)]) -> Result<(), String> {
            self.0.lock().unwrap().push(places.iter().map(|(_, level)| *level).collect());
            Ok(())
        }

        #[cfg(target_os = "linux")]
        fn wait(&mut self, wake: &Wake, timeout: Option<Duration>) -> Result<(), String> {
            wake.wait_with(-1, timeout).map_err(|error| error.to_string())
        }

        #[cfg(windows)]
        fn wait(&mut self, wake: &Wake, timeout: Option<Duration>) -> Result<(), String> {
            self::windows::WindowsCanvas::default().wait(wake, timeout)
        }
    }

    #[test]
    fn it_draws_only_while_it_fades_and_ends_when_it_is_gone() {
        let drawn = Arc::new(Mutex::new(Vec::new()));
        let glow = Glow::default();
        let show = |places| {
            let drawn = drawn.clone();
            glow.show(places, move || Ok(Box::new(Notes(drawn.clone())) as Box<dyn Canvas>));
        };
        show(Vec::new());
        assert!(glow.0.state.lock().unwrap().wake.is_none(), "nothing to show takes no thread");
        for _ in 0..2 {
            drawn.lock().unwrap().clear();
            show(vec![place(Some("1"), None)]);
            let until = Instant::now() + Duration::from_secs(10);
            while drawn.lock().unwrap().last() != Some(&vec![LEVELS]) {
                assert!(Instant::now() < until, "{:?}", drawn.lock().unwrap());
                std::thread::sleep(Duration::from_millis(5));
            }
            // The last step can round to the same level.
            std::thread::sleep(FADE);
            let at_full = drawn.lock().unwrap().len();
            std::thread::sleep(FADE);
            assert_eq!(drawn.lock().unwrap().len(), at_full, "it was drawn while it stood still");
            show(Vec::new());
            glow.wait_gone(Duration::from_secs(10));
            assert!(glow.0.state.lock().unwrap().wake.is_none());
            let drawn = drawn.lock().unwrap();
            assert!(drawn[..at_full].is_sorted() && drawn[at_full..].is_sorted_by(|before, after| before >= after), "{drawn:?}");
            assert_eq!(drawn.last(), Some(&vec![0]));
        }
        assert_eq!(glow.problem(), None);
    }

    #[test]
    fn what_goes_wrong_is_kept_for_the_diagnostics_and_the_next_one_tries_again() {
        let glow = Glow::default();
        for reason in ["first", "second"] {
            glow.show(vec![place(None, None)], move || Err(reason.into()));
            glow.wait_gone(Duration::from_secs(10));
            assert_eq!(glow.problem().as_deref(), Some(reason));
        }
    }

    /// Shows it on every screen of the desktop this runs on, to look at: see SELFTEST.md.
    #[test]
    #[ignore = "shows the glow on this desktop for HARNESS_GLOW_SECONDS"]
    fn on_this_desktop() {
        let seconds = std::env::var("HARNESS_GLOW_SECONDS").ok().and_then(|seconds| seconds.parse().ok()).unwrap_or(5.0);
        let glow = Glow::default();
        #[cfg(target_os = "linux")]
        let open = || if std::env::var_os("WAYLAND_DISPLAY").is_some() { wayland::open() } else { x11::open(&std::env::var("DISPLAY").unwrap()) };
        #[cfg(windows)]
        let open = self::windows::open;
        glow.show(vec![place(None, None)], open);
        std::thread::sleep(Duration::from_secs_f64(seconds));
        glow.show(Vec::new(), open);
        glow.wait_gone(Duration::from_secs(5));
        assert_eq!(glow.problem(), None);
    }
}
