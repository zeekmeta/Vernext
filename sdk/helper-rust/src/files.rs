//! 普通目录的文件事务：只移动涉及的文件，按身份恢复，不扫描或搬迁包外业务数据。

use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::ffi::OsString;
use std::fs::{self, File};
use std::io::{ErrorKind, Read};
use std::path::{Path, PathBuf};

use crate::paths::{
    entry_id, exists, install_relative, move_directory, reject_link, reject_link_metadata,
    sync_directory,
};
use crate::protocol::hex_digest;

pub(crate) const MAX_RECORD_BYTES: u64 = 64 * 1024 * 1024;

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct Change {
    path: String,
    // 缺少 old_id 表示新增，否则表示替换。
    // 身份用于识别移动前后的同一条目，内容完整性由准备阶段的归档校验和指纹承担。
    old_id: Option<String>,
    new_id: String,
    old_directory_mode: Option<u32>,
    new_directory_mode: Option<u32>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct FileTransaction {
    pub(crate) backup_id: String,
    changes: Vec<Change>,
    links: Vec<String>,
}

fn key(path: &str) -> String {
    if cfg!(windows) {
        path.to_lowercase()
    } else {
        path.to_owned()
    }
}

fn contains(parent: &str, child: &str) -> bool {
    let parent = key(parent.trim_end_matches('/'));
    let child = key(child.trim_end_matches('/'));
    child == parent
        || child
            .strip_prefix(&parent)
            .is_some_and(|s| s.starts_with('/'))
}

fn text(path: &Path) -> Result<String> {
    Ok(path
        .to_str()
        .context("Update paths must be UTF-8")?
        .replace('\\', "/"))
}

/// 按原生文件名排序，指纹和变更索引均保持原有遍历顺序。
fn sorted_names(path: &Path) -> std::io::Result<Vec<OsString>> {
    let mut names = fs::read_dir(path)?
        .map(|entry| entry.map(|e| e.file_name()))
        .collect::<std::io::Result<Vec<_>>>()?;
    names.sort_unstable();
    Ok(names)
}

/// Unix 暂存树允许归档链接，Windows 不接受任何重解析点。
fn staged_metadata(path: &Path) -> Result<fs::Metadata> {
    let metadata = fs::symlink_metadata(path)?;
    #[cfg(windows)]
    reject_link_metadata(path, &metadata)?;
    Ok(metadata)
}

/// 只检查即将操作路径的父级；叶节点链接可以被移动，但绝不沿它写入或递归删除。
fn destination(root: &Path, path: &str) -> Result<PathBuf> {
    reject_link(root)?;
    let relative = install_relative(Path::new(path))?;
    if let Some(first) = relative.components().next() {
        let entry = root.join(first);
        let state = root.join(".vernext");
        if state.is_dir() && entry.is_dir() {
            ensure!(
                entry_id(&state)? != entry_id(&entry)?,
                "The update working directory is reserved."
            );
        }
    }
    let mut current = root.to_path_buf();
    if let Some(parent) = relative.parent() {
        for part in parent.components() {
            current.push(part);
            reject_link(&current)?;
            if exists(&current)? {
                ensure!(
                    current.is_dir(),
                    "File/directory conflict at '{}'.",
                    current.display()
                );
            }
        }
    }
    Ok(root.join(relative))
}

impl FileTransaction {
    /// 只遍历暂存内容，记录目标旧条目和暂存新条目的身份，不修改安装目录。
    /// 包外文件自然保留；PreservePaths 仅在目标已有对应条目时保护本地内容。
    pub(crate) fn plan(
        target: &Path,
        staging: &Path,
        backup: &Path,
        preserve: &[String],
    ) -> Result<Self> {
        let mut transaction = Self {
            backup_id: entry_id(backup)?,
            changes: Vec::new(),
            links: Vec::new(),
        };
        transaction.collect(target, staging, Path::new(""), preserve)?;
        Ok(transaction)
    }

    /// 已有目录按文件名顺序合并，整体移动的新增子树只占一个变更索引。
    fn collect(
        &mut self,
        target: &Path,
        staging: &Path,
        relative: &Path,
        preserve: &[String],
    ) -> Result<()> {
        for name in sorted_names(&staging.join(relative))? {
            let relative = relative.join(name);
            let source = staging.join(&relative);
            let new = staged_metadata(&source)?;
            // 保留本地条目也会改变归档链接的实际解析结果，必须先登记再判断保留规则。
            if new.file_type().is_symlink() {
                self.links.push(text(&relative)?);
            }
            let path = text(&relative)?;
            let old_path = destination(target, &path)?;
            let old = match fs::symlink_metadata(&old_path) {
                Ok(metadata) => Some(metadata),
                Err(error) if error.kind() == ErrorKind::NotFound => None,
                Err(error) => return Err(error.into()),
            };
            // 两侧已有目录时递归合并；整个目录是新增时记录为一次移动，
            // 因而变更清单不会同时包含同一个目录及其子项。
            if let Some(old) = &old {
                ensure!(
                    old.is_dir() == new.is_dir(),
                    "File/directory conflict at '{path}'."
                );
                if new.is_dir() {
                    reject_link_metadata(&old_path, old)?;
                    self.collect(target, staging, &relative, preserve)?;
                    continue;
                }
                if preserve.iter().any(|p| contains(p, &path)) {
                    continue;
                }
            } else if new.is_dir() {
                self.collect_new_links(staging, &relative)?;
            }
            self.changes.push(Change {
                path,
                old_directory_mode: old.as_ref().and_then(directory_mode),
                new_directory_mode: directory_mode(&new),
                old_id: old.map(|_| entry_id(&old_path)).transpose()?,
                new_id: entry_id(&source)?,
            });
        }
        Ok(())
    }

    /// 新增子树内只查找链接，不跟随链接，也不为普通文件分配变更索引或排序。
    fn collect_new_links(&mut self, staging: &Path, relative: &Path) -> Result<()> {
        let start = self.links.len();
        let mut pending = vec![relative.to_owned()];
        while let Some(parent) = pending.pop() {
            for entry in fs::read_dir(staging.join(&parent))? {
                let entry = entry?;
                let kind = entry.file_type()?;
                #[cfg(windows)]
                reject_link_metadata(&entry.path(), &entry.metadata()?)?;
                if kind.is_symlink() {
                    self.links.push(text(&parent.join(entry.file_name()))?);
                } else if kind.is_dir() {
                    pending.push(parent.join(entry.file_name()));
                }
            }
        }
        // 只排序本子树的链接。逐段比较与按文件名深度优先访问的顺序一致。
        self.links[start..].sort_unstable_by(|a, b| a.split('/').cmp(b.split('/')));
        Ok(())
    }

    /// 变更清单先持久化；每次移动依靠文件身份判断是否已经完成，无需逐文件重写整个 journal。
    pub(crate) fn apply(&self, target: &Path, staging: &Path, backup: &Path) -> Result<()> {
        self.validate()?;
        ensure!(
            entry_id(backup)? == self.backup_id,
            "Backup directory changed."
        );
        let mut writable = HashSet::new();
        for (index, change) in self.changes.iter().enumerate() {
            let path = destination(target, &change.path)?;
            // 备份用清单索引命名，恢复时无需重建原目录树，也不会与归档中的名字冲突。
            let saved = backup.join(index.to_string());
            ensure!(!exists(&saved)?, "Unexpected file in transaction backup.");
            match &change.old_id {
                Some(id) => {
                    ensure!(
                        entry_id(&path)? == *id,
                        "Installation entry changed: '{}'.",
                        change.path
                    );
                    move_entry(&path, &saved, change.old_directory_mode)
                        .context("Cannot back up installed file")?;
                }
                None => ensure!(
                    !exists(&path)?,
                    "New installation path is occupied: '{}'.",
                    change.path
                ),
            }
            let source = destination(staging, &change.path)?;
            ensure!(
                entry_id(&source)? == change.new_id,
                "Prepared entry changed."
            );
            writable_staged_parents(staging, &change.path, Some(&mut writable))?;
            move_entry(&source, &path, change.new_directory_mode)
                .context("Cannot install prepared file")?;
        }
        // 保留的本地链接可能改变归档链接最终的解析结果；提交前核对合并后的实际目标。
        let root = target.canonicalize()?;
        for link in &self.links {
            let resolved = destination(target, link)?.canonicalize()?;
            ensure!(
                resolved.starts_with(&root) && !resolved.starts_with(root.join(".vernext")),
                "Installed archive link escapes the target."
            );
        }
        Ok(())
    }

    /// 恢复同样幂等：先将新文件移回暂存区，再还原备份。无法识别的目标保持不动。
    pub(crate) fn restore(&self, target: &Path, staging: &Path, backup: &Path) -> Result<bool> {
        self.validate()?;
        ensure!(
            entry_id(backup)? == self.backup_id,
            "Backup directory changed."
        );
        let mut changed = false;
        // 逆序撤销，且每一步都先核对身份；恢复自身再中断后仍能辨认哪些移动已经完成。
        for (index, change) in self.changes.iter().enumerate().rev() {
            let path = destination(target, &change.path)?;
            let saved = backup.join(index.to_string());
            let current = if exists(&path)? {
                Some(entry_id(&path)?)
            } else {
                None
            };
            if current.as_ref() == Some(&change.new_id) {
                let source = destination(staging, &change.path)?;
                ensure!(
                    !exists(&source)?,
                    "Both staged and installed entries exist."
                );
                writable_staged_parents(staging, &change.path, None)?;
                move_entry(&path, &source, change.new_directory_mode)?;
                changed = true;
            } else {
                ensure!(
                    current.is_none() || current == change.old_id,
                    "Unknown installation entry '{}'; backups retained.",
                    change.path
                );
            }
            if exists(&saved)? {
                ensure!(
                    Some(entry_id(&saved)?) == change.old_id,
                    "Unknown backup entry; retaining it."
                );
                ensure!(
                    !exists(&path)?,
                    "Both old installation and backup entries exist."
                );
                move_entry(&saved, &path, change.old_directory_mode)?;
                changed = true;
            }
            ensure!(
                if let Some(id) = &change.old_id {
                    exists(&path)? && entry_id(&path)? == *id
                } else {
                    !exists(&path)?
                },
                "Original installation entry is missing: '{}'.",
                change.path
            );
            if change.old_id.is_some() {
                set_directory_mode(&path, change.old_directory_mode)?;
            }
        }
        Ok(changed)
    }

    fn validate(&self) -> Result<()> {
        // 恢复记录也是输入边界，不能用被改成 ../ 的记录执行恢复。
        for change in &self.changes {
            ensure!(
                text(&install_relative(Path::new(&change.path))?)? == change.path,
                "Non-normalized file operation."
            );
            ensure!(!change.new_id.is_empty(), "Empty file operation.");
        }
        validate_disjoint(self.changes.iter().map(|c| c.path.as_str()))
    }
}

/// 每次独立校验路径，只复用本次安装已成功设置的权限。恢复时重新处理每个父目录。
fn writable_staged_parents(
    root: &Path,
    path: &str,
    mut writable: Option<&mut HashSet<PathBuf>>,
) -> Result<()> {
    let source = destination(root, path)?;
    if cfg!(windows) {
        return Ok(());
    }
    let mut parent = source.parent().context("Missing staging parent")?;
    loop {
        if writable.as_ref().is_some_and(|set| set.contains(parent)) {
            break;
        }
        let mode =
            directory_mode(&fs::symlink_metadata(parent)?).context("Invalid staging parent")?;
        set_directory_mode(parent, Some(mode | 0o700))?;
        if let Some(set) = writable.as_deref_mut() {
            set.insert(parent.to_owned());
        }
        if parent == root {
            break;
        }
        parent = parent
            .parent()
            .filter(|p| p.starts_with(root))
            .context("Staged parent escaped operation.")?;
    }
    Ok(())
}

fn validate_disjoint<'a>(paths: impl Iterator<Item = &'a str>) -> Result<()> {
    let paths = paths.map(key).collect::<Vec<_>>();
    let set = paths.iter().collect::<HashSet<_>>();
    ensure!(set.len() == paths.len(), "Duplicate file rules.");
    for path in &paths {
        for (index, _) in path.match_indices('/') {
            ensure!(
                !set.contains(&path[..index].to_owned()),
                "Overlapping file rules."
            );
        }
    }
    Ok(())
}

fn directory_mode(info: &fs::Metadata) -> Option<u32> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        info.is_dir().then(|| info.permissions().mode() & 0o777)
    }
    #[cfg(windows)]
    {
        let _ = info;
        None
    }
}

fn set_directory_mode(path: &Path, mode: Option<u32>) -> Result<()> {
    #[cfg(unix)]
    if let Some(mode) = mode {
        use std::os::unix::fs::PermissionsExt;
        reject_link(path)?;
        fs::set_permissions(path, fs::Permissions::from_mode(mode))?;
    }
    #[cfg(windows)]
    let _ = (path, mode);
    Ok(())
}

fn move_entry(source: &Path, target: &Path, directory_mode: Option<u32>) -> Result<()> {
    ensure!(
        !exists(target)?,
        "Move destination already exists: '{}'.",
        target.display()
    );
    // Unix 跨父目录移动只读目录需要写入其 ..。原权限已在变更记录中，
    // 中断后恢复也能还原；不修改未参与更新的父目录权限。
    set_directory_mode(source, directory_mode.map(|mode| mode | 0o700))?;
    if let Err(error) = move_directory(source, target) {
        let _ = set_directory_mode(source, directory_mode);
        return Err(error);
    }
    set_directory_mode(target, directory_mode)?;
    sync_directory(source.parent().context("Missing source parent")?)?;
    sync_directory(target.parent().context("Missing destination parent")?)
}

/// 准备与安装之间复核暂存树，覆盖内容、相对链接、权限及文件名；不把文件身份当成内容校验。
pub(crate) fn fingerprint(root: &Path) -> Result<String> {
    fn visit(
        root: &Path,
        relative: &Path,
        digest: &mut Sha256,
        count: &mut u64,
        buffer: &mut [u8],
    ) -> Result<()> {
        *count += 1;
        ensure!(
            *count <= crate::protocol::MAX_FILE_COUNT * 5 + 1,
            "Staged tree has too many entries."
        );
        let path = root.join(relative);
        let metadata = staged_metadata(&path)?;
        let name = text(relative)?;
        digest.update((name.len() as u64).to_le_bytes());
        digest.update(name.as_bytes());
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            digest.update(metadata.permissions().mode().to_le_bytes());
        }
        if metadata.is_dir() {
            digest.update(b"d");
            for name in sorted_names(&path)? {
                visit(root, &relative.join(name), digest, count, buffer)?;
            }
        } else if metadata.file_type().is_symlink() {
            digest.update(b"l");
            let link = text(&fs::read_link(path)?)?;
            digest.update((link.len() as u64).to_le_bytes());
            digest.update(link.as_bytes());
        } else {
            ensure!(metadata.is_file(), "Unsupported staged entry.");
            digest.update(b"f");
            digest.update(metadata.len().to_le_bytes());
            let mut input = File::open(&path)?;
            let mut remaining = metadata.len();
            while remaining > 0 {
                let limit = remaining.min(buffer.len() as u64) as usize;
                let read = input.read(&mut buffer[..limit])?;
                ensure!(read > 0, "Staged file changed.");
                digest.update(&buffer[..read]);
                remaining -= read as u64;
            }
            ensure!(input.read(&mut buffer[..1])? == 0, "Staged file grew.");
        }
        Ok(())
    }
    let mut digest = Sha256::new();
    let mut buffer = [0; 64 * 1024];
    visit(root, Path::new(""), &mut digest, &mut 0, &mut buffer)?;
    Ok(hex_digest(&digest.finalize()))
}
