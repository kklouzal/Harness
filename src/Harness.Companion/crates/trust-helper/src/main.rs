//! The scheduled trust helper (spec 10.3). Takes no paths or certificates from its command line.
use harness_companion_trust::{MachinePaths, apply, now_unix, store::SystemStore};

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let code = match args.iter().map(String::as_str).collect::<Vec<_>>().as_slice() {
        [] | ["run"] => run(),
        ["trust-remove"] => remove(false),
        ["trust-remove", "--remove-helper"] => remove(true),
        _ => {
            eprintln!("usage: trust-helper [run | trust-remove [--remove-helper]]");
            2
        }
    };
    std::process::exit(code);
}

fn run() -> i32 {
    let paths = MachinePaths::system();
    let mut store = SystemStore::new();
    match apply::run(&paths, &mut store, now_unix()) {
        Ok(report) => {
            println!("added {} removed {} refused {}", report.added.len(), report.removed.len(), report.refused.len());
            for (name, reason) in report.refused {
                // The name is user-chosen: bound and neutralize it before logging.
                let neutral = |text: &str, limit: usize| text.chars().take(limit).map(|c| if c.is_control() { '?' } else { c }).collect::<String>();
                // So is the reason, which can quote a document's unsigned text.
                eprintln!("refused {}: {}", neutral(&name, 64), neutral(&reason, 300));
            }
            0
        }
        Err(reason) => {
            eprintln!("trust helper failed: {reason}");
            1
        }
    }
}

fn remove(remove_helper: bool) -> i32 {
    let paths = MachinePaths::system();
    let mut store = SystemStore::new();
    let code = match apply::trust_remove(&paths, &mut store) {
        Ok(removed) => {
            println!("removed {} owned roots", removed.len());
            0
        }
        Err(reason) => {
            eprintln!("trust removal failed: {reason}");
            1
        }
    };
    if code == 0 && remove_helper {
        if let Err(reason) = harness_companion_trust::apply::uninstall_helper(&paths) {
            eprintln!("helper removal failed: {reason}");
            return 1;
        }
        println!("helper removed");
    }
    code
}
