//! The one table of normalized key names. Each backend maps a name through its own column, so a new
//! platform adds a column instead of a second list. `keysym` is X11's, also used by the portal.
//! `evdev` is the kernel's code of the key at that place on a US keyboard, which Wayland takes.

pub(crate) struct KeyDef {
    pub name: &'static str,
    pub keysym: u32,
    #[cfg_attr(not(target_os = "linux"), allow(dead_code))]
    pub evdev: u32,
    /// Windows virtual-key code.
    #[cfg_attr(not(windows), allow(dead_code))]
    pub vk: u16,
    /// Windows needs `KEYEVENTF_EXTENDEDKEY` for these.
    #[cfg_attr(not(windows), allow(dead_code))]
    pub extended: bool,
}

macro_rules! key_table {
    ($(($name:literal, $keysym:expr, $evdev:expr, $vk:expr $(, $extended:ident)?)),* $(,)?) => {
        pub(crate) const KEYS: &[KeyDef] = &[
            $(KeyDef { name: $name, keysym: $keysym, evdev: $evdev, vk: $vk, extended: key_table!(@ext $($extended)?) }),*
        ];
        pub(crate) const NAMES: &[&str] = &[$($name),*];
    };
    (@ext) => { false };
    (@ext ext) => { true };
}

key_table! {
    ("A", 0x61, 30, 0x41), ("B", 0x62, 48, 0x42), ("C", 0x63, 46, 0x43), ("D", 0x64, 32, 0x44), ("E", 0x65, 18, 0x45),
    ("F", 0x66, 33, 0x46), ("G", 0x67, 34, 0x47), ("H", 0x68, 35, 0x48), ("I", 0x69, 23, 0x49), ("J", 0x6a, 36, 0x4a),
    ("K", 0x6b, 37, 0x4b), ("L", 0x6c, 38, 0x4c), ("M", 0x6d, 50, 0x4d), ("N", 0x6e, 49, 0x4e), ("O", 0x6f, 24, 0x4f),
    ("P", 0x70, 25, 0x50), ("Q", 0x71, 16, 0x51), ("R", 0x72, 19, 0x52), ("S", 0x73, 31, 0x53), ("T", 0x74, 20, 0x54),
    ("U", 0x75, 22, 0x55), ("V", 0x76, 47, 0x56), ("W", 0x77, 17, 0x57), ("X", 0x78, 45, 0x58), ("Y", 0x79, 21, 0x59),
    ("Z", 0x7a, 44, 0x5a), ("0", 0x30, 11, 0x30), ("1", 0x31, 2, 0x31), ("2", 0x32, 3, 0x32), ("3", 0x33, 4, 0x33),
    ("4", 0x34, 5, 0x34), ("5", 0x35, 6, 0x35), ("6", 0x36, 7, 0x36), ("7", 0x37, 8, 0x37), ("8", 0x38, 9, 0x38),
    ("9", 0x39, 10, 0x39), ("F1", 0xffbe, 59, 0x70), ("F2", 0xffbf, 60, 0x71), ("F3", 0xffc0, 61, 0x72),
    ("F4", 0xffc1, 62, 0x73), ("F5", 0xffc2, 63, 0x74), ("F6", 0xffc3, 64, 0x75), ("F7", 0xffc4, 65, 0x76),
    ("F8", 0xffc5, 66, 0x77), ("F9", 0xffc6, 67, 0x78), ("F10", 0xffc7, 68, 0x79), ("F11", 0xffc8, 87, 0x7a),
    ("F12", 0xffc9, 88, 0x7b), ("ENTER", 0xff0d, 28, 0x0d), ("TAB", 0xff09, 15, 0x09), ("ESCAPE", 0xff1b, 1, 0x1b),
    ("BACKSPACE", 0xff08, 14, 0x08), ("SPACE", 0x20, 57, 0x20), ("DELETE", 0xffff, 111, 0x2e, ext),
    ("INSERT", 0xff63, 110, 0x2d, ext), ("HOME", 0xff50, 102, 0x24, ext), ("END", 0xff57, 107, 0x23, ext),
    ("PAGE_UP", 0xff55, 104, 0x21, ext), ("PAGE_DOWN", 0xff56, 109, 0x22, ext), ("LEFT", 0xff51, 105, 0x25, ext),
    ("UP", 0xff52, 103, 0x26, ext), ("RIGHT", 0xff53, 106, 0x27, ext), ("DOWN", 0xff54, 108, 0x28, ext),
    ("SHIFT", 0xffe1, 42, 0xa0), ("RIGHT_SHIFT", 0xffe2, 54, 0xa1), ("CTRL", 0xffe3, 29, 0xa2),
    ("RIGHT_CTRL", 0xffe4, 97, 0xa3, ext), ("ALT", 0xffe9, 56, 0xa4), ("RIGHT_ALT", 0xffea, 100, 0xa5, ext),
    ("SUPER", 0xffeb, 125, 0x5b, ext), ("RIGHT_SUPER", 0xffec, 126, 0x5c, ext), ("MENU", 0xff67, 127, 0x5d, ext),
    ("CAPS_LOCK", 0xffe5, 58, 0x14), ("NUM_LOCK", 0xff7f, 69, 0x90, ext), ("SCROLL_LOCK", 0xff14, 70, 0x91),
    ("PRINT_SCREEN", 0xff61, 99, 0x2c, ext), ("PAUSE", 0xff13, 119, 0x13), ("MINUS", 0x2d, 12, 0xbd),
    ("EQUAL", 0x3d, 13, 0xbb), ("LEFT_BRACKET", 0x5b, 26, 0xdb), ("RIGHT_BRACKET", 0x5d, 27, 0xdd),
    ("BACKSLASH", 0x5c, 43, 0xdc), ("SEMICOLON", 0x3b, 39, 0xba), ("QUOTE", 0x27, 40, 0xde), ("BACKQUOTE", 0x60, 41, 0xc0),
    ("COMMA", 0x2c, 51, 0xbc), ("PERIOD", 0x2e, 52, 0xbe), ("SLASH", 0x2f, 53, 0xbf),
}

pub(crate) fn lookup(name: &str) -> Result<&'static KeyDef, crate::DesktopError> {
    KEYS.iter().find(|key| key.name == name).ok_or_else(|| crate::DesktopError::Failed {
        code: harness_companion_protocol::errors::CAPABILITY_MISSING,
        message: format!("key {name:?} is not supported here"),
    })
}

#[cfg(target_os = "linux")]
pub(crate) fn untypable(character: char) -> crate::DesktopError {
    crate::DesktopError::Failed { code: harness_companion_protocol::errors::CAPABILITY_MISSING, message: format!("character U+{:04X} cannot be typed; it has no key", character as u32) }
}

/// The X11 keysym of a character: Latin-1 maps to itself, the rest to the Unicode range. Line breaks
/// and tabs mean their keys. `None` for control characters, which have no literal key.
#[cfg_attr(not(target_os = "linux"), allow(dead_code))]
pub(crate) fn keysym_of_char(character: char) -> Option<u32> {
    match character {
        '\n' | '\r' => Some(0xff0d),
        '\t' => Some(0xff09),
        character if character.is_control() => None,
        ' '..='~' | '\u{a0}'..='\u{ff}' => Some(character as u32),
        character => Some(0x0100_0000 + character as u32),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_are_unique_and_keysyms_map_back() {
        for (index, name) in NAMES.iter().enumerate() {
            assert!(!NAMES[..index].contains(name), "{name} is listed twice");
            assert_eq!(lookup(name).unwrap().name, *name);
        }
        assert!(lookup("enter").is_err());
        assert_eq!(keysym_of_char('a'), Some(0x61));
        assert_eq!(keysym_of_char('é'), Some(0xe9));
        assert_eq!(keysym_of_char('€'), Some(0x0100_20ac));
        assert_eq!(keysym_of_char('😀'), Some(0x0101_f600));
        assert_eq!(keysym_of_char('\n'), Some(0xff0d));
        assert_eq!(keysym_of_char('\u{7}'), None);
    }
}
