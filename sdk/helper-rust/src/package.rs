//! 复验完整归档并解压到新暂存目录，限制路径、链接、条目数量与展开字节数。

use anyhow::{Context, Result, bail, ensure};
use flate2::read::GzDecoder;
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Seek};
use std::path::{Component, Path, PathBuf};

use crate::paths::{install_relative, require_regular_file, sync_directory};
use crate::protocol::{ArchiveFormat, MAX_FILE_COUNT, Package, hex_digest};

const MAX_ENTRY_COUNT: usize = MAX_FILE_COUNT as usize * 4;
const MAX_PATH_BYTES: usize = 4096;

/// 校验大小与 SHA-256，返回已回到文件头的句柄；后续解压须消费同一句柄。
pub(crate) fn open_verified(package: &Package) -> Result<File> {
    require_regular_file(&package.path)?;
    let mut file = File::open(&package.path).context("Cannot open update package")?;
    ensure!(
        file.metadata()?.len() == package.size,
        "Package size mismatch."
    );
    let mut digest = Sha256::new();
    let mut input = (&mut file).take(package.size.saturating_add(1));
    let mut buffer = [0u8; 64 * 1024];
    let mut total = 0u64;
    loop {
        let read = input.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        total += read as u64;
        digest.update(&buffer[..read]);
    }
    ensure!(
        total == package.size,
        "Package size changed during validation."
    );
    ensure!(
        hex_digest(&digest.finalize()).eq_ignore_ascii_case(&package.sha256),
        "Package SHA256 mismatch."
    );
    // 解压复用同一文件句柄，不在校验后重新按路径打开另一个文件。
    file.rewind()?;
    Ok(file)
}

/// 消费已验证的归档句柄并创建全新暂存目录；失败后的事务清理由调用方负责。
pub(crate) fn extract(mut file: File, staging: &Path, package: &Package) -> Result<()> {
    crate::archive_limits::validate(&mut file, package)?;
    fs::create_dir(staging).context("Cannot create a fresh staging directory")?;
    let mut output = Extraction::new(staging, package);
    match package.format {
        ArchiveFormat::Zip => {
            let mut archive = zip::ZipArchive::new(file).context("Invalid ZIP archive")?;
            ensure!(
                archive.len() as u64 <= package.max_entries,
                "Archive contains too many entries."
            );
            for index in 0..archive.len() {
                let mut entry = archive.by_index(index).context("Invalid ZIP entry")?;
                let path = PathBuf::from(entry.name());
                let mode = entry.unix_mode();
                let kind = mode.unwrap_or(0) & 0o170000;
                if entry.is_dir() {
                    ensure!(
                        kind == 0 || kind == 0o040000,
                        "ZIP directory has an unsupported file type."
                    );
                    output.directory(&path, mode.unwrap_or(0o755))?;
                } else {
                    ensure!(
                        kind == 0 || kind == 0o100000,
                        "ZIP links and special files are not supported."
                    );
                    output.file(&path, mode.unwrap_or(0o644), &mut entry)?;
                }
            }
        }
        ArchiveFormat::TarGz => {
            let mut archive = tar::Archive::new(GzDecoder::new(file));
            for entry in archive.entries().context("Invalid tar.gz archive")? {
                let mut entry = entry.context("Invalid tar entry")?;
                let path = entry.path()?.into_owned();
                match entry.header().entry_type() {
                    tar::EntryType::Regular => {
                        let mode = entry.header().mode()?;
                        output.file(&path, mode, &mut entry)?;
                    }
                    tar::EntryType::Directory => {
                        ensure!(entry.size() == 0, "Directory entry must not contain data.");
                        output.directory(&path, entry.header().mode()?)?;
                    }
                    tar::EntryType::Symlink => {
                        ensure!(
                            entry.size() == 0,
                            "Symbolic link entry must not contain data."
                        );
                        let target = entry.link_name()?.context("Missing symbolic link target")?;
                        output.link(&path, &target)?;
                    }
                    _ => bail!("Hard links and special archive entries are not supported."),
                }
            }
            // 消费有限的 tar 填充并检查 gzip 尾部，不能在 tar 结束标记处漏掉 CRC 错误。
            let mut trailing = Vec::new();
            archive
                .into_inner()
                .take(64 * 1024 + 1)
                .read_to_end(&mut trailing)?;
            ensure!(
                trailing.len() <= 64 * 1024 && trailing.iter().all(|b| *b == 0),
                "Invalid tar padding."
            );
        }
    }
    output.finish()
}

/// 单次解压状态：显式条目、隐式父目录分别计数，链接与目录权限延迟到文件写完再处理。
/// 计数按实际读取更新，不能只相信压缩格式声明的原始大小。
struct Extraction<'a> {
    root: &'a Path,
    package: &'a Package,
    entries: HashSet<PathBuf>,
    directories: HashSet<PathBuf>,
    directory_modes: Vec<(PathBuf, u32)>,
    links: Vec<(PathBuf, PathBuf)>,
    root_mode: u32,
    files: u64,
    bytes: u64,
}

impl<'a> Extraction<'a> {
    fn new(root: &'a Path, package: &'a Package) -> Self {
        Self {
            root,
            package,
            entries: HashSet::new(),
            directories: HashSet::new(),
            directory_modes: Vec::new(),
            links: Vec::new(),
            root_mode: 0o755,
            files: 0,
            bytes: 0,
        }
    }

    fn record(&mut self, path: &Path) -> Result<PathBuf> {
        ensure!(
            path.as_os_str().len() <= MAX_PATH_BYTES,
            "Archive path is too long."
        );
        let path = install_relative(path)?;
        ensure!(
            (self.entries.len() as u64) < self.package.max_entries,
            "Archive contains too many entries."
        );
        ensure!(
            self.entries.insert(path.clone()),
            "Duplicate archive entry '{}'.",
            path.display()
        );
        Ok(path)
    }

    fn parents(&mut self, relative: &Path) -> Result<()> {
        let mut current = PathBuf::new();
        for part in relative.components() {
            current.push(part);
            if self.directories.insert(current.clone()) {
                ensure!(
                    self.directories.len() <= MAX_ENTRY_COUNT,
                    "Archive creates too many directories."
                );
                // 只复用本次按相同拼写创建的目录；大小写或文件系统别名碰撞由 create_dir 拒绝。
                fs::create_dir(self.root.join(&current)).with_context(|| {
                    format!("Conflicting archive directory '{}'", current.display())
                })?;
            }
        }
        Ok(())
    }

    fn directory(&mut self, path: &Path, mode: u32) -> Result<()> {
        if path == Path::new(".") {
            ensure!(
                self.entries.insert(PathBuf::from(".")),
                "Duplicate archive root."
            );
            self.root_mode = mode;
            return Ok(());
        }
        let relative = self.record(path)?;
        self.parents(&relative)?;
        self.directory_modes.push((relative, mode));
        Ok(())
    }

    fn file(&mut self, path: &Path, mode: u32, input: &mut impl Read) -> Result<()> {
        let relative = self.record(path)?;
        self.files += 1;
        ensure!(
            self.files <= self.package.max_entries,
            "Archive exceeds the file count limit."
        );
        self.parents(relative.parent().unwrap_or_else(|| Path::new("")))?;
        let target = self.root.join(relative);
        let mut output = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&target)
            .with_context(|| format!("Conflicting archive file '{}'", target.display()))?;
        let remaining = self.package.max_expanded_bytes - self.bytes;
        let copied = std::io::copy(&mut input.take(remaining.saturating_add(1)), &mut output)?;
        ensure!(
            copied <= remaining,
            "Archive exceeds the expanded size limit."
        );
        self.bytes += copied;
        set_mode(&target, mode)?;
        output.sync_all()?;
        Ok(())
    }

    fn link(&mut self, path: &Path, target: &Path) -> Result<()> {
        ensure!(
            cfg!(unix),
            "Symbolic links are supported only in Unix tar.gz distributions."
        );
        let relative = self.record(path)?;
        ensure!(
            target.as_os_str().len() <= MAX_PATH_BYTES,
            "Symbolic link target is too long."
        );
        let text = target
            .to_str()
            .context("Symbolic link target must be UTF-8")?;
        ensure!(
            !text.is_empty() && !text.contains(['\\', ':', '\0']),
            "Invalid symbolic link target."
        );
        let mut normalized = relative
            .parent()
            .unwrap_or_else(|| Path::new(""))
            .to_path_buf();
        for part in target.components() {
            match part {
                Component::Normal(part) => normalized.push(part),
                Component::CurDir => {}
                Component::ParentDir => {
                    ensure!(normalized.pop(), "Symbolic link escapes the archive root.")
                }
                _ => bail!("Symbolic link target must be relative."),
            }
        }
        self.parents(relative.parent().unwrap_or_else(|| Path::new("")))?;
        self.links.push((relative, target.to_path_buf()));
        Ok(())
    }

    fn finish(mut self) -> Result<()> {
        ensure!(self.files > 0, "Archive contains no regular files.");
        // 所有常规文件写完才建立链接；解压期间不经过任何归档链接写入。
        #[cfg(unix)]
        for (path, target) in &self.links {
            std::os::unix::fs::symlink(target, self.root.join(path))?;
        }
        let canonical_root = self.root.canonicalize()?;
        for (path, _) in &self.links {
            let destination = self
                .root
                .join(path)
                .canonicalize()
                .context("Broken or cyclic archive symbolic link")?;
            ensure!(
                destination.starts_with(&canonical_root),
                "Symbolic link resolves outside the archive root."
            );
        }
        // 只读目录在内容、链接写完后设置；先处理子目录，避免父目录权限阻断剩余工作。
        self.directory_modes
            .sort_by_key(|(path, _)| std::cmp::Reverse(path.components().count()));
        for (path, mode) in &self.directory_modes {
            set_mode(&self.root.join(path), *mode)?;
        }
        for path in &self.directories {
            sync_directory(&self.root.join(path))?;
        }
        set_mode(self.root, self.root_mode)?;
        sync_directory(self.root)
    }
}

fn set_mode(path: &Path, mode: u32) -> Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(path, fs::Permissions::from_mode(mode & 0o777))
            .with_context(|| format!("Cannot preserve permissions for '{}'", path.display()))?;
    }
    #[cfg(windows)]
    let _ = (path, mode);
    Ok(())
}
