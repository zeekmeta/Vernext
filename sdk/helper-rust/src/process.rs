//! 核对父进程身份并等待退出，按平台启动更新后的程序。

#[cfg(windows)]
use anyhow::bail;
#[cfg(unix)]
use anyhow::ensure;
use anyhow::{Context, Result};
use std::path::Path;
use std::process::{Command, Stdio};
use std::time::Duration;

use crate::protocol::ProcessIdentity;

pub(crate) fn detach_from_parent() -> Result<()> {
    // C# 启动的 helper 不随原终端进程组退出；直接在终端运行的组长保留维护命令的行为。
    #[cfg(unix)]
    if unsafe { libc::getpgrp() } != unsafe { libc::getpid() } && unsafe { libc::setsid() } == -1 {
        return Err(std::io::Error::last_os_error()).context("Cannot detach the update helper");
    }
    Ok(())
}

/// 按 PID 与启动标识等待原进程；身份已变化视为原进程退出，超时不强制终止。
pub(crate) fn wait_for_parent(parent: Option<&ProcessIdentity>, seconds: u64) -> Result<()> {
    if let Some(parent) = parent {
        wait(parent, Duration::from_secs(seconds))?;
    }
    Ok(())
}

#[cfg(windows)]
fn wait(parent: &ProcessIdentity, timeout: Duration) -> Result<()> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::{WAIT_OBJECT_0, WAIT_TIMEOUT};
    use windows_sys::Win32::System::Threading::WaitForSingleObject;

    let Some(handle) = open_process(parent.pid)? else {
        return Ok(());
    };
    if creation_token(&handle)? != parent.start_token {
        return Ok(());
    }
    match unsafe { WaitForSingleObject(handle.as_raw_handle(), timeout.as_millis() as u32) } {
        WAIT_OBJECT_0 => Ok(()),
        WAIT_TIMEOUT => bail!(
            "Timed out waiting for parent process {}. No process was terminated.",
            parent.pid
        ),
        _ => Err(std::io::Error::last_os_error()).context("Failed to wait for parent process"),
    }
}

#[cfg(windows)]
fn open_process(pid: u32) -> Result<Option<std::os::windows::io::OwnedHandle>> {
    use std::os::windows::io::{FromRawHandle, OwnedHandle};
    use windows_sys::Win32::Foundation::ERROR_INVALID_PARAMETER;
    use windows_sys::Win32::System::Threading::{
        OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SYNCHRONIZE,
    };

    let handle = unsafe {
        OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SYNCHRONIZE,
            0,
            pid,
        )
    };
    if handle.is_null() {
        let error = std::io::Error::last_os_error();
        if error.raw_os_error() == Some(ERROR_INVALID_PARAMETER as i32) {
            return Ok(None);
        }
        return Err(error).context("Cannot inspect parent process");
    }
    Ok(Some(unsafe { OwnedHandle::from_raw_handle(handle) }))
}

#[cfg(windows)]
fn creation_token(handle: &std::os::windows::io::OwnedHandle) -> Result<u64> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::FILETIME;
    use windows_sys::Win32::System::Threading::GetProcessTimes;
    let mut creation = FILETIME::default();
    let mut exit = FILETIME::default();
    let mut kernel = FILETIME::default();
    let mut user = FILETIME::default();
    if unsafe {
        GetProcessTimes(
            handle.as_raw_handle(),
            &mut creation,
            &mut exit,
            &mut kernel,
            &mut user,
        )
    } == 0
    {
        return Err(std::io::Error::last_os_error()).context("Cannot read parent creation time");
    }
    Ok((u64::from(creation.dwHighDateTime) << 32) | u64::from(creation.dwLowDateTime))
}

#[cfg(unix)]
fn wait(parent: &ProcessIdentity, timeout: Duration) -> Result<()> {
    use std::time::Instant;
    ensure!(parent.pid <= i32::MAX as u32, "Invalid Unix process ID.");
    let deadline = Instant::now() + timeout;
    loop {
        if process_token(parent.pid)? != Some(parent.start_token) {
            return Ok(());
        }
        let remaining = deadline.saturating_duration_since(Instant::now());
        ensure!(
            !remaining.is_zero(),
            "Timed out waiting for parent process {}. No process was terminated.",
            parent.pid
        );
        std::thread::sleep(remaining.min(Duration::from_millis(50)));
    }
}

#[cfg(target_os = "linux")]
fn process_token(pid: u32) -> Result<Option<u64>> {
    let stat = match std::fs::read_to_string(format!("/proc/{pid}/stat")) {
        Ok(stat) => stat,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(error) => return Err(error).context("Cannot inspect parent process"),
    };
    let (_, fields) = stat
        .rsplit_once(')')
        .context("Invalid /proc process record")?;
    let fields: Vec<_> = fields.split_whitespace().collect();
    ensure!(fields.len() > 19, "Incomplete /proc process record.");
    if matches!(fields[0], "Z" | "X" | "x") {
        return Ok(None);
    }
    Ok(Some(
        fields[19].parse().context("Invalid /proc start time")?,
    ))
}

#[cfg(target_os = "macos")]
fn process_token(pid: u32) -> Result<Option<u64>> {
    let mut info = std::mem::MaybeUninit::<libc::proc_bsdinfo>::uninit();
    let size = std::mem::size_of::<libc::proc_bsdinfo>() as i32;
    let read = unsafe {
        libc::proc_pidinfo(
            pid as i32,
            libc::PROC_PIDTBSDINFO,
            0,
            info.as_mut_ptr().cast(),
            size,
        )
    };
    if read == 0 {
        let error = std::io::Error::last_os_error();
        if error.raw_os_error() == Some(libc::ESRCH) {
            return Ok(None);
        }
        return Err(error).context("Cannot inspect parent process");
    }
    ensure!(read == size, "Incomplete macOS process record.");
    let info = unsafe { info.assume_init() };
    if info.pbi_status == 5 {
        // Darwin SZOMB：进程资源已释放，但尚未被父进程回收。
        return Ok(None);
    }
    Ok(Some(
        info.pbi_start_tvsec * 1_000_000 + info.pbi_start_tvusec,
    ))
}

/// 启动已校验的安装入口；成功仅表示系统接受启动，不判断应用健康。
pub(crate) fn restart(install: &Path, entry: &Path, arguments: &[String]) -> Result<()> {
    #[cfg(target_os = "macos")]
    let mut command = {
        let mut command = Command::new("/usr/bin/open");
        command.arg("-n").arg(install).arg("--args").args(arguments);
        let _ = entry;
        command
    };
    #[cfg(not(target_os = "macos"))]
    let mut command = {
        let mut command = Command::new(entry);
        command.args(arguments);
        command
    };
    command
        .current_dir(install)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        command.creation_flags(windows_sys::Win32::System::Threading::CREATE_NO_WINDOW);
    }
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        // 子进程不继承更新器终端；只在 fork 后调用 async-signal-safe 原生函数。
        unsafe {
            command.pre_exec(|| {
                if libc::setsid() == -1 {
                    Err(std::io::Error::last_os_error())
                } else {
                    Ok(())
                }
            });
        }
    }
    #[cfg(target_os = "macos")]
    ensure!(
        command
            .status()
            .context("Cannot ask LaunchServices to restart the application")?
            .success(),
        "LaunchServices rejected the application restart."
    );
    #[cfg(not(target_os = "macos"))]
    command
        .spawn()
        .with_context(|| format!("Cannot restart '{}'", entry.display()))?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn living_parent_times_out_without_being_terminated_and_reused_pid_is_not_waited() {
        let pid = std::process::id();
        #[cfg(windows)]
        let token = creation_token(&open_process(pid).unwrap().unwrap()).unwrap();
        #[cfg(unix)]
        let token = process_token(pid).unwrap().unwrap();
        assert!(
            wait_for_parent(
                Some(&ProcessIdentity {
                    pid,
                    start_token: token
                }),
                0
            )
            .is_err()
        );
        assert!(
            wait_for_parent(
                Some(&ProcessIdentity {
                    pid,
                    start_token: token + 1
                }),
                0
            )
            .is_ok()
        );
    }
}
