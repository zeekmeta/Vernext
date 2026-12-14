use flate2::Compression;
use flate2::write::GzEncoder;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::fs::{self, File, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Output, Stdio};
use std::time::{Duration, Instant};
use tempfile::TempDir;
use zip::write::SimpleFileOptions;

const OPERATION: &str = "0123456789abcdef0123456789abcdef";

fn helper() -> PathBuf {
    PathBuf::from(env!("CARGO_BIN_EXE_vernext-directory-helper"))
}

struct Entry {
    path: String,
    data: Vec<u8>,
    mode: u32,
    kind: u8,
    link: Option<String>,
}

impl Entry {
    fn file(path: impl Into<String>, data: impl Into<Vec<u8>>, mode: u32) -> Self {
        Self {
            path: path.into(),
            data: data.into(),
            mode,
            kind: b'0',
            link: None,
        }
    }

    fn link(path: &str, target: &str, hard: bool) -> Self {
        Self {
            path: path.into(),
            data: Vec::new(),
            mode: 0o777,
            kind: if hard { b'1' } else { b'2' },
            link: Some(target.into()),
        }
    }

    fn directory(path: &str, mode: u32) -> Self {
        Self {
            path: path.into(),
            data: Vec::new(),
            mode,
            kind: b'5',
            link: None,
        }
    }
}

struct Fixture {
    root: TempDir,
    install: PathBuf,
    state: PathBuf,
    work: PathBuf,
    staging: PathBuf,
    backup: PathBuf,
    plan: Value,
}

impl Fixture {
    fn new(format: &str) -> Self {
        let root = tempfile::Builder::new()
            .prefix("vernext-directory-helper-")
            .tempdir()
            .unwrap();
        let name = if cfg!(target_os = "macos") {
            "Test App 中文.app"
        } else {
            "Test App 中文"
        };
        let install = root.path().join(name);
        let state = if cfg!(target_os = "macos") {
            root.path().join(format!(".{name}.vernext-update"))
        } else {
            install.join(".vernext")
        };
        let work = state.join(OPERATION);
        fs::create_dir_all(&work).unwrap();
        fs::create_dir_all(&install).unwrap();
        write_release(&install, "1.0.0", b"old executable");
        fs::write(install.join("obsolete.txt"), b"remove with the old version").unwrap();
        fs::create_dir(root.path().join("user-data")).unwrap();
        fs::write(root.path().join("user-data/database"), b"do not change").unwrap();
        let plan = json!({
            "schemaVersion": 2,
            "operationId": OPERATION,
            "installDirectory": install,
            "targetVersion": "2.0.0",
            "package": {
                "path": work.join("payload"), "size": 1, "sha256": "0".repeat(64),
                "format": format, "maxExpandedBytes": 128 * 1024 * 1024, "maxEntries": 100_000
            },
            "parentProcess": null, "waitTimeoutSeconds": 5,
            "restart": null, "preservePaths": []
        });
        let mut fixture = Self {
            staging: work.join(if cfg!(target_os = "macos") {
                "staged.app"
            } else {
                "staged"
            }),
            backup: work.join("backup"),
            root,
            install,
            state,
            work,
            plan,
        };
        fixture.package(&entries("2.0.0", b"new executable"));
        fixture
    }

    fn package(&mut self, entries: &[Entry]) {
        let path = self.work.join("payload");
        if self.plan["package"]["format"] == "zip" {
            let mut archive = zip::ZipWriter::new(File::create(&path).unwrap());
            for entry in entries {
                let options = SimpleFileOptions::default().unix_permissions(entry.mode);
                match entry.kind {
                    b'0' => {
                        archive.start_file(&entry.path, options).unwrap();
                        archive.write_all(&entry.data).unwrap();
                    }
                    b'5' => archive.add_directory(&entry.path, options).unwrap(),
                    _ => panic!("Use tar.gz for link fixtures."),
                }
            }
            archive.finish().unwrap();
        } else {
            let encoder = GzEncoder::new(File::create(&path).unwrap(), Compression::fast());
            let mut archive = tar::Builder::new(encoder);
            for entry in entries {
                let mut header = tar::Header::new_gnu();
                header.set_entry_type(tar::EntryType::new(entry.kind));
                header.set_size(entry.data.len() as u64);
                header.set_mode(entry.mode);
                // 可构造恶意路径，确保验证的是 helper，而不是打包库的安全检查。
                assert!(entry.path.len() < 100);
                header.as_mut_bytes()[..entry.path.len()].copy_from_slice(entry.path.as_bytes());
                if let Some(target) = &entry.link {
                    header.set_link_name(target).unwrap();
                }
                header.set_cksum();
                archive.append(&header, entry.data.as_slice()).unwrap();
            }
            archive.into_inner().unwrap().finish().unwrap();
        }
        let bytes = fs::read(&path).unwrap();
        self.plan["package"]["size"] = json!(bytes.len());
        self.plan["package"]["sha256"] = json!(hash(&bytes));
        self.save_plan();
    }

    fn save_plan(&self) {
        fs::write(
            self.work.join("plan.json"),
            serde_json::to_vec_pretty(&self.plan).unwrap(),
        )
        .unwrap();
    }

    fn prepare(&self) -> Output {
        run(Command::new(helper())
            .arg("prepare")
            .arg("--plan")
            .arg(self.work.join("plan.json")))
    }

    fn apply(&self) -> Output {
        if !self.work.join("prepared.json").exists()
            && !self.state.join("current.json").exists()
            && !self.work.join("result.json").exists()
        {
            let prepared = self.prepare();
            if !prepared.status.success() {
                return prepared;
            }
        }
        run(&mut self.command())
    }

    fn command(&self) -> Command {
        if !self.work.join("prepared.json").exists()
            && !self.state.join("current.json").exists()
            && !self.work.join("result.json").exists()
        {
            assert_success(&self.prepare());
        }
        let mut command = Command::new(helper());
        command
            .arg("apply")
            .arg("--plan")
            .arg(self.work.join("plan.json"));
        command
    }

    fn recover(&self) -> Output {
        run(Command::new(helper())
            .arg("recover")
            .arg("--install")
            .arg(&self.install))
    }

    fn result(&self) -> Value {
        serde_json::from_slice(&fs::read(self.work.join("result.json")).unwrap()).unwrap()
    }

    fn journal(&self, phase: &str) {
        self.write_journal(phase, false);
    }

    fn write_journal(&self, phase: &str, files: bool) {
        let record = json!({
            "schemaVersion": 2,
            "planSha256": hash(&fs::read(self.work.join("plan.json")).unwrap()),
            "phase": phase,
            "files": files,
            "oldDirectoryId": directory_id(&self.install),
            "newDirectoryId": if self.staging.exists() { Some(directory_id(&self.staging)) } else { None },
            "plan": self.plan
        });
        fs::write(
            self.state.join("current.json"),
            serde_json::to_vec(&record).unwrap(),
        )
        .unwrap();
    }

    fn assert_old(&self) {
        assert_eq!(
            fs::read(self.install.join("version.txt")).unwrap(),
            b"1.0.0"
        );
        assert!(self.install.join("obsolete.txt").exists());
        assert_eq!(
            fs::read(self.root.path().join("user-data/database")).unwrap(),
            b"do not change"
        );
    }
}

fn entry_point() -> &'static str {
    if cfg!(target_os = "macos") {
        "Contents/MacOS/TestApp"
    } else if cfg!(windows) {
        "app.exe"
    } else {
        "app"
    }
}

fn entries(version: &str, executable: &[u8]) -> Vec<Entry> {
    let mut files = vec![
        Entry::file(entry_point(), executable, 0o755),
        Entry::file("version.txt", version.as_bytes(), 0o644),
    ];
    if cfg!(target_os = "macos") {
        files.push(Entry::file("Contents/Info.plist", b"<?xml version=\"1.0\"?><plist version=\"1.0\"><dict><key>CFBundleExecutable</key><string>TestApp</string><key>CFBundleIdentifier</key><string>Vernext.Directory.Test</string><key>CFBundlePackageType</key><string>APPL</string></dict></plist>", 0o644));
    }
    files
}

fn write_release(root: &Path, version: &str, executable: &[u8]) {
    for entry in entries(version, executable) {
        let path = root.join(entry.path);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(&path, entry.data).unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(path, fs::Permissions::from_mode(entry.mode)).unwrap();
        }
    }
}

fn hash(bytes: &[u8]) -> String {
    Sha256::digest(bytes)
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect()
}

fn assert_success(output: &Output) {
    assert!(
        output.status.success(),
        "helper failed: {}",
        String::from_utf8_lossy(&output.stderr)
    );
}

fn assert_failure(output: &Output, message: &str) {
    assert!(!output.status.success(), "Helper unexpectedly succeeded.");
    assert!(
        String::from_utf8_lossy(&output.stderr).contains(message),
        "Expected '{message}', got: {}",
        String::from_utf8_lossy(&output.stderr)
    );
}

fn wait_until(mut condition: impl FnMut() -> bool) {
    let deadline = Instant::now() + Duration::from_secs(10);
    while !condition() {
        assert!(
            Instant::now() < deadline,
            "Timed out waiting for test signal."
        );
        std::thread::sleep(Duration::from_millis(10));
    }
}

fn probe() -> PathBuf {
    let file = if cfg!(windows) {
        "update-probe.exe"
    } else {
        "update-probe"
    };
    let path = std::env::current_exe()
        .unwrap()
        .parent()
        .unwrap()
        .parent()
        .unwrap()
        .join("examples")
        .join(file);
    assert!(
        path.is_file(),
        "Build the probe with cargo build --example update-probe before selecting --all-targets."
    );
    path
}

struct ChildGuard(Option<Child>);

impl ChildGuard {
    fn spawn(command: &mut Command) -> Self {
        Self(Some(
            command
                .stdout(Stdio::piped())
                .stderr(Stdio::piped())
                .spawn()
                .unwrap(),
        ))
    }

    fn process(&mut self) -> &mut Child {
        self.0.as_mut().unwrap()
    }

    fn finish(mut self) -> Output {
        wait_until(|| self.process().try_wait().unwrap().is_some());
        self.0.take().unwrap().wait_with_output().unwrap()
    }
}

fn run(command: &mut Command) -> Output {
    ChildGuard::spawn(command).finish()
}

impl Drop for ChildGuard {
    fn drop(&mut self) {
        if let Some(child) = &mut self.0 {
            if child.try_wait().ok().flatten().is_none() {
                let _ = child.kill();
            }
            let _ = child.wait();
        }
    }
}

#[test]
fn zip_updates_files_and_keeps_unlisted_data() {
    let fixture = Fixture::new("zip");
    assert_success(&fixture.apply());
    assert_eq!(
        fs::read(fixture.install.join("version.txt")).unwrap(),
        b"2.0.0"
    );
    assert_eq!(
        fixture.install.join("obsolete.txt").exists(),
        !cfg!(target_os = "macos")
    );
    assert!(!fixture.backup.exists() && !fixture.staging.exists());
    assert!(!fixture.state.join("current.json").exists());
    assert_eq!(fixture.result()["installation"], "installed");
    assert_eq!(fixture.result()["restart"], "notRequested");
    assert_eq!(
        fs::read(fixture.root.path().join("user-data/database")).unwrap(),
        b"do not change"
    );
    assert!(!fixture.root.path().join("restarted.txt").exists());
}

#[test]
fn tar_extracts_nested_unicode_files_and_directory_entries() {
    let mut fixture = Fixture::new("tar.gz");
    let mut files = entries("2.0.0", b"new executable");
    files.push(Entry::directory(".", 0o755));
    files.push(Entry::file("resources/资料/说明.txt", b"hello", 0o644));
    files.push(Entry::directory("resources", 0o755));
    fixture.package(&files);
    assert_success(&fixture.apply());
    assert_eq!(
        fs::read(fixture.install.join("resources/资料/说明.txt")).unwrap(),
        b"hello"
    );
}

#[test]
fn invalid_package_and_resource_limits_keep_the_old_installation() {
    for case in ["size", "hash", "expanded", "files"] {
        let mut fixture = Fixture::new("zip");
        match case {
            "size" => fixture.plan["package"]["size"] = json!(1),
            "hash" => fixture.plan["package"]["sha256"] = json!("0".repeat(64)),
            "expanded" => fixture.plan["package"]["maxExpandedBytes"] = json!(1),
            _ => fixture.plan["package"]["maxEntries"] = json!(1),
        }
        fixture.save_plan();
        assert!(!fixture.apply().status.success());
        fixture.assert_old();
        assert!(!fixture.staging.exists() && !fixture.backup.exists());
    }
}

#[test]
fn invalid_archive_crc_is_rejected_even_when_the_package_hash_matches() {
    for format in ["zip", "tar.gz"] {
        let mut fixture = Fixture::new(format);
        let payload = fixture.work.join("payload");
        let mut bytes = fs::read(&payload).unwrap();
        let crc = if format == "zip" {
            bytes.windows(4).position(|b| b == b"PK\x01\x02").unwrap() + 16
        } else {
            bytes.len() - 8
        };
        bytes[crc] ^= 1;
        fs::write(&payload, &bytes).unwrap();
        fixture.plan["package"]["sha256"] = json!(hash(&bytes));
        fixture.save_plan();
        assert!(!fixture.apply().status.success());
        fixture.assert_old();
        assert!(!fixture.staging.exists());
    }
}

#[cfg(unix)]
#[test]
fn a_fifo_package_is_rejected_without_blocking_on_open() {
    use std::os::unix::ffi::OsStrExt;
    let fixture = Fixture::new("zip");
    let payload = fixture.work.join("payload");
    fs::remove_file(&payload).unwrap();
    let name = std::ffi::CString::new(payload.as_os_str().as_bytes()).unwrap();
    assert_eq!(unsafe { libc::mkfifo(name.as_ptr(), 0o600) }, 0);
    assert!(!fixture.apply().status.success());
    fixture.assert_old();
}

#[test]
fn missing_restart_entry_is_rejected_before_directory_switch() {
    let mut fixture = Fixture::new("zip");
    fixture.plan["restart"] = json!({"entryPoint": "missing", "arguments": []});
    fixture.save_plan();
    assert!(!fixture.apply().status.success());
    fixture.assert_old();
}

#[test]
fn malformed_protocol_is_rejected() {
    for case in ["schema", "operation", "version", "unknown"] {
        let mut fixture = Fixture::new("zip");
        match case {
            "schema" => fixture.plan["schemaVersion"] = json!(99),
            "operation" => fixture.plan["operationId"] = json!("../outside"),
            "version" => fixture.plan["targetVersion"] = json!(""),
            _ => fixture.plan["installerArguments"] = json!(["unexpected"]),
        }
        fixture.save_plan();
        assert!(!fixture.apply().status.success());
        fixture.assert_old();
        assert!(!fixture.state.join("current.json").exists());
    }
}

#[test]
fn archive_paths_cannot_escape_or_overwrite_other_entries() {
    for name in [
        "../outside.txt",
        "/outside.txt",
        "C:/outside.txt",
        "dir\\outside.txt",
        "version.txt",
    ] {
        let mut fixture = Fixture::new("tar.gz");
        let mut files = entries("2.0.0", b"new");
        files.push(Entry::file(name, b"bad", 0o644));
        fixture.package(&files);
        assert!(!fixture.apply().status.success(), "Accepted {name}");
        fixture.assert_old();
        assert!(!fixture.root.path().join("outside.txt").exists());
    }
}

#[test]
fn hard_links_are_rejected() {
    let mut fixture = Fixture::new("tar.gz");
    let mut files = entries("2.0.0", b"new");
    files.push(Entry::link("hard-link", "version.txt", true));
    fixture.package(&files);
    assert_failure(&fixture.apply(), "Hard links");
    fixture.assert_old();
}

#[test]
fn prepared_recovery_discards_partial_staging_without_needing_plan_or_package() {
    let fixture = Fixture::new("zip");
    fixture.journal("prepared");
    fs::create_dir(&fixture.staging).unwrap();
    fs::write(fixture.staging.join("partial"), b"incomplete").unwrap();
    fs::remove_file(fixture.work.join("plan.json")).unwrap();
    fs::remove_file(fixture.work.join("payload")).unwrap();
    assert_success(&fixture.recover());
    fixture.assert_old();
    assert!(!fixture.staging.exists());
    assert_eq!(fixture.result()["installation"], "unchanged");
}

#[cfg(target_os = "macos")]
#[test]
fn recovery_restores_missing_install_even_when_the_last_phase_is_stale() {
    for phase in ["prepared", "oldMoved", "newActivated"] {
        let fixture = Fixture::new("zip");
        fixture.journal(phase);
        fs::rename(&fixture.install, &fixture.backup).unwrap();
        fs::remove_file(fixture.work.join("payload")).unwrap();
        assert_success(&fixture.recover());
        fixture.assert_old();
        assert_eq!(fixture.result()["installation"], "restored");
        assert!(!fixture.state.join("current.json").exists());
    }
}

#[cfg(target_os = "macos")]
#[test]
fn recovery_commits_an_already_activated_target_without_a_package() {
    for phase in ["prepared", "oldMoved", "newActivated", "committed"] {
        let fixture = Fixture::new("zip");
        fs::create_dir(&fixture.staging).unwrap();
        write_release(&fixture.staging, "2.0.0", b"new executable");
        fixture.journal(phase);
        fs::rename(&fixture.install, &fixture.backup).unwrap();
        fs::rename(&fixture.staging, &fixture.install).unwrap();
        fs::remove_file(fixture.work.join("payload")).unwrap();
        assert_success(&fixture.recover());
        assert_eq!(fixture.result()["installation"], "installed");
        assert!(!fixture.backup.exists());
    }
}

#[cfg(target_os = "macos")]
#[test]
fn committed_recovery_can_finish_partial_backup_cleanup() {
    let fixture = Fixture::new("zip");
    fs::create_dir(&fixture.staging).unwrap();
    write_release(&fixture.staging, "2.0.0", b"new executable");
    fixture.journal("committed");
    fs::rename(&fixture.install, &fixture.backup).unwrap();
    fs::remove_file(fixture.backup.join("version.txt")).unwrap();
    fs::rename(&fixture.staging, &fixture.install).unwrap();
    assert_success(&fixture.recover());
    assert!(!fixture.backup.exists());
}

#[cfg(target_os = "macos")]
#[test]
fn cleanup_keeps_a_replaced_backup_directory() {
    let fixture = Fixture::new("zip");
    fs::create_dir(&fixture.staging).unwrap();
    write_release(&fixture.staging, "2.0.0", b"new executable");
    fixture.journal("committed");
    fs::rename(&fixture.install, fixture.root.path().join("old-retained")).unwrap();
    fs::rename(&fixture.staging, &fixture.install).unwrap();
    fs::create_dir(&fixture.backup).unwrap();
    fs::write(fixture.backup.join("unknown.txt"), b"keep").unwrap();
    assert_success(&fixture.recover());
    assert!(fixture.backup.join("unknown.txt").exists());
    assert!(fixture.state.join("current.json").exists());
    assert!(!fixture.result()["warnings"].as_array().unwrap().is_empty());
}

#[cfg(target_os = "macos")]
#[test]
fn ambiguous_recovery_keeps_both_unknown_installation_and_backup() {
    let fixture = Fixture::new("zip");
    fixture.journal("oldMoved");
    fs::rename(&fixture.install, &fixture.backup).unwrap();
    fs::create_dir(&fixture.install).unwrap();
    fs::write(fixture.install.join("unknown.txt"), b"do not delete").unwrap();
    let result = fixture.recover();
    assert_eq!(result.status.code(), Some(2));
    assert!(fixture.backup.join("version.txt").exists());
    assert_eq!(
        fs::read(fixture.install.join("unknown.txt")).unwrap(),
        b"do not delete"
    );
    assert!(fixture.state.join("current.json").exists());
    assert_eq!(fixture.result()["installation"], "recoveryRequired");
}

#[test]
fn completed_operation_is_idempotent_after_the_package_is_removed() {
    let fixture = Fixture::new("zip");
    assert_success(&fixture.apply());
    let first = fixture.result();
    fs::remove_file(fixture.work.join("payload")).unwrap();
    assert_success(&fixture.apply());
    assert_eq!(fixture.result(), first);
}

#[test]
fn another_operation_cannot_overwrite_a_pending_transaction() {
    let mut fixture = Fixture::new("zip");
    fixture.journal("prepared");
    let pending = fs::read(fixture.state.join("current.json")).unwrap();
    let next = "fedcba9876543210fedcba9876543210";
    fixture.work = fixture.state.join(next);
    fs::create_dir(&fixture.work).unwrap();
    fixture.plan["operationId"] = json!(next);
    fixture.plan["package"]["path"] = json!(fixture.work.join("payload"));
    fixture.package(&entries("2.0.0", b"new"));
    assert_failure(&fixture.apply(), "unfinished installation");
    assert_eq!(
        fs::read(fixture.state.join("current.json")).unwrap(),
        pending
    );
    fixture.assert_old();
}

#[test]
fn unknown_journal_schema_keeps_recovery_files() {
    let fixture = Fixture::new("zip");
    fixture.journal("oldMoved");
    if cfg!(target_os = "macos") {
        fs::rename(&fixture.install, &fixture.backup).unwrap();
    } else {
        fs::create_dir(&fixture.backup).unwrap();
        fs::rename(
            fixture.install.join("version.txt"),
            fixture.backup.join("version.txt"),
        )
        .unwrap();
    }
    let journal_file = fixture.state.join("current.json");
    let mut journal: Value = serde_json::from_slice(&fs::read(&journal_file).unwrap()).unwrap();
    journal["schemaVersion"] = json!(42);
    fs::write(&journal_file, serde_json::to_vec(&journal).unwrap()).unwrap();
    assert_failure(&fixture.recover(), "Unsupported journal");
    assert!(fixture.backup.join("version.txt").exists());
    assert!(journal_file.exists());
}

fn parent_identity(pid: u32) -> Value {
    #[cfg(windows)]
    let token = {
        use windows_sys::Win32::Foundation::{CloseHandle, FILETIME};
        use windows_sys::Win32::System::Threading::{
            GetProcessTimes, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
        };
        let handle = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
        assert!(!handle.is_null());
        let mut times = [FILETIME::default(); 4];
        let read = unsafe {
            GetProcessTimes(
                handle,
                &mut times[0],
                &mut times[1],
                &mut times[2],
                &mut times[3],
            )
        };
        unsafe {
            CloseHandle(handle);
        }
        assert_ne!(read, 0);
        (u64::from(times[0].dwHighDateTime) << 32) | u64::from(times[0].dwLowDateTime)
    };
    #[cfg(target_os = "linux")]
    let token: u64 = {
        let stat = fs::read_to_string(format!("/proc/{pid}/stat")).unwrap();
        stat.rsplit_once(')')
            .unwrap()
            .1
            .split_whitespace()
            .nth(19)
            .unwrap()
            .parse()
            .unwrap()
    };
    #[cfg(target_os = "macos")]
    let token = {
        let mut info = std::mem::MaybeUninit::<libc::proc_bsdinfo>::uninit();
        let size = std::mem::size_of::<libc::proc_bsdinfo>() as i32;
        assert_eq!(
            unsafe {
                libc::proc_pidinfo(
                    pid as i32,
                    libc::PROC_PIDTBSDINFO,
                    0,
                    info.as_mut_ptr().cast(),
                    size,
                )
            },
            size
        );
        let info = unsafe { info.assume_init() };
        info.pbi_start_tvsec * 1_000_000 + info.pbi_start_tvusec
    };
    json!({ "pid": pid, "startToken": token })
}

fn waiting_parent(fixture: &mut Fixture) -> ChildGuard {
    let mut parent = ChildGuard::spawn(
        Command::new(probe())
            .arg("wait")
            .arg(fixture.root.path().join("parent-ready"))
            .arg(fixture.root.path().join("parent-exit")),
    );
    wait_until(|| fixture.root.path().join("parent-ready").is_file());
    fixture.plan["parentProcess"] = parent_identity(parent.process().id());
    fixture.save_plan();
    parent
}

#[test]
fn helper_waits_for_the_actual_parent_to_exit_before_switching_directories() {
    let mut fixture = Fixture::new("zip");
    let parent = waiting_parent(&mut fixture);
    let mut helper = ChildGuard::spawn(&mut fixture.command());
    wait_until(|| {
        fs::read_to_string(fixture.work.join("helper.log"))
            .is_ok_and(|log| log.contains("Waiting for parent"))
    });
    assert!(helper.process().try_wait().unwrap().is_none());
    fixture.assert_old();
    fs::write(fixture.root.path().join("parent-exit"), b"exit").unwrap();
    assert_success(&parent.finish());
    assert_success(&helper.finish());
    assert_eq!(fixture.result()["installation"], "installed");
}

#[test]
fn parent_timeout_does_not_terminate_the_parent_or_touch_the_installation() {
    let mut fixture = Fixture::new("zip");
    let mut parent = waiting_parent(&mut fixture);
    fixture.plan["waitTimeoutSeconds"] = json!(1);
    fixture.save_plan();
    assert_failure(&fixture.apply(), "Timed out waiting");
    assert_eq!(fixture.result()["installation"], "unchanged");
    assert!(
        fixture.result()["error"]
            .as_str()
            .unwrap()
            .contains("Timed out waiting")
    );
    assert!(parent.process().try_wait().unwrap().is_none());
    fixture.assert_old();
    fs::write(fixture.root.path().join("parent-exit"), b"exit").unwrap();
    assert_success(&parent.finish());
}

#[test]
fn reused_parent_pid_does_not_wait_for_an_unrelated_process() {
    let fixture = Fixture::new("zip");
    let mut plan = fixture.plan.clone();
    let mut identity = parent_identity(std::process::id());
    identity["startToken"] = json!(identity["startToken"].as_u64().unwrap() + 1);
    plan["parentProcess"] = identity;
    plan["waitTimeoutSeconds"] = json!(1);
    fs::write(
        fixture.work.join("plan.json"),
        serde_json::to_vec(&plan).unwrap(),
    )
    .unwrap();
    assert_success(&fixture.apply());
    assert_eq!(fixture.result()["installation"], "installed");
}

#[test]
fn concurrent_helpers_commit_the_same_operation_only_once() {
    let mut fixture = Fixture::new("zip");
    let parent = waiting_parent(&mut fixture);
    let first = ChildGuard::spawn(&mut fixture.command());
    let second = ChildGuard::spawn(&mut fixture.command());
    wait_until(|| {
        fs::read_to_string(fixture.work.join("helper.log"))
            .is_ok_and(|log| log.contains("Waiting for parent"))
    });
    fs::write(fixture.root.path().join("parent-exit"), b"exit").unwrap();
    assert_success(&parent.finish());
    let first = first.finish();
    let second = second.finish();
    assert!(first.status.success() || second.status.success());
    for output in [&first, &second] {
        if !output.status.success() {
            assert_failure(output, "Installation operation is in use");
        }
    }
    let log = fs::read_to_string(fixture.work.join("helper.log")).unwrap();
    assert_eq!(log.matches("Installation committed").count(), 1);
    assert_eq!(fixture.result()["installation"], "installed");
}

#[test]
fn recovery_does_not_overwrite_an_operation_that_is_still_reporting_its_result() {
    let fixture = Fixture::new("zip");
    fixture.journal("prepared");
    let execution = OpenOptions::new()
        .read(true)
        .write(true)
        .create_new(true)
        .open(fixture.work.join("operation.lock"))
        .unwrap();
    execution.try_lock().unwrap();
    assert_failure(&fixture.recover(), "Installation operation is in use");
    assert!(fixture.state.join("current.json").exists());
    assert!(!fixture.work.join("result.json").exists());
    drop(execution);
    assert_success(&fixture.recover());
}

#[cfg(target_os = "macos")]
#[test]
fn apply_entry_recovers_the_same_interrupted_operation_before_requiring_its_package() {
    let fixture = Fixture::new("zip");
    fixture.journal("oldMoved");
    fs::rename(&fixture.install, &fixture.backup).unwrap();
    fs::remove_file(fixture.work.join("payload")).unwrap();
    assert_failure(&fixture.apply(), "interrupted update");
    fixture.assert_old();
    assert_eq!(fixture.result()["installation"], "restored");
}

#[test]
fn existing_unowned_staging_is_not_cleaned() {
    let fixture = Fixture::new("zip");
    fs::create_dir(&fixture.staging).unwrap();
    fs::write(fixture.staging.join("unknown.txt"), b"keep me").unwrap();
    assert_failure(&fixture.apply(), "Unowned staging");
    fixture.assert_old();
    assert_eq!(
        fs::read(fixture.staging.join("unknown.txt")).unwrap(),
        b"keep me"
    );
}

#[test]
fn helper_cannot_replace_the_installation_it_is_running_from() {
    let mut fixture = Fixture::new("zip");
    let name = if cfg!(windows) {
        "misplaced-helper.exe"
    } else {
        "misplaced-helper"
    };
    let helper = fixture.install.join(name);
    fs::copy(crate::helper(), &helper).unwrap();
    if cfg!(windows) {
        fixture.plan["installDirectory"] = json!(fixture.install.to_string_lossy().to_uppercase());
        fixture.save_plan();
    }
    assert_failure(
        &run(Command::new(helper)
            .arg("apply")
            .arg("--plan")
            .arg(fixture.work.join("plan.json"))),
        "outside all replaceable",
    );
    fixture.assert_old();
}

#[test]
fn an_archive_inside_the_installation_is_rejected_even_through_a_path_alias() {
    let mut fixture = Fixture::new("zip");
    let package = fixture.install.join("misplaced-payload");
    fs::copy(fixture.work.join("payload"), &package).unwrap();
    fixture.plan["package"]["path"] = json!(package);
    if cfg!(windows) {
        fixture.plan["installDirectory"] = json!(fixture.install.to_string_lossy().to_uppercase());
    }
    fixture.save_plan();
    assert_failure(&fixture.apply(), "package inside the install directory");
    fixture.assert_old();
}

#[test]
fn active_shared_or_exclusive_lock_prevents_installation_without_terminating_its_owner() {
    for shared in [true, false] {
        let fixture = Fixture::new("zip");
        let file = OpenOptions::new()
            .read(true)
            .write(true)
            .create_new(true)
            .open(fixture.state.join("install.lock"))
            .unwrap();
        if shared {
            file.try_lock_shared().unwrap();
        } else {
            file.try_lock().unwrap();
        }
        assert_failure(&fixture.apply(), "Installation is in use");
        fixture.assert_old();
        assert_eq!(fixture.result()["installation"], "busy");
        drop(file);
        assert_success(&fixture.apply());
    }
}

#[test]
fn successful_restart_runs_the_new_executable_after_releasing_the_install_lock() {
    for restart in [false, true] {
        let mut fixture = Fixture::new("zip");
        fixture.package(&entries("2.0.0", &fs::read(probe()).unwrap()));
        fixture.plan["restart"] = json!({"entryPoint": entry_point(), "arguments": []});
        fixture.save_plan();
        assert_success(&fixture.prepare());
        let plan_before = fs::read(fixture.work.join("plan.json")).unwrap();
        let mut command = fixture.command();
        if !restart {
            command.arg("--no-restart");
        }
        assert_success(&run(&mut command));
        assert_eq!(
            plan_before,
            fs::read(fixture.work.join("plan.json")).unwrap()
        );
        if !restart {
            assert_eq!(fixture.result()["installation"], "installed");
            assert_eq!(fixture.result()["restart"], "notRequested");
            assert!(!fixture.root.path().join("restarted.txt").exists());
            assert_success(&fixture.apply());
            assert!(!fixture.root.path().join("restarted.txt").exists());
            continue;
        }
        wait_until(|| fixture.root.path().join("restarted.txt").is_file());
        assert_eq!(
            fs::read(fixture.root.path().join("restarted.txt")).unwrap(),
            b"2.0.0"
        );
        assert_eq!(fixture.result()["restart"], "started");
    }
}

/// 终态清理可以与运行实例共存，操作互斥与目录身份仍是清理的必要条件。
#[test]
fn terminal_cleanup_coexists_with_application_lease_and_preserves_unfinished_work() {
    for phase in ["committed", "rolledBack", "prepared"] {
        #[cfg(not(target_os = "macos"))]
        let fixture = interrupted_files(
            if phase == "committed" { 4 } else { 0 },
            phase == "committed",
        );
        #[cfg(target_os = "macos")]
        let fixture = {
            let f = Fixture::new("zip");
            assert_success(&f.prepare());
            f.journal(phase);
            if phase == "committed" {
                fs::rename(&f.install, &f.backup).unwrap();
                fs::rename(&f.staging, &f.install).unwrap();
            }
            f
        };
        let path = fixture.state.join("current.json");
        let mut journal: Value = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
        journal["phase"] = json!(phase);
        if phase == "rolledBack" {
            journal["rollbackInstallation"] = json!("unchanged");
        }
        journal["plan"]["parentProcess"] = parent_identity(std::process::id());
        journal["plan"]["waitTimeoutSeconds"] = json!(1);
        let saved = serde_json::to_vec(&journal).unwrap();
        fs::write(&path, &saved).unwrap();
        let lease = OpenOptions::new()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .open(fixture.state.join("install.lock"))
            .unwrap();
        lease.try_lock_shared().unwrap();
        if phase == "prepared" {
            assert_eq!(fixture.recover().status.code(), Some(4));
            assert_eq!(saved, fs::read(&path).unwrap());
            assert!(fixture.staging.exists());
            continue;
        }
        let operation = OpenOptions::new()
            .read(true)
            .write(true)
            .open(fixture.work.join("operation.lock"))
            .unwrap();
        operation.try_lock().unwrap();
        assert_eq!(fixture.recover().status.code(), Some(4));
        assert_eq!(saved, fs::read(&path).unwrap());
        drop(operation);
        journal["oldDirectoryId"] = json!("unknown");
        journal["newDirectoryId"] = json!("unknown");
        fs::write(&path, serde_json::to_vec(&journal).unwrap()).unwrap();
        assert_eq!(fixture.recover().status.code(), Some(2));
        assert!(path.exists());
        fs::remove_file(fixture.work.join("result.json")).unwrap();
        fs::write(&path, &saved).unwrap();
        assert_success(&fixture.recover());
        assert!(!path.exists() && !fixture.staging.exists() && !fixture.backup.exists());
        assert_eq!(
            fs::read(fixture.install.join("version.txt")).unwrap(),
            if phase == "committed" {
                b"2.0.0"
            } else {
                b"1.0.0"
            }
        );
    }
}

#[cfg(not(target_os = "macos"))]
#[test]
fn restart_failure_does_not_roll_back_a_committed_installation() {
    let mut fixture = Fixture::new("zip");
    fixture.package(&entries(
        "2.0.0",
        b"#!/vernext-test-interpreter-that-does-not-exist\n",
    ));
    fixture.plan["restart"] = json!({"entryPoint": entry_point(), "arguments": []});
    fixture.save_plan();
    let output = fixture.apply();
    assert_eq!(
        output.status.code(),
        Some(3),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert_eq!(fixture.result()["installation"], "installed");
    assert_eq!(fixture.result()["restart"], "failed");
    assert_eq!(
        fs::read(fixture.install.join("version.txt")).unwrap(),
        b"2.0.0"
    );
}

#[cfg(windows)]
#[test]
fn windows_reserved_names_and_case_aliases_are_rejected() {
    for name in [
        "NUL.txt",
        "trailing. ",
        "stream:alternate",
        "VERSION.TXT",
        "COM1",
    ] {
        let mut fixture = Fixture::new("tar.gz");
        let mut files = entries("2.0.0", b"new");
        files.push(Entry::file(name, b"bad", 0o644));
        fixture.package(&files);
        assert!(!fixture.apply().status.success(), "Accepted {name}");
        fixture.assert_old();
    }
}

#[cfg(windows)]
#[test]
fn windows_file_occupation_leaves_the_old_installation_usable() {
    use std::os::windows::fs::OpenOptionsExt;
    let fixture = Fixture::new("zip");
    let occupied = OpenOptions::new()
        .read(true)
        .share_mode(1)
        .open(fixture.install.join(entry_point()))
        .unwrap();
    assert_failure(&fixture.apply(), "Cannot back up installed file");
    fixture.assert_old();
    assert!(!fixture.staging.exists());
    drop(occupied);
}

#[cfg(windows)]
#[test]
fn windows_readonly_program_files_are_cleaned_after_commit() {
    let fixture = Fixture::new("zip");
    let file = fixture.install.join("version.txt");
    let mut permissions = fs::metadata(&file).unwrap().permissions();
    permissions.set_readonly(true);
    fs::set_permissions(file, permissions).unwrap();
    assert_success(&fixture.apply());
    assert!(!fixture.backup.exists());
    assert_eq!(fixture.result()["warnings"], json!([]));
}

#[cfg(unix)]
#[test]
fn backup_cleanup_handles_readonly_directories_without_following_links_into_user_data() {
    use std::os::unix::fs::{PermissionsExt, symlink};
    let fixture = Fixture::new("tar.gz");
    let protected = fixture.install.join("readonly");
    fs::create_dir(&protected).unwrap();
    fs::write(protected.join("old-library"), b"obsolete").unwrap();
    let data = fixture.root.path().join("user-data/database");
    fs::set_permissions(&data, fs::Permissions::from_mode(0o400)).unwrap();
    symlink(&data, protected.join("external-link")).unwrap();
    fs::set_permissions(&protected, fs::Permissions::from_mode(0o555)).unwrap();
    assert_success(&fixture.apply());
    assert!(!fixture.backup.exists());
    assert_eq!(
        fs::metadata(&data).unwrap().permissions().mode() & 0o777,
        0o400
    );
    assert_eq!(fs::read(data).unwrap(), b"do not change");
}

#[cfg(unix)]
#[test]
fn unix_framework_links_and_readonly_directory_permissions_are_preserved() {
    use std::os::unix::fs::PermissionsExt;
    let mut fixture = Fixture::new("tar.gz");
    let mut files = entries("2.0.0", b"new");
    files.push(Entry::directory("Demo.framework/Versions/A", 0o555));
    files.push(Entry::file(
        "Demo.framework/Versions/A/Demo",
        b"framework",
        0o555,
    ));
    files.push(Entry::link("Demo.framework/Versions/Current", "A", false));
    files.push(Entry::link(
        "Demo.framework/Demo",
        "Versions/Current/Demo",
        false,
    ));
    fixture.package(&files);
    assert_success(&fixture.apply());
    assert_eq!(
        fs::read(fixture.install.join("Demo.framework/Demo")).unwrap(),
        b"framework"
    );
    let metadata = fs::metadata(fixture.install.join("Demo.framework/Versions/A")).unwrap();
    assert_eq!(metadata.permissions().mode() & 0o777, 0o555);
    // 受测新安装含只读目录；测试所有者恢复权限后让 TempDir 正常回收。
    fs::set_permissions(
        fixture.install.join("Demo.framework/Versions/A"),
        fs::Permissions::from_mode(0o755),
    )
    .unwrap();
}

#[cfg(unix)]
#[test]
fn escaped_broken_cyclic_or_parent_links_do_not_write_outside_staging() {
    for kind in ["escape", "absolute", "cycle", "broken", "parent"] {
        let mut fixture = Fixture::new("tar.gz");
        let mut files = entries("2.0.0", b"new");
        match kind {
            "escape" => files.push(Entry::link("bad", "../user-data", false)),
            "absolute" => files.push(Entry::link("bad", "/tmp", false)),
            "cycle" => {
                files.push(Entry::link("a", "b", false));
                files.push(Entry::link("b", "a", false));
            }
            "broken" => files.push(Entry::link("bad", "missing", false)),
            _ => {
                files.push(Entry::link("link", ".", false));
                files.push(Entry::file("link/injected", b"no", 0o644));
            }
        }
        fixture.package(&files);
        assert!(!fixture.apply().status.success(), "Accepted {kind}");
        fixture.assert_old();
        assert!(!fixture.staging.exists());
    }
}

#[cfg(unix)]
#[test]
fn transaction_root_symlinks_are_not_followed() {
    use std::os::unix::fs::symlink;
    let fixture = Fixture::new("zip");
    symlink(fixture.root.path().join("user-data"), &fixture.staging).unwrap();
    assert!(!fixture.apply().status.success());
    fixture.assert_old();
    assert!(
        fs::symlink_metadata(&fixture.staging)
            .unwrap()
            .file_type()
            .is_symlink()
    );
}

fn directory_id(path: &Path) -> String {
    #[cfg(windows)]
    {
        use std::os::windows::{fs::OpenOptionsExt, io::AsRawHandle};
        use windows_sys::Win32::Storage::FileSystem::{
            BY_HANDLE_FILE_INFORMATION, FILE_FLAG_BACKUP_SEMANTICS, GetFileInformationByHandle,
        };
        let file = OpenOptions::new()
            .read(true)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(path)
            .unwrap();
        let mut info = BY_HANDLE_FILE_INFORMATION::default();
        if unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) } == 0 {
            panic!("Cannot identify transaction directory");
        }
        format!(
            "{}:{}:{}",
            info.dwVolumeSerialNumber, info.nFileIndexHigh, info.nFileIndexLow
        )
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        let info = fs::metadata(path).unwrap();
        format!("{}:{}", info.dev(), info.ino())
    }
}

#[cfg(not(target_os = "macos"))]
#[test]
fn preserves_existing_configuration_initializes_missing_files_and_retains_unlisted_files() {
    let mut fixture = Fixture::new("zip");
    fs::create_dir(fixture.install.join("logs")).unwrap();
    fs::write(fixture.install.join("logs/app.log"), b"log data").unwrap();
    fs::create_dir(fixture.install.join("data")).unwrap();
    fs::write(fixture.install.join("data/config.json"), b"local settings").unwrap();
    fs::write(fixture.install.join("overwrite.json"), b"old settings").unwrap();
    let mut files = entries("2.0.0", b"new");
    files.extend([
        Entry::file("data/config.json", b"package defaults", 0o644),
        Entry::file("data/new.json", b"initial settings", 0o644),
        Entry::file("overwrite.json", b"new settings", 0o644),
    ]);
    fixture.plan["preservePaths"] = json!(["data/"]);
    fixture.package(&files);
    assert_success(&fixture.prepare());
    // 准备后、应用退出前保存的配置必须保留。
    fs::write(fixture.install.join("data/config.json"), b"latest settings").unwrap();
    assert_success(&fixture.apply());
    assert_eq!(
        fs::read(fixture.install.join("data/config.json")).unwrap(),
        b"latest settings"
    );
    assert_eq!(
        fs::read(fixture.install.join("data/new.json")).unwrap(),
        b"initial settings"
    );
    assert_eq!(
        fs::read(fixture.install.join("overwrite.json")).unwrap(),
        b"new settings"
    );
    assert_eq!(
        fs::read(fixture.install.join("logs/app.log")).unwrap(),
        b"log data"
    );
    assert!(fixture.install.join("obsolete.txt").exists());
}

#[cfg(not(target_os = "macos"))]
#[test]
fn reserved_state_and_type_conflicts_leave_the_installation_intact() {
    for path in [".vernext/current.json", "obsolete.txt/child"] {
        let mut fixture = Fixture::new("zip");
        let mut files = entries("2.0.0", b"new");
        files.push(Entry::file(path, b"conflict", 0o644));
        fixture.package(&files);
        assert!(!fixture.apply().status.success());
        fixture.assert_old();
    }
}

#[test]
fn rejects_staged_content_changes_after_preparation() {
    let fixture = Fixture::new("zip");
    assert_success(&fixture.prepare());
    fs::write(fixture.staging.join("version.txt"), b"tampered").unwrap();
    assert_failure(&fixture.apply(), "Prepared files changed");
    fixture.assert_old();
}

// 手工在每个 rename 边界中断，真实调用 recover 入口；不依赖生产代码的测试开关。
#[cfg(not(target_os = "macos"))]
fn interrupted_files(step: usize, committed: bool) -> Fixture {
    let fixture = Fixture::new("zip");
    assert_success(&fixture.prepare());
    fs::create_dir(&fixture.backup).unwrap();
    fs::create_dir(fixture.staging.join("new-dir")).unwrap();
    fs::write(fixture.staging.join("new-dir/new.txt"), b"new data").unwrap();
    let changes = json!({
        "backupId": directory_id(&fixture.backup),
        "links": [],
        "changes": [
            {"path":"version.txt", "oldId":directory_id(&fixture.install.join("version.txt")), "newId":directory_id(&fixture.staging.join("version.txt"))},
            {"path":"new-dir", "oldId":null, "newId":directory_id(&fixture.staging.join("new-dir"))}
        ]
    });
    fs::write(
        fixture.work.join("files.json"),
        serde_json::to_vec(&changes).unwrap(),
    )
    .unwrap();
    fixture.write_journal(if committed { "committed" } else { "prepared" }, true);
    if step >= 1 {
        fs::rename(
            fixture.install.join("version.txt"),
            fixture.backup.join("0"),
        )
        .unwrap();
    }
    if step >= 2 {
        fs::rename(
            fixture.staging.join("version.txt"),
            fixture.install.join("version.txt"),
        )
        .unwrap();
    }
    if step >= 3 {
        fs::rename(
            fixture.staging.join("new-dir"),
            fixture.install.join("new-dir"),
        )
        .unwrap();
    }
    fixture
}

#[cfg(not(target_os = "macos"))]
#[test]
fn every_file_move_boundary_can_restore_without_the_original_plan_or_archive() {
    for step in 0..=3 {
        let fixture = interrupted_files(step, false);
        fs::remove_file(fixture.work.join("payload")).unwrap();
        fs::remove_file(fixture.work.join("plan.json")).unwrap();
        // 让终态落盘后无法写结果，下一次恢复只能读取 journal 中的实际回滚状态。
        let blocker = fixture.work.join("result.json.tmp");
        fs::create_dir(&blocker).unwrap();
        assert_eq!(fixture.recover().status.code(), Some(5));
        fs::remove_dir(blocker).unwrap();
        assert!(!fixture.work.join("result.json").exists());
        assert_success(&fixture.recover());
        assert_eq!(
            fixture.result()["installation"],
            if step == 0 { "unchanged" } else { "restored" }
        );
        fixture.assert_old();
        assert!(!fixture.install.join("new-dir").exists());
        assert!(!fixture.backup.exists() && !fixture.staging.exists());
        assert_success(&fixture.recover());
    }
}

#[cfg(not(target_os = "macos"))]
#[test]
fn recovery_resumes_when_interrupted_between_returning_new_and_restoring_old_file() {
    let fixture = interrupted_files(3, false);
    fs::rename(
        fixture.install.join("new-dir"),
        fixture.staging.join("new-dir"),
    )
    .unwrap();
    fs::rename(
        fixture.install.join("version.txt"),
        fixture.staging.join("version.txt"),
    )
    .unwrap();
    assert_success(&fixture.recover());
    fixture.assert_old();
}

/// 同一暂存父目录的两个文件已移入目标，逆序恢复中断后，下一进程须重新取得写权限。
#[cfg(not(target_os = "macos"))]
#[test]
fn recovery_rechecks_shared_staging_parent_after_an_interruption() {
    #[cfg(unix)]
    use std::os::unix::fs::PermissionsExt;
    let mut fixture = Fixture::new("zip");
    let paths = ["lib/a", "lib/b"];
    fixture.package(&paths.map(|path| Entry::file(path, b"new", 0o644)));
    assert_success(&fixture.prepare());
    fs::create_dir(fixture.install.join("lib")).unwrap();
    fs::create_dir(&fixture.backup).unwrap();
    let changes = paths.map(|path| {
        fs::write(fixture.install.join(path), b"old").unwrap();
        json!({
            "path": path,
            "oldId": directory_id(&fixture.install.join(path)),
            "newId": directory_id(&fixture.staging.join(path))
        })
    });
    let record =
        json!({"backupId": directory_id(&fixture.backup), "links": [], "changes": changes});
    fs::write(
        fixture.work.join("files.json"),
        serde_json::to_vec(&record).unwrap(),
    )
    .unwrap();
    fixture.write_journal("prepared", true);
    for (index, path) in paths.iter().enumerate() {
        fs::rename(
            fixture.install.join(path),
            fixture.backup.join(index.to_string()),
        )
        .unwrap();
        fs::rename(fixture.staging.join(path), fixture.install.join(path)).unwrap();
    }
    // 阻止第一个文件移回，确保第二个文件已经还原，且未识别的内容与剩余备份都保留。
    let blocker = fixture.staging.join("lib/a");
    fs::write(&blocker, b"other").unwrap();
    assert_eq!(fixture.recover().status.code(), Some(2));
    assert_eq!(fs::read(&blocker).unwrap(), b"other");
    assert_eq!(fs::read(fixture.install.join("lib/b")).unwrap(), b"old");
    assert_eq!(fs::read(fixture.backup.join("0")).unwrap(), b"old");
    fs::remove_file(blocker).unwrap();
    #[cfg(unix)]
    fs::set_permissions(
        fixture.staging.join("lib"),
        fs::Permissions::from_mode(0o555),
    )
    .unwrap();
    assert_success(&fixture.recover());
    assert_eq!(fixture.result()["installation"], "restored");
    for path in paths {
        assert_eq!(fs::read(fixture.install.join(path)).unwrap(), b"old");
    }
    assert!(!fixture.backup.exists() && !fixture.staging.exists());
}

#[cfg(not(target_os = "macos"))]
#[test]
fn committed_file_update_finishes_partial_cleanup_without_rolling_back() {
    let fixture = interrupted_files(3, true);
    fs::remove_file(fixture.backup.join("0")).unwrap();
    assert_success(&fixture.recover());
    assert_eq!(
        fs::read(fixture.install.join("version.txt")).unwrap(),
        b"2.0.0"
    );
    assert!(fixture.install.join("obsolete.txt").exists());
    assert!(fixture.install.join("new-dir/new.txt").exists());
    assert!(!fixture.backup.exists());
}

#[cfg(not(target_os = "macos"))]
#[test]
fn recovery_keeps_unknown_replacement_and_owned_backup() {
    let fixture = interrupted_files(1, false);
    fs::write(fixture.install.join("version.txt"), b"unrelated data").unwrap();
    assert_eq!(fixture.recover().status.code(), Some(2));
    assert_eq!(
        fs::read(fixture.install.join("version.txt")).unwrap(),
        b"unrelated data"
    );
    assert_eq!(fs::read(fixture.backup.join("0")).unwrap(), b"1.0.0");
    assert!(fixture.state.join("current.json").exists());
}

#[cfg(windows)]
#[test]
fn partial_file_update_rolls_back_when_a_later_file_is_locked() {
    use std::os::windows::fs::OpenOptionsExt;
    let fixture = Fixture::new("zip");
    let occupied = OpenOptions::new()
        .read(true)
        .share_mode(1)
        .open(fixture.install.join("version.txt"))
        .unwrap();
    assert_failure(&fixture.apply(), "Cannot back up installed file");
    assert_eq!(fixture.result()["installation"], "restored");
    fixture.assert_old();
    assert_eq!(
        fs::read(fixture.install.join(entry_point())).unwrap(),
        b"old executable"
    );
    drop(occupied);
}

#[cfg(target_os = "linux")]
#[test]
fn readonly_staged_directory_can_merge_into_an_existing_directory() {
    use std::os::unix::fs::PermissionsExt;
    let mut fixture = Fixture::new("tar.gz");
    fs::create_dir(fixture.install.join("lib")).unwrap();
    fs::set_permissions(
        fixture.install.join("lib"),
        fs::Permissions::from_mode(0o750),
    )
    .unwrap();
    fs::write(fixture.install.join("lib/app.so"), b"old library").unwrap();
    let mut files = entries("2.0.0", b"new");
    files.push(Entry::directory("lib", 0o555));
    files.push(Entry::file("lib/app.so", b"new library", 0o555));
    files.push(Entry::file("lib/extra.so", b"extra library", 0o555));
    fixture.package(&files);
    assert_success(&fixture.apply());
    assert_eq!(
        fs::read(fixture.install.join("lib/app.so")).unwrap(),
        b"new library"
    );
    assert_eq!(
        fs::read(fixture.install.join("lib/extra.so")).unwrap(),
        b"extra library"
    );
    assert_eq!(
        fs::metadata(fixture.install.join("lib"))
            .unwrap()
            .permissions()
            .mode()
            & 0o777,
        0o750
    );
}

#[cfg(target_os = "linux")]
#[test]
fn preserved_external_link_cannot_redirect_an_installed_archive_link() {
    use std::os::unix::fs::symlink;
    let mut fixture = Fixture::new("tar.gz");
    symlink(
        fixture.root.path().join("user-data/database"),
        fixture.install.join("config"),
    )
    .unwrap();
    fixture.plan["preservePaths"] = json!(["config"]);
    let mut files = entries("2.0.0", b"new");
    files.push(Entry::file("config", b"defaults", 0o644));
    files.push(Entry::link("alias", "config", false));
    fixture.package(&files);
    assert_failure(&fixture.apply(), "link escapes");
    fixture.assert_old();
    assert!(!fixture.install.join("alias").exists());
    assert!(
        fs::symlink_metadata(fixture.install.join("config"))
            .unwrap()
            .file_type()
            .is_symlink()
    );
}

/// 新子树只记录一次移动，链接按路径分段排序，不沿目录链接重复登记其后代。
#[cfg(target_os = "linux")]
#[test]
fn new_subtree_link_resolves_to_preserved_local_file() {
    let mut fixture = Fixture::new("tar.gz");
    fs::write(fixture.install.join("config"), b"local").unwrap();
    fixture.plan["preservePaths"] = json!(["config"]);
    fixture.package(&[
        Entry::file("config", b"default", 0o644),
        Entry::link("new/deep-alias", "deep", false),
        Entry::link("new/deep/z", "../../config", false),
        Entry::link("new/deep/alias", "../../config", false),
    ]);
    assert_success(&fixture.apply());
    assert_eq!(
        fs::read(fixture.install.join("new/deep/alias")).unwrap(),
        b"local"
    );
    let record: Value =
        serde_json::from_slice(&fs::read(fixture.work.join("files.json")).unwrap()).unwrap();
    assert_eq!(record["changes"].as_array().unwrap().len(), 1);
    assert_eq!(record["changes"][0]["path"], "new");
    assert_eq!(
        record["links"],
        json!(["new/deep/alias", "new/deep/z", "new/deep-alias"])
    );
}

/// 分别验证整体移动的新增子树和保留规则直接跳过的归档链接，合并后均不可解析到事务目录。
#[cfg(target_os = "linux")]
#[test]
fn nested_and_preserved_archive_links_are_checked_after_merging() {
    use std::os::unix::fs::symlink;
    for link in ["new/deep/alias", "config"] {
        let mut fixture = Fixture::new("tar.gz");
        let config = fixture.install.join("config");
        symlink(fixture.work.join("payload"), &config).unwrap();
        fixture.plan["preservePaths"] = json!(["config"]);
        let mut files = entries("2.0.0", b"new");
        if link == "config" {
            files.push(Entry::link(link, "version.txt", false));
        } else {
            files.push(Entry::file("config", b"defaults", 0o644));
            files.push(Entry::link(link, "../../config", false));
        }
        fixture.package(&files);
        assert_success(&fixture.prepare());
        assert_failure(&fixture.apply(), "link escapes");
        assert_eq!(fixture.result()["installation"], "restored");
        fixture.assert_old();
        assert_eq!(
            fs::read_link(&config).unwrap(),
            fixture.work.join("payload")
        );
        assert!(!fixture.install.join("new").exists());
    }
}
