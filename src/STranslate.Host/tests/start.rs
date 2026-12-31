#![cfg(windows)]

use std::process::Command;
use std::time::{Duration, Instant};
use tempfile::tempdir;

#[test]
fn wait_only_survives_a_slow_parent_exit_and_restarts() {
    let dir = tempdir().unwrap();
    let marker = dir.path().join("restarted");
    // 必须让 Host 成为待退出进程的子进程，才能覆盖 taskkill /T 误杀 Host 的场景。
    let status = Command::new("powershell.exe")
        .args(["-NoProfile", "-NonInteractive", "-Command"])
        .arg(r#"
            $ErrorActionPreference = 'Stop'
            $targetArgs = '-NoProfile -NonInteractive -WindowStyle Hidden -Command [IO.File]::WriteAllText($env:RESTART_MARKER,[string]$PID)'
            $arguments = "start -m direct -t powershell.exe --wait-pid $PID --wait-only ""--args=$targetArgs"""
            Start-Process -FilePath $env:TEST_HOST -ArgumentList $arguments -WindowStyle Hidden
            Start-Sleep -Milliseconds 8500
            if (Test-Path -LiteralPath $env:RESTART_MARKER) { exit 2 }
        "#)
        .env("TEST_HOST", env!("CARGO_BIN_EXE_z_stranslate_host"))
        .env("RESTART_MARKER", &marker)
        .status()
        .unwrap();
    assert!(status.success(), "旧进程异常退出或提前重启: {status}");

    let deadline = Instant::now() + Duration::from_secs(10);
    while !marker.exists() && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(50));
    }
    assert!(marker.exists(), "旧进程退出后未启动新进程");
}

#[test]
fn wait_only_requires_a_pid_and_excludes_a_cleanup_timeout() {
    for extra in [&[][..], &["--wait-pid", "0", "--wait-timeout", "6"][..]] {
        let output = Command::new(env!("CARGO_BIN_EXE_z_stranslate_host"))
            .args(["start", "-m", "direct", "-t", "unused.exe", "--wait-only"])
            .args(extra)
            .output()
            .unwrap();
        assert_eq!(output.status.code(), Some(2));
    }
}
