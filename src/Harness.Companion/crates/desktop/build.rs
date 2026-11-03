//! Keeps the companion one executable on Windows. OpenH264 is C++, and its build asks the linker for
//! `-lstdc++`, which mingw resolves to `libstdc++-6.dll`, a file Windows does not have. A directory
//! holding only the static library, searched first, makes that same request link statically.
use std::path::{Path, PathBuf};
use std::process::Command;

fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    println!("cargo:rerun-if-env-changed=CXX_x86_64_pc_windows_gnu");
    if std::env::var("TARGET").as_deref() != Ok("x86_64-pc-windows-gnu") {
        return;
    }
    let compiler = std::env::var("CXX_x86_64_pc_windows_gnu").unwrap_or_else(|_| "x86_64-w64-mingw32-g++".into());
    let output = Command::new(&compiler).arg("-print-file-name=libstdc++.a").output().unwrap_or_else(|error| panic!("{compiler}: {error}"));
    let library = PathBuf::from(String::from_utf8(output.stdout).expect("a path").trim());
    // The compiler echoes the bare name when it has no such file.
    assert!(library.is_absolute() && library.exists(), "{compiler} has no static libstdc++");
    let directory = Path::new(&std::env::var("OUT_DIR").expect("set by cargo")).join("static-cxx");
    std::fs::create_dir_all(&directory).expect("the build directory is writable");
    std::fs::copy(&library, directory.join("libstdc++.a")).expect("the library is readable");
    println!("cargo:rustc-link-search=native={}", directory.display());
}
