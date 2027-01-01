fn main() {
    #[cfg(target_os = "macos")]
    {
        let lib = std::env::var("NTGCALLS_LIB_DIR")
            .expect("NTGCALLS_LIB_DIR must contain the pinned macOS NTgCalls library");
        println!("cargo:rustc-link-search=native={lib}");
        println!("cargo:rustc-link-lib=dylib=ntgcalls");
        println!("cargo:rustc-link-arg=-Wl,-rpath,@executable_path/../Frameworks");
        println!("cargo:rerun-if-changed=../ntgcalls/ntgcalls.h");
        bindgen::Builder::default()
            .header("../ntgcalls/ntgcalls.h")
            .allowlist_function("ntg_.*")
            .allowlist_type("ntg_.*")
            .allowlist_var("NTG_.*")
            .generate()
            .expect("NTgCalls C ABI")
            .write_to_file(
                std::path::PathBuf::from(std::env::var("OUT_DIR").unwrap()).join("ntg.rs"),
            )
            .unwrap();
    }
}
