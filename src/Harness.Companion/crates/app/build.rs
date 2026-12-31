//! Computes the companion version and builds the small trust helper that setup embeds (spec 10.3).
use std::path::{Path, PathBuf};
use std::process::Command;

fn collect(dir: &Path, out: &mut Vec<PathBuf>) {
    let Ok(reader) = std::fs::read_dir(dir) else { return };
    for entry in reader.flatten() {
        let path = entry.path();
        if entry.file_type().map(|t| t.is_dir()).unwrap_or(false) {
            collect(&path, out);
        } else {
            out.push(path);
        }
    }
}

/// A hash of the source tree: a Harness release that does not touch the companion keeps its version,
/// so it does not churn every computer. Only build inputs count.
fn source_hash(workspace: &Path) -> String {
    let mut files = Vec::new();
    collect(&workspace.join("crates"), &mut files);
    collect(&workspace.join("protocol"), &mut files);
    files.push(workspace.join("Cargo.toml"));
    files.push(workspace.join("Cargo.lock"));
    files.push(workspace.join("rust-toolchain.toml"));
    let mut relative: Vec<(String, PathBuf)> = files
        .into_iter()
        .filter_map(|p| {
            let name = p.strip_prefix(workspace).ok()?.to_string_lossy().replace('\\', "/");
            let input = name.ends_with(".rs") || name.ends_with(".toml") || name.ends_with(".lock") || name.ends_with(".json") || name.ends_with(".xml") || name.ends_with(".dll");
            let test_only = name.contains("/tests/");
            (input && !test_only).then_some((name, p))
        })
        .collect();
    relative.sort();
    let mut context = ring::digest::Context::new(&ring::digest::SHA256);
    for (name, path) in relative {
        context.update(name.as_bytes());
        context.update(&[0]);
        context.update(&std::fs::read(path).unwrap_or_default());
        context.update(&[0]);
    }
    context.finish().as_ref()[..6].iter().map(|b| format!("{b:02x}")).collect()
}

/// Builds the helper for the same target in its own target directory, so this nested cargo cannot
/// wait on the lock the outer cargo holds. Release settings keep it small.
fn build_helper(workspace: &Path, out_dir: &Path, target: &str) -> PathBuf {
    let cargo = std::env::var("CARGO").unwrap_or_else(|_| "cargo".into());
    let target_dir = out_dir.join("helper-target");
    let mut command = Command::new(cargo);
    command
        .current_dir(workspace)
        .args(["build", "--release", "--locked", "-p", "harness-companion-trust-helper", "--target", target, "--target-dir"])
        .arg(&target_dir);
    // The outer build's wrappers, flags and feature selection are for the outer build.
    for name in ["RUSTC_WRAPPER", "RUSTC_WORKSPACE_WRAPPER", "CARGO_ENCODED_RUSTFLAGS", "RUSTFLAGS", "CARGO_BUILD_RUSTC_WRAPPER", "TARGET", "HOST", "PROFILE", "OPT_LEVEL", "DEBUG", "CARGO_TARGET_DIR", "CARGO_BUILD_TARGET"] {
        command.env_remove(name);
    }
    let status = command.status().expect("cargo can be started for the trust helper");
    assert!(status.success(), "building the trust helper failed");
    let name = if target.contains("windows") { "harness-companion-trust-helper.exe" } else { "harness-companion-trust-helper" };
    target_dir.join(target).join("release").join(name)
}

fn main() {
    let manifest = PathBuf::from(std::env::var("CARGO_MANIFEST_DIR").expect("cargo sets CARGO_MANIFEST_DIR"));
    let workspace = manifest.parent().and_then(Path::parent).expect("the crate lives two levels below the workspace").to_path_buf();
    let out_dir = PathBuf::from(std::env::var("OUT_DIR").expect("cargo sets OUT_DIR"));
    let target = std::env::var("TARGET").expect("cargo sets TARGET");
    let version = std::env::var("CARGO_PKG_VERSION").expect("cargo sets CARGO_PKG_VERSION");

    println!("cargo:rerun-if-changed={}", workspace.join("crates").display());
    println!("cargo:rerun-if-changed={}", workspace.join("protocol").display());
    println!("cargo:rerun-if-changed={}", workspace.join("Cargo.lock").display());
    println!("cargo:rerun-if-changed={}", workspace.join("Cargo.toml").display());
    println!("cargo:rustc-env=HARNESS_COMPANION_VERSION={version}+{}", source_hash(&workspace));

    let helper = build_helper(&workspace, &out_dir, &target);
    std::fs::copy(&helper, out_dir.join("trust-helper.bin")).expect("the built helper can be copied");
}
