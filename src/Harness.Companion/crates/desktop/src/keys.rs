//! The one table of normalized key names. Each backend maps a name through its own column, so a new
//! platform adds a column instead of a second list. `keysym` is X11's, also used by the portal.

pub(crate) struct KeyDef {
    pub name: &'static str,
    pub keysym: u32,
    /// Windows virtual-key code.
    #[cfg_attr(not(windows), allow(dead_code))]
    pub vk: u16,
    /// Windows needs `KEYEVENTF_EXTENDEDKEY` for these.
    #[cfg_attr(not(windows), allow(dead_code))]
    pub extended: bool,
}

macro_rules! key_table {
    ($(($name:literal, $keysym:expr, $vk:expr $(, $extended:ident)?)),* $(,)?) => {
        pub(crate) const KEYS: &[KeyDef] = &[
            $(KeyDef { name: $name, keysym: $keysym, vk: $vk, extended: key_table!(@ext $($extended)?) }),*
        ];
        pub(crate) const NAMES: &[&str] = &[$($name),*];
    };
    (@ext) => { false };
    (@ext ext) => { true };
}

key_table! {
    ("A", 0x61, 0x41), ("B", 0x62, 0x42), ("C", 0x63, 0x43), ("D", 0x64, 0x44), ("E", 0x65, 0x45),
    ("F", 0x66, 0x46), ("G", 0x67, 0x47), ("H", 0x68, 0x48), ("I", 0x69, 0x49), ("J", 0x6a, 0x4a),
    ("K", 0x6b, 0x4b), ("L", 0x6c, 0x4c), ("M", 0x6d, 0x4d), ("N", 0x6e, 0x4e), ("O", 0x6f, 0x4f),
    ("P", 0x70, 0x50), ("Q", 0x71, 0x51), ("R", 0x72, 0x52), ("S", 0x73, 0x53), ("T", 0x74, 0x54),
    ("U", 0x75, 0x55), ("V", 0x76, 0x56), ("W", 0x77, 0x57), ("X", 0x78, 0x58), ("Y", 0x79, 0x59),
    ("Z", 0x7a, 0x5a),
    ("0", 0x30, 0x30), ("1", 0x31, 0x31), ("2", 0x32, 0x32), ("3", 0x33, 0x33), ("4", 0x34, 0x34),
    ("5", 0x35, 0x35), ("6", 0x36, 0x36), ("7", 0x37, 0x37), ("8", 0x38, 0x38), ("9", 0x39, 0x39),
    ("F1", 0xffbe, 0x70), ("F2", 0xffbf, 0x71), ("F3", 0xffc0, 0x72), ("F4", 0xffc1, 0x73),
    ("F5", 0xffc2, 0x74), ("F6", 0xffc3, 0x75), ("F7", 0xffc4, 0x76), ("F8", 0xffc5, 0x77),
    ("F9", 0xffc6, 0x78), ("F10", 0xffc7, 0x79), ("F11", 0xffc8, 0x7a), ("F12", 0xffc9, 0x7b),
    ("ENTER", 0xff0d, 0x0d), ("TAB", 0xff09, 0x09), ("ESCAPE", 0xff1b, 0x1b),
    ("BACKSPACE", 0xff08, 0x08), ("SPACE", 0x20, 0x20),
    ("DELETE", 0xffff, 0x2e, ext), ("INSERT", 0xff63, 0x2d, ext),
    ("HOME", 0xff50, 0x24, ext), ("END", 0xff57, 0x23, ext),
    ("PAGE_UP", 0xff55, 0x21, ext), ("PAGE_DOWN", 0xff56, 0x22, ext),
    ("LEFT", 0xff51, 0x25, ext), ("UP", 0xff52, 0x26, ext), ("RIGHT", 0xff53, 0x27, ext), ("DOWN", 0xff54, 0x28, ext),
    ("SHIFT", 0xffe1, 0xa0), ("RIGHT_SHIFT", 0xffe2, 0xa1),
    ("CTRL", 0xffe3, 0xa2), ("RIGHT_CTRL", 0xffe4, 0xa3, ext),
    ("ALT", 0xffe9, 0xa4), ("RIGHT_ALT", 0xffea, 0xa5, ext),
    ("SUPER", 0xffeb, 0x5b, ext), ("RIGHT_SUPER", 0xffec, 0x5c, ext),
    ("MENU", 0xff67, 0x5d, ext), ("CAPS_LOCK", 0xffe5, 0x14), ("NUM_LOCK", 0xff7f, 0x90, ext),
    ("SCROLL_LOCK", 0xff14, 0x91), ("PRINT_SCREEN", 0xff61, 0x2c, ext), ("PAUSE", 0xff13, 0x13),
    ("MINUS", 0x2d, 0xbd), ("EQUAL", 0x3d, 0xbb), ("LEFT_BRACKET", 0x5b, 0xdb), ("RIGHT_BRACKET", 0x5d, 0xdd),
    ("BACKSLASH", 0x5c, 0xdc), ("SEMICOLON", 0x3b, 0xba), ("QUOTE", 0x27, 0xde), ("BACKQUOTE", 0x60, 0xc0),
    ("COMMA", 0x2c, 0xbc), ("PERIOD", 0x2e, 0xbe), ("SLASH", 0x2f, 0xbf),
}

pub(crate) fn lookup(name: &str) -> Result<&'static KeyDef, crate::DesktopError> {
    KEYS.iter().find(|key| key.name == name).ok_or_else(|| crate::DesktopError::Failed {
        code: harness_companion_protocol::errors::CAPABILITY_MISSING,
        message: format!("key {name:?} is not supported here"),
    })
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
