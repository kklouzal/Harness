//! The wizard's pages and pacing, drawn headless by egui itself and clicked as a person would.
use super::*;

fn intro(repair: bool) -> SetupIntro {
    SetupIntro {
        harness_url: "https://harness.example.test".into(),
        computer_name: "workstation-7".into(),
        repair,
        replace: None,
        permission_note: "Windows may ask for your permission for that one step.".into(),
        tray_note: "Look for the Harness icon in your system tray.".into(),
        steps: vec!["First".into(), "Second".into(), "Third".into()],
    }
}

fn input(events: Vec<egui::Event>) -> egui::RawInput {
    egui::RawInput { screen_rect: Some(egui::Rect::from_min_size(egui::Pos2::ZERO, egui::vec2(SIZE[0], SIZE[1]))), max_texture_side: Some(2048), events, ..Default::default() }
}

fn collect_text(shape: &egui::Shape, into: &mut String) {
    match shape {
        egui::Shape::Text(text) => {
            into.push_str(text.galley.text());
            into.push('\n');
        }
        egui::Shape::Vec(shapes) => shapes.iter().for_each(|shape| collect_text(shape, into)),
        _ => {}
    }
}

struct Rig {
    context: egui::Context,
    wizard: Wizard,
}

impl Rig {
    fn new(wizard: Wizard) -> Self {
        Self { context: egui::Context::default(), wizard }
    }

    fn pass(&mut self, events: Vec<egui::Event>) -> (Action, String) {
        let mut action = Action::None;
        let wizard = &mut self.wizard;
        let mut output = self.context.run_ui(input(events), |ui| {
            let drawn = wizard.draw(ui, None);
            if drawn != Action::None {
                action = drawn;
            }
        });
        output.textures_delta.clear();
        let mut text = String::new();
        for shape in output.shapes {
            collect_text(&shape.shape, &mut text);
        }
        (action, text)
    }

    /// All the text the current page shows, after its layout settles.
    fn text(&mut self) -> String {
        self.pass(vec![]);
        self.pass(vec![]).1
    }

    /// Presses the button with this label, by where it is on screen.
    fn click(&mut self, label: &str) -> Action {
        self.pass(vec![]);
        self.pass(vec![]);
        let position = self.button_at(label);
        self.pass(vec![egui::Event::PointerMoved(position)]);
        let press = |pressed| egui::Event::PointerButton { pos: position, button: egui::PointerButton::Primary, pressed, modifiers: egui::Modifiers::NONE };
        let (first, _) = self.pass(vec![press(true)]);
        let (second, _) = self.pass(vec![press(false)]);
        let (third, _) = self.pass(vec![]);
        [first, second, third].into_iter().find(|action| *action != Action::None).unwrap_or(Action::None)
    }

    fn button_at(&mut self, label: &str) -> egui::Pos2 {
        let wizard = &mut self.wizard;
        let mut output = self.context.run_ui(input(vec![]), |ui| {
            wizard.draw(ui, None);
        });
        output.textures_delta.clear();
        for shape in &output.shapes {
            if let Some(position) = find_text(&shape.shape, label) {
                return position;
            }
        }
        panic!("no {label} on this page");
    }
}

fn find_text(shape: &egui::Shape, label: &str) -> Option<egui::Pos2> {
    match shape {
        egui::Shape::Text(text) if text.galley.text() == label => Some(text.pos + text.galley.rect.center().to_vec2()),
        egui::Shape::Vec(shapes) => shapes.iter().find_map(|shape| find_text(shape, label)),
        _ => None,
    }
}

#[test]
fn the_welcome_page_says_where_this_connects_and_what_it_allows() {
    let mut rig = Rig::new(Wizard::new(intro(false)));
    let text = rig.text();
    assert!(text.contains("Welcome to Harness Companion"), "{text}");
    assert!(text.contains("https://harness.example.test"), "{text}");
    assert!(text.contains("workstation-7"), "{text}");
    // Friendly is not the same as silent: the grant and the elevation are both said before anything happens.
    assert!(text.contains("run commands, change files, and see and control the desktop"), "{text}");
    assert!(text.contains("Windows may ask for your permission"), "{text}");
    assert!(text.contains("for everyone on this computer"), "{text}");
    assert!(text.contains("can vouch for any website"), "{text}");
    assert!(rig.wizard.can_close());
    assert_eq!(rig.wizard.outcome(), SetupOutcome::Cancelled);
}

#[test]
fn exit_leaves_and_next_begins() {
    let mut rig = Rig::new(Wizard::new(intro(false)));
    assert_eq!(rig.click("Exit"), Action::Close);
    let mut rig = Rig::new(Wizard::new(intro(false)));
    assert_eq!(rig.click("Next"), Action::Begin);
    let mut rig = Rig::new(Wizard::new(intro(true)));
    assert!(rig.text().contains("Repair Harness Companion"));
    assert_eq!(rig.click("Repair"), Action::Begin);
}

fn replacing() -> SetupIntro {
    SetupIntro { replace: Some("This computer is registered with another Harness. Nothing changes unless you choose to replace that registration.".into()), ..intro(false) }
}

/// Opening a setup file passes no option, so a replacement is a choice on the page: never preselected, never the
/// Enter key's until it is made, and Exit still leaves with nothing changed (spec 7.3: an explicit install action).
#[test]
fn a_replacement_waits_for_the_explicit_choice() {
    let enter = || vec![egui::Event::Key { key: egui::Key::Enter, physical_key: None, pressed: true, repeat: false, modifiers: egui::Modifiers::NONE }];
    let mut rig = Rig::new(Wizard::new(replacing()));
    let text = rig.text();
    assert!(text.contains("Replace this computer's registration?"), "{text}");
    assert!(text.contains("registered with another Harness"), "{text}");
    assert!(text.contains("https://harness.example.test"), "{text}");
    assert!(text.contains("a setup file you just downloaded yourself"), "{text}");
    assert!(!text.contains("Next"), "{text}");
    assert_eq!(rig.click("Replace"), Action::None, "not chosen yet");
    assert_eq!(rig.pass(enter()).0, Action::None, "Enter does not choose it either");
    assert_eq!(rig.wizard.page, Page::Welcome);
    rig.click("Replace this computer's registration with the Harness below");
    assert!(rig.wizard.replace_chosen);
    assert_eq!(rig.click("Replace"), Action::Begin);
    assert_eq!(rig.pass(enter()).0, Action::Begin);

    let mut rig = Rig::new(Wizard::new(replacing()));
    assert_eq!(rig.click("Exit"), Action::Close);
    assert_eq!(rig.wizard.outcome(), SetupOutcome::Cancelled);
}

#[test]
fn enter_presses_the_main_button_except_while_working() {
    let enter = || vec![egui::Event::Key { key: egui::Key::Enter, physical_key: None, pressed: true, repeat: false, modifiers: egui::Modifiers::NONE }];
    let mut rig = Rig::new(Wizard::new(intro(false)));
    assert_eq!(rig.pass(enter()).0, Action::Begin);
    let (sender, receiver) = channel();
    let mut wizard = Wizard::new(intro(false));
    wizard.begin(receiver);
    let mut rig = Rig::new(wizard);
    assert_eq!(rig.pass(enter()).0, Action::None);
    sender.send(SetupEvent::Finished(SetupSummary::default())).unwrap();
    rig.wizard.poll(Instant::now());
    assert_eq!(rig.pass(enter()).0, Action::Close);
}

#[test]
fn each_step_stays_on_screen_for_its_minimum_even_when_the_work_is_instant() {
    let (sender, receiver) = channel();
    let mut wizard = Wizard::new(intro(false));
    wizard.begin(receiver);
    for step in 0..3 {
        sender.send(SetupEvent::Step(step)).unwrap();
    }
    sender.send(SetupEvent::Finished(SetupSummary::default())).unwrap();
    let start = Instant::now();
    wizard.poll(start);
    assert_eq!(wizard.step, 0);
    wizard.poll(start + MINIMUM_STEP / 2);
    assert_eq!(wizard.step, 0, "too soon");
    wizard.poll(start + MINIMUM_STEP);
    assert_eq!(wizard.step, 1);
    wizard.poll(start + MINIMUM_STEP * 2);
    assert_eq!(wizard.step, 2);
    assert!(!wizard.can_close(), "nothing to close while it works");
    assert_eq!(wizard.page, Page::Installing);
    wizard.poll(start + MINIMUM_STEP * 3);
    assert!(matches!(wizard.page, Page::Finished(_)));
    assert!(wizard.can_close());
    assert_eq!(wizard.outcome(), SetupOutcome::Finished);
}

#[test]
fn a_slow_step_takes_as_long_as_it_takes() {
    let (sender, receiver) = channel();
    let mut wizard = Wizard::new(intro(false));
    wizard.begin(receiver);
    sender.send(SetupEvent::Step(1)).unwrap();
    let start = Instant::now();
    wizard.poll(start);
    wizard.poll(start + MINIMUM_STEP * 50);
    assert_eq!(wizard.step, 1);
    assert_eq!(wizard.page, Page::Installing, "a permission prompt can wait as long as the person does");
}

#[test]
fn the_finish_page_says_what_to_do_next() {
    let (sender, receiver) = channel();
    let mut wizard = Wizard::new(intro(false));
    wizard.begin(receiver);
    sender.send(SetupEvent::Finished(SetupSummary { notes: vec!["Restart your browsers.".into()], attention: None })).unwrap();
    wizard.poll(Instant::now());
    let mut rig = Rig::new(wizard);
    let text = rig.text();
    assert!(text.contains("Congratulations!"), "{text}");
    assert!(text.contains("Devices page"), "{text}");
    assert!(text.contains("system tray"), "{text}");
    assert!(text.contains("Restart your browsers."), "{text}");
    assert_eq!(rig.click("Finish"), Action::Close);
}

/// Text is drawn even when a panel has squeezed it out of view, so this checks where things land.
#[test]
fn every_page_keeps_its_content_at_the_top_and_its_buttons_at_the_bottom() {
    let finished = || {
        let (sender, receiver) = channel();
        let mut wizard = Wizard::new(intro(false));
        wizard.begin(receiver);
        sender.send(SetupEvent::Finished(SetupSummary { notes: vec!["Restart your browsers.".into()], attention: None })).unwrap();
        wizard.poll(Instant::now());
        wizard
    };
    for (wizard, heading, button) in [(Wizard::new(intro(false)), "Welcome to Harness Companion", "Next"), (finished(), "Congratulations!", "Finish")] {
        let mut rig = Rig::new(wizard);
        // Many passes, because a panel that grows does so a little on each.
        for _ in 0..20 {
            rig.pass(vec![]);
        }
        let top = rig.button_at(heading);
        let bottom = rig.button_at(button);
        assert!(top.y < 80.0, "{heading} at {top:?}");
        assert!(bottom.y > SIZE[1] - 60.0, "{button} at {bottom:?}");
    }
}

#[test]
fn a_declined_permission_is_not_called_a_success() {
    let (sender, receiver) = channel();
    let mut wizard = Wizard::new(intro(false));
    wizard.begin(receiver);
    sender.send(SetupEvent::Finished(SetupSummary { notes: vec![], attention: Some("The root certificate was not installed.".into()) })).unwrap();
    wizard.poll(Instant::now());
    let mut rig = Rig::new(wizard);
    let text = rig.text();
    assert!(!text.contains("Congratulations"), "{text}");
    assert!(!text.contains("starting up"), "{text}");
    assert!(text.contains("The root certificate was not installed."), "{text}");
}

#[test]
fn a_failure_is_shown_and_ends_as_failed() {
    let (sender, receiver) = channel();
    let mut wizard = Wizard::new(intro(false));
    wizard.begin(receiver);
    sender.send(SetupEvent::Failed("The disk is full. (file_io_error)".into())).unwrap();
    wizard.poll(Instant::now());
    let mut rig = Rig::new(wizard);
    let text = rig.text();
    assert!(text.contains("Setup could not finish"), "{text}");
    assert!(text.contains("The disk is full."), "{text}");
    assert_eq!(rig.wizard.outcome(), SetupOutcome::Failed);
    assert_eq!(rig.click("Close"), Action::Close);
}

#[test]
fn a_window_that_dies_mid_install_still_waits_for_and_returns_the_result() {
    let (sender, receiver) = channel();
    let mut wizard = Wizard::new(intro(false));
    wizard.begin(receiver);
    sender.send(SetupEvent::Step(0)).unwrap();
    let worker = std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(50));
        sender.send(SetupEvent::Failed("The disk is full.".into())).unwrap();
    });
    assert_eq!(wizard.finish_unseen(), Some(("The disk is full.".to_owned(), true)));
    worker.join().unwrap();
    assert_eq!(wizard.finish_unseen(), None, "said once");

    let (sender, receiver) = channel();
    let mut wizard = Wizard::new(intro(false));
    wizard.begin(receiver);
    sender.send(SetupEvent::Finished(SetupSummary { notes: vec!["Restart your browsers.".into()], attention: Some("The root was not installed.".into()) })).unwrap();
    drop(sender);
    assert_eq!(wizard.finish_unseen(), Some(("The root was not installed. Restart your browsers.".to_owned(), false)));
}

#[test]
fn a_result_still_waiting_its_turn_is_not_lost_when_the_thread_has_already_ended() {
    let (sender, receiver) = channel();
    let mut wizard = Wizard::new(intro(false));
    wizard.begin(receiver);
    sender.send(SetupEvent::Step(0)).unwrap();
    sender.send(SetupEvent::Failed("The disk is full.".into())).unwrap();
    drop(sender);
    // The first step is on screen, the failure waits behind it, and the thread is gone.
    wizard.poll(Instant::now());
    assert_eq!(wizard.page, Page::Installing);
    assert_eq!(wizard.finish_unseen(), Some(("The disk is full.".to_owned(), true)));
}

#[test]
fn a_thread_that_dies_with_no_result_at_all_is_a_failure_when_the_window_is_gone_too() {
    let (sender, receiver) = channel::<SetupEvent>();
    let mut wizard = Wizard::new(intro(false));
    wizard.begin(receiver);
    drop(sender);
    let (message, failed) = wizard.finish_unseen().unwrap();
    assert!(failed && message.contains("stopped unexpectedly"), "{message}");
}

#[test]
fn a_thread_that_dies_without_a_result_is_reported() {
    let (sender, receiver) = channel::<SetupEvent>();
    let mut wizard = Wizard::new(intro(false));
    wizard.begin(receiver);
    drop(sender);
    wizard.poll(Instant::now());
    assert!(matches!(&wizard.page, Page::Failed(message) if message.contains("stopped unexpectedly")), "{:?}", wizard.page);
}
