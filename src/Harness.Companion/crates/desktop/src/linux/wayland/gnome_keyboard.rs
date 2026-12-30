//! What GNOME's keyboard can type. Its portal looks for each keysym on the layout in use and drops one it does not find
//! without telling anybody, so the same search is made here first, over the same layout: Mutter's
//! `meta_virtual_input_device_native_notify_keyval`, as of Mutter 51.
use crate::DesktopError;
use crate::keys::{self, keysym_of_char};
use harness_companion_protocol::errors;
use std::collections::{HashMap, HashSet};
use std::ffi::CString;
use std::time::Duration;
use xkbcommon_dl as xkb;
use zbus::wire::OwnedVariant;

const NAMESPACE: &str = "org.gnome.desktop.input-sources";
const CALL_TIMEOUT: Duration = Duration::from_secs(2);
const SHIFT_L: u32 = 0xffe1;
const ISO_LEVEL3_SHIFT: u32 = 0xfe03;
/// What these type depends on Num Lock, and every one of them has a key elsewhere.
const KEYPAD: std::ops::RangeInclusive<u32> = 0xff80..=0xffbd;

/// The input sources that can be in use now, as GNOME names them: `xkb` with a layout such as `de+nodeadkeys`, or
/// `ibus` with an input method.
#[derive(Debug, PartialEq, Eq)]
struct Sources {
    active: Vec<(String, String)>,
    options: String,
    model: String,
}

impl Sources {
    fn from_settings(mut settings: HashMap<String, OwnedVariant>) -> Self {
        let mut list = |key: &str| -> Vec<(String, String)> { settings.remove(key).and_then(|value| value.try_into().ok()).unwrap_or_default() };
        let (all, recent) = (list("sources"), list("mru-sources"));
        let options: Vec<String> = settings.remove("xkb-options").and_then(|value| value.try_into().ok()).unwrap_or_default();
        Self {
            active: active_sources(all, &recent, settings.remove("per-window").is_some_and(|value| value.try_into().unwrap_or(false))),
            options: options.join(","),
            model: settings.remove("xkb-model").and_then(|value| value.try_into().ok()).unwrap_or_default(),
        }
    }
}

/// The sources one of which is in use. GNOME Shell keeps which one to itself, and writes its list of the sources used
/// last only when the person switches (`activateInputSource` in its `keyboard.js`). So the first of that list is the one
/// in use while the list still names the sources there are, and no window keeps its own; otherwise any of them may be.
fn active_sources(all: Vec<(String, String)>, recent: &[(String, String)], per_window: bool) -> Vec<(String, String)> {
    if all.is_empty() {
        // GNOME's own layout when nothing is configured.
        return vec![("xkb".into(), "us".into())];
    }
    let current = recent.len() == all.len() && all.iter().all(|source| recent.contains(source));
    if current && !per_window { recent[..1].to_vec() } else { all }
}

/// What Mutter can type on one layout.
#[derive(Default)]
struct Reach {
    /// The keysym that types each character. Not always the one Harness would name: a layout has `EuroSign` where the
    /// character alone suggests `U20AC`.
    characters: HashMap<char, u32>,
    keysyms: HashSet<u32>,
}

impl Reach {
    /// `None` when libxkbcommon does not know the layout.
    fn of(layout: &str, options: &str, model: &str) -> Option<Self> {
        let library = xkb::xkbcommon_option()?;
        let (layout, variant) = layout.split_once('+').unwrap_or((layout, ""));
        let text = |value: &str| CString::new(value).ok();
        let (rules, model, layout, variant, options) = (text("evdev")?, text(model)?, text(layout)?, text(variant)?, text(options)?);
        let names = xkb::xkb_rule_names { rules: rules.as_ptr(), model: model.as_ptr(), layout: layout.as_ptr(), variant: variant.as_ptr(), options: options.as_ptr() };
        // SAFETY: the names outlive the call that reads them, and each object is released once, after its last use.
        unsafe {
            let context = (library.xkb_context_new)(xkb::xkb_context_flags::XKB_CONTEXT_NO_FLAGS);
            if context.is_null() {
                return None;
            }
            let keymap = (library.xkb_keymap_new_from_names)(context, &names, xkb::xkb_keymap_compile_flags::XKB_KEYMAP_COMPILE_NO_FLAGS);
            let reach = (!keymap.is_null()).then(|| Self::of_keymap(library, keymap));
            (library.xkb_keymap_unref)(keymap);
            (library.xkb_context_unref)(context);
            reach
        }
    }

    /// # Safety
    /// `keymap` is a live keymap of `library`.
    unsafe fn of_keymap(library: &xkb::XkbCommon, keymap: *mut xkb::xkb_keymap) -> Self {
        // Mutter takes the first key that has a keysym, at whatever level, and never looks at the last key code.
        let mut found: Vec<(u32, u32, u32)> = Vec::new();
        let mut places: HashMap<u32, u32> = HashMap::new();
        // SAFETY: the keymap is live, and the keysym array belongs to it.
        unsafe {
            for code in (library.xkb_keymap_min_keycode)(keymap)..(library.xkb_keymap_max_keycode)(keymap) {
                for level in 0..(library.xkb_keymap_num_levels_for_key)(keymap, code, 0) {
                    let mut keysyms = std::ptr::null();
                    let count = (library.xkb_keymap_key_get_syms_by_level)(keymap, code, 0, level, &mut keysyms);
                    for index in 0..usize::try_from(count).unwrap_or(0) {
                        let keysym = *keysyms.add(index);
                        if let std::collections::hash_map::Entry::Vacant(place) = places.entry(keysym) {
                            place.insert(code);
                            found.push((keysym, code, level));
                        }
                    }
                }
            }
        }

        let mut reach = Self::default();
        for (keysym, code, level) in found {
            reach.keysyms.insert(keysym);
            // The modifier Mutter holds for the level, which it leaves out from the fourth level on.
            let modifier = match level {
                1 => places.get(&SHIFT_L),
                2 => places.get(&ISO_LEVEL3_SHIFT),
                _ => None,
            };
            // SAFETY: the keymap is live, and the state is released here.
            let (typed, character) = unsafe {
                let state = (library.xkb_state_new)(keymap);
                if let Some(modifier) = modifier {
                    (library.xkb_state_update_key)(state, *modifier, xkb::xkb_key_direction::XKB_KEY_DOWN);
                }
                let typed = (library.xkb_state_key_get_one_sym)(state, code);
                (library.xkb_state_unref)(state);
                (typed, char::from_u32((library.xkb_keysym_to_utf32)(keysym)))
            };
            if let Some(character) = character.filter(|character| typed == keysym && !character.is_control() && !KEYPAD.contains(&keysym)) {
                reach.characters.entry(character).or_insert(keysym);
            }
        }
        reach
    }
}

/// How the active sources take text.
enum Typing {
    Layouts(Vec<Reach>),
    /// Something between the keys and the program decides what arrives.
    InputMethod,
    UnknownLayout,
}

#[derive(Default)]
pub(super) struct GnomeKeyboard {
    connection: Option<zbus::Connection>,
    known: Option<(Sources, Typing)>,
}

impl GnomeKeyboard {
    /// Reads the settings anew, since the person can switch layouts at any time, and works a layout out only once.
    fn typing(&mut self) -> Option<&Typing> {
        let settings = zbus::block_on(self.read_settings()).ok()?;
        let sources = Sources::from_settings(settings);
        if self.known.as_ref().is_none_or(|(known, _)| *known != sources) {
            let typing = if sources.active.iter().any(|(kind, _)| kind != "xkb") {
                Typing::InputMethod
            } else {
                let reaches: Option<Vec<Reach>> = sources.active.iter().map(|(_, layout)| Reach::of(layout, &sources.options, &sources.model)).collect();
                reaches.map_or(Typing::UnknownLayout, Typing::Layouts)
            };
            self.known = Some((sources, typing));
        }
        self.known.as_ref().map(|(_, typing)| typing)
    }

    async fn read_settings(&mut self) -> zbus::Result<HashMap<String, OwnedVariant>> {
        let connection = match &self.connection {
            Some(connection) => connection,
            None => self.connection.insert(zbus::connection::Builder::session().method_timeout(CALL_TIMEOUT).build().await?),
        };
        let proxy = zbus::Proxy::new(connection, "org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop", "org.freedesktop.portal.Settings").await?;
        let mut all: HashMap<String, HashMap<String, OwnedVariant>> = proxy.call("ReadAll", &(vec![NAMESPACE],)).await?;
        all.remove(NAMESPACE).ok_or(zbus::Error::InterfaceNotFound)
    }

    /// The keysyms that type `text`, or why it has to be pasted.
    pub fn keysyms_for(&mut self, text: &str) -> Result<Vec<u32>, DesktopError> {
        let refused = |reason: String| DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: format!("{reason}, so nothing was typed; send this text with the paste method") };
        let layouts = match self.typing() {
            Some(Typing::Layouts(layouts)) => layouts,
            Some(Typing::InputMethod) => return Err(refused("the person's input method changes what is typed".into())),
            Some(Typing::UnknownLayout) | None => return Err(refused("the keyboard layout in use is not known".into())),
        };
        let missing = if layouts.len() == 1 { "the keyboard layout in use has no key for" } else { "not every keyboard layout set up here has a key for" };
        text.chars()
            .map(|character| {
                let usual = keysym_of_char(character).ok_or_else(|| keys::untypable(character))?;
                if character.is_control() {
                    return Ok(usual);
                }
                let mut found = layouts.iter().map(|layout| layout.characters.get(&character).copied());
                let first = found.next().flatten();
                first.filter(|_| found.all(|other| other == first)).ok_or_else(|| refused(format!("{missing} U+{:04X}", character as u32)))
            })
            .collect()
    }

    /// Whether the portal would find a key for `keysym`. Where the layout is not known it is left to try.
    pub fn has_key(&mut self, keysym: u32) -> bool {
        match self.typing() {
            Some(Typing::Layouts(layouts)) => layouts.iter().all(|layout| layout.keysyms.contains(&keysym)),
            _ => true,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_layout_types_what_its_keys_have_and_nothing_else() {
        let us = Reach::of("us", "", "").unwrap();
        for character in ' '..='~' {
            assert_eq!(us.characters.get(&character), Some(&u32::from(character)), "{character:?}");
        }
        assert!(!us.characters.contains_key(&'é') && !us.characters.contains_key(&'\t'));

        let german = Reach::of("de", "", "pc105").unwrap();
        assert_eq!(german.characters.get(&'€'), Some(&0x20ac), "by the keysym on the key, through the third level");
        for character in "äöüß@{}[]\\|~µ".chars() {
            assert!(german.characters.contains_key(&character), "{character:?}");
        }
        assert!(!german.characters.contains_key(&'Ø'), "on the fourth level, for which Mutter holds no modifier");

        let russian = Reach::of("ru", "", "").unwrap();
        assert!(russian.characters.contains_key(&'ж') && !russian.characters.contains_key(&'v'));
        assert!(!russian.keysyms.contains(&u32::from('v')), "so Ctrl+V goes by the key's place");
        assert!(russian.keysyms.contains(&0xff0d));
        assert!(Reach::of("de+nodeadkeys", "", "").unwrap().characters.contains_key(&'^'));
        assert!(!german.characters.contains_key(&'^'), "a dead key there");
        assert!(Reach::of("no-such-layout", "", "").is_none());
    }

    #[test]
    fn the_source_used_last_counts_only_while_it_can_be_trusted() {
        let sources = |layouts: &[&str]| -> Vec<(String, String)> { layouts.iter().map(|layout| ("xkb".to_owned(), (*layout).to_owned())).collect() };
        let active = |all: &[&str], recent: &[&str], per_window| active_sources(sources(all), &sources(recent), per_window);
        assert_eq!(active(&["us", "de"], &["de", "us"], false), sources(&["de"]));
        assert_eq!(active(&["de"], &["fr", "de"], false), sources(&["de"]), "the only one left");
        assert_eq!(active(&[], &[], false), sources(&["us"]));
        assert_eq!(active(&["us", "de"], &["fr", "de"], false), sources(&["us", "de"]), "the sources changed since the last switch");
        assert_eq!(active(&["de", "us"], &[], false), sources(&["de", "us"]), "never switched, though perhaps reordered");
        assert_eq!(active(&["us", "de"], &["us", "de"], true), sources(&["us", "de"]), "each window has its own");
    }
}
