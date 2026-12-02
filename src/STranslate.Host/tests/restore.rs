use std::fs::{self, File};
use std::io::Write;
use std::path::Path;
use std::process::{Command, Output};
use tempfile::tempdir;
use zip::{ZipWriter, write::SimpleFileOptions};

fn restore(root: &Path) -> Output {
    Command::new(env!("CARGO_BIN_EXE_z_stranslate_host"))
        .current_dir(root)
        .args([
            "backup",
            "-m",
            "restore",
            "-a",
            "backup.zip",
            "-s",
            "Plugins",
            "-t",
            "Plugins",
            "-s",
            "Settings",
            "-t",
            "Settings",
            "-d",
            "0",
        ])
        .output()
        .unwrap()
}

fn prepare_originals(root: &Path) {
    for folder in ["Plugins", "Settings"] {
        fs::create_dir(root.join(folder)).unwrap();
        fs::write(root.join(folder).join("old"), folder).unwrap();
    }
}

fn assert_originals(root: &Path) {
    for folder in ["Plugins", "Settings"] {
        assert_eq!(
            fs::read_to_string(root.join(folder).join("old")).unwrap(),
            folder
        );
        assert!(!root.join(folder).join("new").exists());
    }
}

fn write_archive(root: &Path, files: &[&str]) {
    let mut zip = ZipWriter::new(File::create(root.join("backup.zip")).unwrap());
    for &name in files {
        zip.start_file(name, SimpleFileOptions::default()).unwrap();
        zip.write_all(name.as_bytes()).unwrap();
    }
    zip.finish().unwrap();
}

#[test]
fn invalid_zip_preserves_both_directories() {
    let dir = tempdir().unwrap();
    prepare_originals(dir.path());
    fs::write(dir.path().join("backup.zip"), b"invalid").unwrap();
    assert!(!restore(dir.path()).status.success());
    assert_originals(dir.path());
}

#[test]
fn missing_second_directory_preserves_both_originals() {
    let dir = tempdir().unwrap();
    prepare_originals(dir.path());
    write_archive(dir.path(), &["Plugins/new"]);
    assert!(!restore(dir.path()).status.success());
    assert_originals(dir.path());
}

#[test]
fn valid_zip_replaces_both_directories() {
    let dir = tempdir().unwrap();
    prepare_originals(dir.path());
    write_archive(dir.path(), &["Plugins/new", "Settings/new"]);
    let output = restore(dir.path());
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    for folder in ["Plugins", "Settings"] {
        let name = format!("{folder}/new");
        assert_eq!(fs::read_to_string(dir.path().join(&name)).unwrap(), name);
        assert!(!dir.path().join(folder).join("old").exists());
    }
}

#[cfg(windows)]
#[test]
fn locked_second_target_rolls_back_first_directory() {
    use std::os::windows::fs::OpenOptionsExt;
    let dir = tempdir().unwrap();
    prepare_originals(dir.path());
    write_archive(dir.path(), &["Plugins/new", "Settings/new"]);
    // 打开目录自身并禁止共享删除，模拟第二次替换时系统拒绝重命名。
    let _locked = File::options()
        .read(true)
        .share_mode(1)
        .custom_flags(0x02000000)
        .open(dir.path().join("Settings"))
        .unwrap();
    assert!(!restore(dir.path()).status.success());
    assert_originals(dir.path());
}
