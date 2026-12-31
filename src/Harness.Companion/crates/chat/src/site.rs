//! Where the window may go: inside Harness's own origin, and nowhere else. The engines hand over addresses they have already
//! parsed and normalized, so an address inside is one that starts with the origin and then a slash.

/// What to do with an address the page asks for.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Verdict {
    Inside,
    /// A web page or a mail address elsewhere: the person's own browser or mail program opens it.
    Outside,
    /// Any other scheme can start a program with a page's text, so nothing opens it.
    Refused,
}

/// Harness's address as registration checked it: `https://host` or `https://host:port`, in lower case.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Site {
    origin: String,
}

impl Site {
    pub fn new(origin: &str) -> Option<Self> {
        let host = origin.strip_prefix("https://")?;
        let plain = !host.is_empty() && host.bytes().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b".-:[]".contains(&b));
        // An engine leaves the default port out of every address it reports.
        let origin = origin.strip_suffix(":443").unwrap_or(origin);
        plain.then(|| Self { origin: origin.to_owned() })
    }

    pub fn origin(&self) -> &str {
        &self.origin
    }

    pub fn judge(&self, address: &str) -> Verdict {
        // The page's own data, as a download or a preview, carries the origin that made it.
        let page = address.strip_prefix("blob:").unwrap_or(address);
        if page.strip_prefix(&self.origin).is_some_and(|rest| rest.is_empty() || rest.starts_with(['/', '?', '#'])) || address == "about:blank" {
            return Verdict::Inside;
        }
        match address.split_once(':') {
            Some((scheme, _)) if ["https", "http", "mailto"].iter().any(|known| scheme.eq_ignore_ascii_case(known)) => Verdict::Outside,
            _ => Verdict::Refused,
        }
    }

    /// Chat, or one conversation in it, as a notification's link names it. It has no route, which the sign-in page would keep.
    pub fn address(&self, conversation: Option<&str>) -> String {
        match conversation {
            Some(id) => format!("{}/?conversation={id}", self.origin),
            None => format!("{}/", self.origin),
        }
    }

    /// Whether the signed-in app is at this address: only it has a route, and it drops the route when the session ends.
    pub fn is_app(&self, address: &str) -> bool {
        address.strip_prefix(&self.origin).and_then(|rest| rest.split_once('#')).is_some_and(|(_, route)| route.starts_with('/'))
    }

    /// The conversation the page shows. In this window it keeps it in its address.
    pub fn conversation(&self, address: &str) -> Option<String> {
        let (query, _) = address.strip_prefix(&self.origin)?.strip_prefix("/?")?.split_once('#').unwrap_or_default();
        let id = query.split('&').find_map(|pair| pair.strip_prefix("conversation="))?;
        is_conversation(id).then(|| id.to_owned())
    }
}

/// A conversation's ID and nothing else: it goes into an address and a script.
pub fn is_conversation(id: &str) -> bool {
    id.len() == 36 && id.bytes().enumerate().all(|(i, b)| if [8, 13, 18, 23].contains(&i) { b == b'-' } else { b.is_ascii_digit() || (b'a'..=b'f').contains(&b) })
}

/// Shows a conversation in the page that is already there, which keeps an unsent message. The page's own handler answers by
/// cancelling the event; a page that has none goes to the conversation's address instead.
pub fn show_script(site: &Site, id: &str) -> String {
    format!("if (dispatchEvent(new CustomEvent('harness-open-conversation', {{ cancelable: true, detail: '{id}' }}))) location.assign('{}')", site.address(Some(id)))
}

#[cfg(test)]
mod tests {
    use super::*;

    const ID: &str = "0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11";

    #[test]
    fn only_harness_itself_opens_inside() {
        let site = Site::new("https://harness.example.test").unwrap();
        for inside in ["https://harness.example.test/", "https://harness.example.test", "https://harness.example.test/?conversation=1#/chat", "blob:https://harness.example.test/1-2", "about:blank"] {
            assert_eq!(site.judge(inside), Verdict::Inside, "{inside}");
        }
        for outside in [
            "https://harness.example.test.evil.example/", "https://harness.example.test@evil.example/", "https://harness.example.test:8443/", "http://harness.example.test/", "https://example.org/a", "mailto:someone@example.org", "HTTPS://example.org/",
        ] {
            assert_eq!(site.judge(outside), Verdict::Outside, "{outside}");
        }
        for refused in ["file:///etc/passwd", "javascript:alert(1)", "data:text/html,x", "ms-settings:", "blob:https://example.org/1", "blob:null/1", "harness-companion:x", "", "about:config"] {
            assert_eq!(site.judge(refused), Verdict::Refused, "{refused}");
        }
        assert_eq!(Site::new("https://harness.example.test:8443").unwrap().judge("https://harness.example.test:8443/x"), Verdict::Inside);
        assert_eq!(Site::new("https://harness.example.test:443").unwrap().judge("https://harness.example.test/x"), Verdict::Inside);
        for bad in ["http://harness.example.test", "https://", "https://a/b", "https://a'b", "https://A.example", "harness.example.test"] {
            assert_eq!(Site::new(bad), None, "{bad}");
        }
    }

    #[test]
    fn the_address_says_which_conversation_is_shown_and_whether_someone_is_signed_in() {
        let site = Site::new("https://harness.example.test").unwrap();
        let shown = format!("{}#/chat", site.address(Some(ID)));
        assert_eq!(site.conversation(&shown).as_deref(), Some(ID));
        assert!(site.is_app(&shown) && site.is_app("https://harness.example.test/#/chat"));
        for other in [&site.address(None), &site.address(Some(ID)), "https://harness.example.test/", "https://harness.example.test/#workspace", "https://example.org/#/chat"] {
            assert!(!site.is_app(other), "{other}");
        }
        for none in ["https://harness.example.test/#/chat", "https://harness.example.test/?conversation=x#/chat", "https://example.org/?conversation=0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11#/chat"] {
            assert_eq!(site.conversation(none), None, "{none}");
        }
        assert!(!is_conversation("0B9D6C1E-3f52-4a77-9f6b-5a5f0c2f8b11") && !is_conversation("0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b1'"));
    }
}
