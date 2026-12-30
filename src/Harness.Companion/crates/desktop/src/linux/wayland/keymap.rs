//! The keymap of the companion's own virtual keyboard: a US keyboard whose third and fourth levels hold the other
//! characters of the text being typed, as AltGr gives them on many European keyboards. They sit on real keys because
//! browsers ignore a key code that is no key of a keyboard.
use crate::keys::{KEYS, keysym_of_char};
use std::fmt::Write as _;
use std::time::{Duration, Instant};

/// The characters of the US keys that print one, each followed by its Shift character.
const PRINTING: &str = "`~1!2@3#4$5%6^7&8*9(0)-_=+qQwWeErRtTyYuUiIoOpP[{]}aAsSdDfFgGhHjJkKlL;:'\"\\|zZxXcCvVbBnNmM,<.>/?";
/// How long a character keeps its place after its last use. An application under XWayland asks for the keymap only after
/// it hears of a change, and would read a key typed just before with what replaced it.
const PLACE_KEPT: Duration = Duration::from_millis(200);

/// Bits of the `modifiers` request: the core modifiers in XKB's fixed order.
pub(super) const SHIFT: u32 = 1;
pub(super) const LOCK: u32 = 1 << 1;
const CONTROL: u32 = 1 << 2;
const ALT: u32 = 1 << 3;
pub(super) const NUM_LOCK: u32 = 1 << 4;
const SUPER: u32 = 1 << 6;
const LEVEL3: u32 = 1 << 7;
const MODIFIER_KEYS: [(&str, u32); 10] = [
    ("SHIFT", SHIFT),
    ("RIGHT_SHIFT", SHIFT),
    ("CAPS_LOCK", LOCK),
    ("CTRL", CONTROL),
    ("RIGHT_CTRL", CONTROL),
    ("ALT", ALT),
    ("RIGHT_ALT", ALT),
    ("NUM_LOCK", NUM_LOCK),
    ("SUPER", SUPER),
    ("RIGHT_SUPER", SUPER),
];

/// The key that types a character, and the modifiers that have to be down.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct Stroke {
    pub code: u32,
    pub modifiers: u32,
}

#[derive(Debug, PartialEq, Eq)]
pub(super) enum Placed {
    /// Every character has a key.
    Ready,
    /// The same, with a keymap the compositor does not have yet.
    Changed,
    /// Every place is taken and one was used too recently to be given away.
    Wait(Duration),
}

#[derive(Clone, Copy, Default)]
struct Place {
    character: Option<char>,
    used: Option<Instant>,
}

pub(super) struct Keymap {
    /// The third and fourth level of each printing key, in the order of `PRINTING`.
    places: Vec<Place>,
}

fn code_of(name: &str) -> u32 {
    crate::keys::lookup(name).expect("a name of the key table").evdev
}

/// The key code of a US key by its character without Shift.
fn us_code(character: char) -> Option<u32> {
    KEYS.iter().find(|key| key.keysym == u32::from(character)).map(|key| key.evdev)
}

/// The modifier a key holds while it is down, or switches for the locks.
pub(super) fn modifier_of(code: u32) -> u32 {
    MODIFIER_KEYS.iter().find(|(name, _)| code_of(name) == code).map_or(0, |(_, modifier)| *modifier)
}

impl Keymap {
    pub fn new() -> Self {
        Self { places: vec![Place::default(); PRINTING.chars().count()] }
    }

    /// The US key of a character, for the ones that need no place.
    fn us_stroke(character: char) -> Option<Stroke> {
        let plain = |name| Some(Stroke { code: code_of(name), modifiers: 0 });
        match character {
            '\n' | '\r' => plain("ENTER"),
            '\t' => plain("TAB"),
            ' ' => plain("SPACE"),
            character => {
                let index = PRINTING.chars().position(|printing| printing == character)?;
                Some(Stroke { code: us_code(PRINTING.chars().nth(index & !1)?)?, modifiers: if index % 2 == 1 { SHIFT } else { 0 } })
            }
        }
    }

    /// Gives every character of `text` a key, taking the place unused for longest. `text` has at most as many
    /// different characters as there are places; one with no keysym at all is left for `stroke` to refuse.
    pub fn place(&mut self, text: &[char], now: Instant) -> Placed {
        let mut placed = Placed::Ready;
        for &character in text {
            if Self::us_stroke(character).is_some() || keysym_of_char(character).is_none() || self.places.iter().any(|place| place.character == Some(character)) {
                continue;
            }
            let free = self.places.iter_mut().filter(|place| place.character.is_none_or(|kept| !text.contains(&kept))).min_by_key(|place| place.used);
            let Some(free) = free else { break };
            if let Some(remaining) = free.used.and_then(|used| PLACE_KEPT.checked_sub(now.saturating_duration_since(used)))
                && !remaining.is_zero()
            {
                return Placed::Wait(remaining);
            }
            *free = Place { character: Some(character), used: None };
            placed = Placed::Changed;
        }
        placed
    }

    /// How to type a character that is in the keymap.
    pub fn stroke(&mut self, character: char, now: Instant) -> Option<Stroke> {
        if let Some(stroke) = Self::us_stroke(character) {
            return Some(stroke);
        }
        let index = self.places.iter().position(|place| place.character == Some(character))?;
        self.places[index].used = Some(now);
        Some(Stroke { code: us_code(PRINTING.chars().nth(index & !1)?)?, modifiers: LEVEL3 | if index % 2 == 1 { SHIFT } else { 0 } })
    }

    /// In XKB's text format, whose key codes are the kernel's plus eight.
    pub fn text(&self) -> String {
        let (mut codes, mut symbols) = (String::new(), String::new());
        let printing: Vec<char> = PRINTING.chars().collect();
        let symbol = |place: &Place| place.character.and_then(keysym_of_char).map_or_else(|| "NoSymbol".to_owned(), |keysym| format!("{keysym:#x}"));
        for key in KEYS {
            let code = key.evdev;
            let _ = writeln!(codes, "<K{code}> = {};", code + 8);
            let index = printing.iter().position(|character| u32::from(*character) == key.keysym);
            let _ = match index {
                Some(index) => {
                    let kind = if printing[index].is_ascii_alphabetic() { "FOUR_LEVEL_SEMIALPHABETIC" } else { "FOUR_LEVEL" };
                    let (shifted, third, fourth) = (u32::from(printing[index + 1]), symbol(&self.places[index]), symbol(&self.places[index + 1]));
                    writeln!(symbols, "key <K{code}> {{ type = \"{kind}\", [ {:#x}, {shifted:#x}, {third}, {fourth} ] }};", key.keysym)
                }
                None => writeln!(symbols, "key <K{code}> {{ [ {:#x} ] }};", key.keysym),
            };
        }
        for (modifier, name) in [(SHIFT, "Shift"), (LOCK, "Lock"), (CONTROL, "Control"), (ALT, "Mod1"), (NUM_LOCK, "Mod2"), (SUPER, "Mod4")] {
            let keys: Vec<String> = MODIFIER_KEYS.iter().filter(|(_, bit)| *bit == modifier).map(|(name, _)| format!("<K{}>", code_of(name))).collect();
            let _ = writeln!(symbols, "modifier_map {name} {{ {} }};", keys.join(", "));
        }
        // The standard place of the key behind the third level, which gives that level its modifier.
        format!(
            "xkb_keymap {{\n\
             xkb_keycodes \"harness\" {{\nminimum = 8;\nmaximum = 255;\n{codes}<LVL3> = 92;\n}};\n\
             xkb_types \"complete\" {{ include \"complete\" }};\n\
             xkb_compatibility \"complete\" {{ include \"complete\" }};\n\
             xkb_symbols \"harness\" {{\n{symbols}key <LVL3> {{ [ ISO_Level3_Shift ] }};\nmodifier_map Mod5 {{ <LVL3> }};\n}};\n\
             }};\n"
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::CString;
    use xkbcommon_dl as xkb;

    /// What libxkbcommon, which every compositor uses, makes of the keymap.
    struct Compiled(*mut xkb::xkb_context, *mut xkb::xkb_keymap);

    impl Compiled {
        fn new(keymap: &Keymap) -> Self {
            let library = xkb::xkbcommon_handle();
            let text = CString::new(keymap.text()).unwrap();
            // SAFETY: the text outlives the call, and both objects are released in `drop`.
            unsafe {
                let context = (library.xkb_context_new)(xkb::xkb_context_flags::XKB_CONTEXT_NO_FLAGS);
                let map = (library.xkb_keymap_new_from_string)(context, text.as_ptr(), xkb::xkb_keymap_format::XKB_KEYMAP_FORMAT_TEXT_V1, xkb::xkb_keymap_compile_flags::XKB_KEYMAP_COMPILE_NO_FLAGS);
                assert!(!map.is_null(), "libxkbcommon refused the keymap");
                Self(context, map)
            }
        }

        fn keysym(&self, code: u32, modifiers: u32) -> u32 {
            let library = xkb::xkbcommon_handle();
            // SAFETY: the keymap is alive, and the state is released here.
            unsafe {
                let state = (library.xkb_state_new)(self.1);
                (library.xkb_state_update_mask)(state, modifiers, 0, 0, 0, 0, 0);
                let keysym = (library.xkb_state_key_get_one_sym)(state, code + 8);
                (library.xkb_state_unref)(state);
                keysym
            }
        }
    }

    impl Drop for Compiled {
        fn drop(&mut self) {
            let library = xkb::xkbcommon_handle();
            // SAFETY: made in `new` and released once.
            unsafe {
                (library.xkb_keymap_unref)(self.1);
                (library.xkb_context_unref)(self.0);
            }
        }
    }

    #[test]
    fn every_key_and_character_means_what_it_should_to_xkb() {
        let mut keymap = Keymap::new();
        let text: Vec<char> = (' '..='~').chain("\n\té€łя漢😀".chars()).collect();
        assert_eq!(keymap.place(&text, Instant::now()), Placed::Changed);
        assert_eq!(keymap.place(&text, Instant::now()), Placed::Ready);
        let compiled = Compiled::new(&keymap);
        for &character in &text {
            let stroke = keymap.stroke(character, Instant::now()).unwrap();
            assert_eq!(compiled.keysym(stroke.code, stroke.modifiers), keysym_of_char(character).unwrap(), "{character:?}");
        }
        for key in KEYS {
            assert_eq!(compiled.keysym(key.evdev, 0), key.keysym, "{}", key.name);
        }
        assert_eq!(compiled.keysym(code_of("A"), LOCK), u32::from('A'), "Caps Lock");
        assert_eq!(keymap.stroke('ñ', Instant::now()), None);
    }

    #[test]
    fn a_place_is_given_away_only_after_programs_had_time_to_read_it() {
        let mut keymap = Keymap::new();
        let start = Instant::now();
        let first: Vec<char> = ('一'..).take(keymap.places.len()).collect();
        assert_eq!(keymap.place(&first, start), Placed::Changed);
        for &character in &first {
            keymap.stroke(character, start).unwrap();
        }
        assert_eq!(keymap.place(&['é'], start + Duration::from_millis(150)), Placed::Wait(Duration::from_millis(50)));
        assert_eq!(keymap.place(&['é'], start + PLACE_KEPT), Placed::Changed);
        assert_eq!(keymap.stroke(first[0], start), None, "the oldest gave way");
        assert!(keymap.stroke(first[1], start).is_some());
        assert_eq!(keymap.place(&['\u{7}'], start), Placed::Ready, "a character with no keysym takes no place");
    }
}
