fn main() {
    // Tauri's Win32 resource is linked from this script. A changed frontend alone can
    // rebuild the executable while reusing a stale icon from a previous Cargo build.
    println!("cargo:rerun-if-changed=icons/icon.ico");
    println!("cargo:rerun-if-changed=icons/icon.png");
    tauri_build::build()
}
