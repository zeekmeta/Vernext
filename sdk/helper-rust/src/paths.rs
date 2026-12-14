//! 派生目标所属的事务路径，维护锁、目录身份及受控文件操作。
//! 状态目录放在安装目录的父目录下，避免随安装目录一起被移动，并便于在同一文件系统内移动。
//! 安装锁协调参与租约的应用与更新器；操作锁保护单次 helper 及其结果，二者的释放时机不同。

use anyhow::{Context, Result, bail, ensure};
use serde::Serialize;
use serde_json::ser::{CharEscape, CompactFormatter, Formatter, Serializer};
use std::fs::{self, File, OpenOptions};
use std::io::{ErrorKind, Write};
use std::path::{Component, Path, PathBuf};
#[cfg(windows)]
use std::time::{Duration, Instant};

use crate::protocol::{MAX_JSON_BYTES, validate_operation_id};

pub(crate) struct InstallPaths {
    pub(crate) install: PathBuf,
    pub(crate) parent: PathBuf,
    pub(crate) state: PathBuf,
}

pub(crate) struct OperationPaths {
    pub(crate) work: PathBuf,
    pub(crate) staging: PathBuf,
    pub(crate) backup: PathBuf,
}

impl OperationPaths {
    pub(crate) fn lock(&self) -> Result<File> {
        let path = self.work.join("operation.lock");
        reject_link(&path)?;
        let file = OpenOptions::new()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .open(path)?;
        file.try_lock()
            .context("Installation operation is in use by another helper")?;
        Ok(file)
    }
}

impl InstallPaths {
    pub(crate) fn resolve(install: &Path) -> Result<Self> {
        ensure!(install.is_absolute(), "Install directory must be absolute.");
        ensure!(
            !install
                .components()
                .any(|p| matches!(p, Component::ParentDir)),
            "Install path must not contain parent segments."
        );
        let name = install
            .file_name()
            .and_then(|n| n.to_str())
            .context("Install directory must have a UTF-8 name, not a filesystem root")?;
        relative_path(Path::new(name))?;
        // 恢复时 install 可能不存在；只规范化仍存在的父目录。
        let parent = install
            .parent()
            .context("Missing install parent")?
            .canonicalize()?;
        let install = parent.join(name);
        reject_link(&install)?;
        let state = if cfg!(target_os = "macos") {
            parent.join(format!(".{name}.vernext-update"))
        } else {
            install.join(".vernext")
        };
        reject_link(&state)?;
        Ok(Self {
            install,
            parent,
            state,
        })
    }

    pub(crate) fn operation(&self, id: &str) -> Result<OperationPaths> {
        validate_operation_id(id)?;
        Ok(OperationPaths {
            work: self.state.join(id),
            staging: self.state.join(id).join(if cfg!(target_os = "macos") {
                "staged.app"
            } else {
                "staged"
            }),
            backup: self.state.join(id).join("backup"),
        })
    }

    pub(crate) fn lock(&self, exclusive: bool) -> Result<File> {
        create_private_directory(&self.state)?;
        let path = self.state.join("install.lock");
        reject_link(&path)?;
        let file = OpenOptions::new()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .open(&path)?;
        // 终态清理只持共享安装锁，不与运行中的应用冲突；文件替换与回滚仍需独占。
        if exclusive {
            file.try_lock()
        } else {
            file.try_lock_shared()
        }
        .context("Installation is in use by another application or updater")?;
        // 锁文件不删除；替换锁文件会让仍持有旧文件的进程失去互斥。
        Ok(file)
    }

    pub(crate) fn journal(&self) -> PathBuf {
        self.state.join("current.json")
    }

    pub(crate) fn remove_owned_directory(
        &self,
        operation: &OperationPaths,
        path: &Path,
    ) -> Result<()> {
        ensure!(
            path == operation.staging || path == operation.backup,
            "Not an owned transaction directory."
        );
        ensure!(
            path.parent() == Some(operation.work.as_path()),
            "Transaction directory escaped the operation directory."
        );
        reject_link(path)?;
        if exists(path)? {
            make_owned_tree_removable(path)?;
            fs::remove_dir_all(path)
                .with_context(|| format!("Failed to remove '{}'", path.display()))?;
            sync_directory(&operation.work)?;
        }
        Ok(())
    }
}

fn make_owned_tree_removable(root: &Path) -> Result<()> {
    let mut pending = vec![root.to_path_buf()];
    while let Some(path) = pending.pop() {
        let metadata = fs::symlink_metadata(&path)?;
        // 包中可以有内部链接；清理绝不沿链接更改目标权限。
        if is_link(&metadata) {
            continue;
        }
        #[cfg(unix)]
        if metadata.is_dir() {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(
                &path,
                fs::Permissions::from_mode(metadata.permissions().mode() | 0o700),
            )?;
        }
        #[cfg(windows)]
        if metadata.permissions().readonly() {
            use std::os::windows::{ffi::OsStrExt, fs::MetadataExt};
            use windows_sys::Win32::Storage::FileSystem::{
                FILE_ATTRIBUTE_READONLY, SetFileAttributesW,
            };
            let wide: Vec<_> = path.as_os_str().encode_wide().chain(Some(0)).collect();
            if unsafe {
                SetFileAttributesW(
                    wide.as_ptr(),
                    metadata.file_attributes() & !FILE_ATTRIBUTE_READONLY,
                )
            } == 0
            {
                return Err(std::io::Error::last_os_error())
                    .context("Cannot clear the owned file's read-only attribute");
            }
        }
        if metadata.is_dir() {
            for entry in fs::read_dir(&path)? {
                pending.push(entry?.path());
            }
        }
    }
    Ok(())
}

pub(crate) fn relative_path(path: &Path) -> Result<PathBuf> {
    let text = path.to_str().context("Archive paths must be UTF-8")?;
    ensure!(
        !text.contains(['\\', ':', '\0']),
        "Invalid archive path '{}'.",
        path.display()
    );
    let mut result = PathBuf::new();
    for part in path.components() {
        match part {
            Component::Normal(name) => {
                #[cfg(windows)]
                validate_windows_name(name.to_str().context("Invalid Windows file name")?)?;
                result.push(name);
            }
            Component::CurDir => {}
            _ => bail!(
                "Archive path '{}' must stay relative and contain no parent segments.",
                path.display()
            ),
        }
    }
    ensure!(
        !result.as_os_str().is_empty(),
        "Relative path must not be empty."
    );
    Ok(result)
}

/// 归档、重启入口与持久化文件计划共用安装路径边界。
pub(crate) fn install_relative(path: &Path) -> Result<PathBuf> {
    let path = relative_path(path)?;
    if !cfg!(target_os = "macos") {
        let first = path
            .iter()
            .next()
            .and_then(|s| s.to_str())
            .context("Invalid installation path")?;
        let reserved = if cfg!(windows) {
            first.eq_ignore_ascii_case(".vernext")
        } else {
            first == ".vernext"
        };
        ensure!(!reserved, "The update working directory is reserved.");
    }
    Ok(path)
}

#[cfg(windows)]
fn validate_windows_name(name: &str) -> Result<()> {
    ensure!(
        !name.ends_with(['.', ' '])
            && !name
                .chars()
                .any(|c| c.is_control() || "<>\"|?*".contains(c)),
        "Invalid Windows file name '{name}'."
    );
    let stem = name
        .split('.')
        .next()
        .unwrap_or_default()
        .to_ascii_uppercase();
    let reserved = matches!(
        stem.as_str(),
        "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$"
    ) || ["COM", "LPT"].iter().any(|p| {
        stem.strip_prefix(p).is_some_and(|n| {
            matches!(
                n,
                "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³"
            )
        })
    });
    ensure!(!reserved, "Reserved Windows file name '{name}'.");
    Ok(())
}

pub(crate) fn reject_link(path: &Path) -> Result<()> {
    match fs::symlink_metadata(path) {
        Ok(metadata) => reject_link_metadata(path, &metadata),
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(()),
        Err(error) => Err(error).with_context(|| format!("Cannot inspect '{}'", path.display())),
    }
}

/// 使用本次不跟随链接读取的元数据，Windows 同时排除其他类型的重解析点。
pub(crate) fn reject_link_metadata(path: &Path, metadata: &fs::Metadata) -> Result<()> {
    ensure!(
        !is_link(metadata),
        "Path '{}' must not be a symlink or reparse point.",
        path.display()
    );
    Ok(())
}

fn is_link(metadata: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        metadata.file_type().is_symlink() || metadata.file_attributes() & 0x400 != 0
    }
    #[cfg(unix)]
    {
        metadata.file_type().is_symlink()
    }
}

pub(crate) fn exists(path: &Path) -> Result<bool> {
    match fs::symlink_metadata(path) {
        Ok(_) => Ok(true),
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(false),
        Err(error) => Err(error.into()),
    }
}

pub(crate) fn require_regular_file(path: &Path) -> Result<()> {
    reject_link(path)?;
    ensure!(
        fs::metadata(path)?.is_file(),
        "'{}' must be a regular file.",
        path.display()
    );
    Ok(())
}

pub(crate) fn create_private_directory(path: &Path) -> Result<()> {
    reject_link(path)?;
    #[cfg(unix)]
    let builder = {
        use std::os::unix::fs::DirBuilderExt;
        let mut builder = fs::DirBuilder::new();
        builder.mode(0o700);
        builder
    };
    #[cfg(not(unix))]
    let builder = fs::DirBuilder::new();
    match builder.create(path) {
        Ok(()) => Ok(()),
        Err(error) if error.kind() == ErrorKind::AlreadyExists && path.is_dir() => Ok(()),
        Err(error) => Err(error).with_context(|| format!("Cannot create '{}'", path.display())),
    }
}

/// 整体替换的 bundle 即使不请求重启，也必须包含可执行的主程序。
pub(crate) fn verify_staged(root: &Path, entry: Option<&Path>) -> Result<()> {
    if let Some(relative) = entry {
        return verify_entry(root, relative).map(drop);
    }
    #[cfg(target_os = "macos")]
    if root.extension().is_some_and(|e| e == "app") {
        verify_bundle(root, None)?;
    }
    Ok(())
}

pub(crate) fn verify_entry(root: &Path, relative: &Path) -> Result<PathBuf> {
    #[cfg(target_os = "macos")]
    if root.extension().is_some_and(|e| e == "app") {
        return verify_bundle(root, Some(relative));
    }
    require_executable(root, &relative_path(relative)?)
}

#[cfg(any(target_os = "macos", test))]
fn verify_bundle(root: &Path, entry: Option<&Path>) -> Result<PathBuf> {
    let plist = require_owned_file(root, Path::new("Contents/Info.plist"))?;
    let info = plist::Value::from_file(plist)?;
    let executable = info
        .as_dictionary()
        .and_then(|d| d.get("CFBundleExecutable"))
        .and_then(plist::Value::as_string)
        .context("CFBundleExecutable must be a string.")?;
    ensure!(
        !executable.trim().is_empty() && !executable.contains('/'),
        "Invalid CFBundleExecutable."
    );
    let main = Path::new("Contents/MacOS").join(relative_path(Path::new(executable))?);
    if let Some(relative) = entry {
        ensure!(
            relative_path(relative)? == main,
            "Entry point does not match CFBundleExecutable."
        );
    }
    require_executable(root, &main)
}

fn require_executable(root: &Path, relative: &Path) -> Result<PathBuf> {
    let entry = require_owned_file(root, relative)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        ensure!(
            fs::metadata(&entry)?.permissions().mode() & 0o111 != 0,
            "Application entry point is not executable."
        );
    }
    Ok(entry)
}

fn require_owned_file(root: &Path, relative: &Path) -> Result<PathBuf> {
    reject_link(root)?;
    let mut path = root.to_path_buf();
    for segment in relative.components() {
        path.push(segment);
        reject_link(&path)?;
    }
    require_regular_file(&path)?;
    Ok(path)
}

/// 对齐 System.Text.Json 默认字符串转义，包括 HTML 敏感字符和非 BMP 字符的 UTF-16 代理对。
struct ProtocolFormatter;

impl Formatter for ProtocolFormatter {
    fn write_string_fragment<W: ?Sized + Write>(
        &mut self,
        writer: &mut W,
        fragment: &str,
    ) -> std::io::Result<()> {
        let mut start = 0;
        for (index, ch) in fragment.char_indices() {
            if ch <= '~' && !matches!(ch, '&' | '\'' | '+' | '<' | '>' | '\x60') {
                continue;
            }
            writer.write_all(&fragment.as_bytes()[start..index])?;
            for unit in ch.encode_utf16(&mut [0; 2]) {
                write!(writer, "\\u{unit:04X}")?;
            }
            start = index + ch.len_utf8();
        }
        writer.write_all(&fragment.as_bytes()[start..])
    }

    fn write_char_escape<W: ?Sized + Write>(
        &mut self,
        writer: &mut W,
        escape: CharEscape,
    ) -> std::io::Result<()> {
        match escape {
            CharEscape::Quote => writer.write_all(br"\u0022"),
            CharEscape::AsciiControl(byte) => write!(writer, "\\u{byte:04X}"),
            other => CompactFormatter.write_char_escape(writer, other),
        }
    }
}

/// 预检与写入使用相同的紧凑 JSON 字节，不附加换行。
pub(crate) fn json_bytes(value: &impl Serialize) -> Result<Vec<u8>> {
    let mut bytes = Vec::new();
    value.serialize(&mut Serializer::with_formatter(
        &mut bytes,
        ProtocolFormatter,
    ))?;
    Ok(bytes)
}

pub(crate) fn write_json(path: &Path, value: &impl Serialize) -> Result<()> {
    write_json_bytes(path, &json_bytes(value)?)
}

pub(crate) fn write_json_bytes(path: &Path, bytes: &[u8]) -> Result<()> {
    let limit = if path.file_name().is_some_and(|name| name == "files.json") {
        crate::files::MAX_RECORD_BYTES
    } else {
        MAX_JSON_BYTES
    };
    ensure!(
        bytes.len() as u64 <= limit,
        "Transaction record is too large."
    );
    reject_link(path)?;
    let temporary = path.with_extension("json.tmp");
    reject_link(&temporary)?;
    {
        let mut file = OpenOptions::new()
            .write(true)
            .create(true)
            .truncate(true)
            .open(&temporary)?;
        file.write_all(bytes)?;
        file.sync_all().context("Cannot flush transaction record")?;
    }
    replace_file(&temporary, path)?;
    sync_directory(path.parent().context("Missing JSON parent")?)
}

/// Windows 读句柄或扫描进程可能短暂阻止重命名。只重试移动本身，保留最后一次系统错误。
#[cfg(windows)]
fn retry_windows_io(mut op: impl FnMut() -> std::io::Result<()>) -> Result<()> {
    let start = Instant::now();
    let mut retries = 0;
    loop {
        let error = match op() {
            Err(error) if matches!(error.raw_os_error(), Some(5 | 32 | 33)) => error,
            result => return result.map_err(Into::into),
        };
        let elapsed = start.elapsed();
        let remaining = Duration::from_secs(2).saturating_sub(elapsed);
        if remaining.is_zero() {
            if retries == 0 {
                return Err(error.into());
            }
            return Err(error)
                .with_context(|| format!("{retries} retries in {} ms", elapsed.as_millis()));
        }
        std::thread::sleep(remaining.min(Duration::from_millis(50)));
        retries += 1;
    }
}

#[cfg(windows)]
fn replace_file(source: &Path, destination: &Path) -> Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::{
        MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH, MoveFileExW,
    };
    let source: Vec<u16> = source.as_os_str().encode_wide().chain(Some(0)).collect();
    let destination: Vec<u16> = destination
        .as_os_str()
        .encode_wide()
        .chain(Some(0))
        .collect();
    retry_windows_io(|| {
        let moved = unsafe {
            MoveFileExW(
                source.as_ptr(),
                destination.as_ptr(),
                MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
            )
        };
        if moved == 0 {
            return Err(std::io::Error::last_os_error());
        }
        Ok(())
    })
    .context("Cannot replace transaction record")
}

#[cfg(unix)]
fn replace_file(source: &Path, destination: &Path) -> Result<()> {
    fs::rename(source, destination).context("Cannot replace transaction record")
}

pub(crate) fn sync_directory(path: &Path) -> Result<()> {
    #[cfg(unix)]
    File::open(path)?.sync_all()?;
    #[cfg(windows)]
    let _ = path;
    Ok(())
}

pub(crate) fn move_directory(source: &Path, destination: &Path) -> Result<()> {
    #[cfg(windows)]
    {
        retry_windows_io(|| fs::rename(source, destination))
    }
    #[cfg(not(windows))]
    fs::rename(source, destination).map_err(Into::into)
}

/// 目录的文件系统身份在重命名后保持不变，用于识别待恢复目录，不代表内容已通过签名验证。
pub(crate) fn directory_id(path: &Path) -> Result<String> {
    reject_link(path)?;
    ensure!(
        path.is_dir(),
        "Transaction directory is missing or is not a directory."
    );
    entry_id(path)
}

/// 文件与链接也按自身身份识别，恢复时不跟随链接或覆盖身份未知的文件。
pub(crate) fn entry_id(path: &Path) -> Result<String> {
    #[cfg(windows)]
    {
        use std::os::windows::{fs::OpenOptionsExt, io::AsRawHandle};
        use windows_sys::Win32::Storage::FileSystem::{
            BY_HANDLE_FILE_INFORMATION, FILE_FLAG_BACKUP_SEMANTICS, GetFileInformationByHandle,
        };
        reject_link(path)?;
        let file = OpenOptions::new()
            .read(true)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(path)?;
        let mut info = BY_HANDLE_FILE_INFORMATION::default();
        if unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) } == 0 {
            return Err(std::io::Error::last_os_error())
                .context("Cannot identify transaction directory");
        }
        Ok(format!(
            "{}:{}:{}",
            info.dwVolumeSerialNumber, info.nFileIndexHigh, info.nFileIndexLow
        ))
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        let info = fs::symlink_metadata(path)?;
        Ok(format!("{}:{}", info.dev(), info.ino()))
    }
}

#[cfg(all(test, windows))]
mod replace_tests {
    use super::*;
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{FILE_SHARE_DELETE, FILE_SHARE_READ};

    /// 按目录执行器探针的共享方式读取旧结果，释放句柄后应完成原子替换。
    #[test]
    fn replace_waits_for_result_reader() -> Result<()> {
        let temp = tempfile::tempdir()?;
        let target = temp.path().join("result.json");
        let source = target.with_extension("json.tmp");
        fs::write(&target, "requested")?;
        fs::write(&source, "started")?;
        let reader = OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_DELETE)
            .open(&target)?;
        let ready = std::sync::Barrier::new(2);
        std::thread::scope(|scope| {
            let replacement = scope.spawn(|| {
                ready.wait();
                replace_file(&source, &target)
            });
            ready.wait();
            std::thread::sleep(Duration::from_millis(150));
            assert!(!replacement.is_finished());
            assert_eq!(fs::read_to_string(&target)?, "requested");
            drop(reader);
            replacement.join().unwrap()
        })?;
        assert_eq!(fs::read_to_string(target)?, "started");
        assert!(!source.exists());
        Ok(())
    }

    /// 源文件缺失时保留系统错误 2，不等待共享冲突的重试周期。
    #[test]
    fn replace_rejects_missing_source_immediately() -> Result<()> {
        let temp = tempfile::tempdir()?;
        let target = temp.path().join("result.json");
        fs::write(&target, "requested")?;
        let start = Instant::now();
        let error = replace_file(&target.with_extension("json.tmp"), &target).unwrap_err();
        assert!(start.elapsed() < Duration::from_millis(300));
        let native = error.downcast_ref::<std::io::Error>().unwrap();
        assert_eq!(native.raw_os_error(), Some(2));
        assert_eq!(fs::read_to_string(target)?, "requested");
        Ok(())
    }
}

#[cfg(test)]
mod bundle_tests {
    use super::*;

    /// 所有宿主都用实际 plist 解析器和目录验证无重启计划，Unix 另查权限和逐段防链接。
    #[test]
    fn bundle_requires_its_own_executable_without_restart() -> Result<()> {
        let temp = tempfile::tempdir()?;
        let root = temp.path().join("Test.app");
        let contents = root.join("Contents");
        let plist = contents.join("Info.plist");
        let main = contents.join("MacOS/TestApp");
        fs::create_dir_all(main.parent().unwrap())?;
        assert!(verify_bundle(&root, None).is_err());
        #[cfg(not(target_os = "macos"))]
        verify_staged(&root, None)?;
        let metadata = |value: &str| {
            fs::write(
                &plist,
                format!(
                    "<plist version=\"1.0\"><dict><key>CFBundleExecutable</key>{value}</dict></plist>"
                ),
            )
        };
        metadata("<string>TestApp</string>")?;
        assert!(verify_bundle(&root, None).is_err());
        fs::write(&main, b"main")?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(&main, fs::Permissions::from_mode(0o644))?;
            assert!(verify_bundle(&root, None).is_err());
            fs::set_permissions(&main, fs::Permissions::from_mode(0o755))?;
        }
        let entry = Path::new("Contents/MacOS/TestApp");
        assert_eq!(verify_bundle(&root, None)?, main);
        assert_eq!(verify_bundle(&root, Some(entry))?, main);
        fs::copy(&main, contents.join("MacOS/42"))?;
        assert!(verify_bundle(&root, Some(Path::new("Contents/MacOS/42"))).is_err());
        for value in [
            "<integer>42</integer>",
            "<string></string>",
            "<string> </string>",
            "<string>..</string>",
            "<string>./TestApp</string>",
            "<string>TestApp/</string>",
            "<string>..\\TestApp</string>",
        ] {
            metadata(value)?;
            assert!(verify_bundle(&root, None).is_err(), "Accepted {value}");
        }
        #[cfg(unix)]
        {
            use std::os::unix::fs::symlink;
            metadata("<string>TestApp</string>")?;
            for path in [&plist, &main, &contents.join("MacOS"), &contents] {
                let moved = temp.path().join("external");
                fs::rename(path, &moved)?;
                symlink(&moved, path)?;
                assert!(verify_bundle(&root, None).is_err(), "Followed {path:?}");
                fs::remove_file(path)?;
                fs::rename(&moved, path)?;
            }
        }
        Ok(())
    }
}
