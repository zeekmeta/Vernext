//! 与 C# 目录执行器共用的私有版本化协议；负责计划字段及读取资源上限的输入校验。
//! 本地计划由 SDK 从受信配置和已验证归档生成，不是直接执行远端 JSON。
//! 跨进程读取仍须验证版本、路径和资源限制；协议变更时由保留的匹配 helper 处理未完成事务。

use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::fs::File;
use std::io::Read;
use std::path::{Path, PathBuf};

pub(crate) const SCHEMA_VERSION: u32 = 2;
pub(crate) const MAX_JSON_BYTES: u64 = 64 * 1024;
pub(crate) const MAX_FILE_COUNT: u64 = 100_000;

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct ProcessIdentity {
    pub(crate) pid: u32,
    pub(crate) start_token: u64,
}

#[derive(Clone, Copy, Debug, Deserialize, Serialize)]
pub(crate) enum ArchiveFormat {
    #[serde(rename = "zip")]
    Zip,
    #[serde(rename = "tar.gz")]
    TarGz,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct Package {
    pub(crate) path: PathBuf,
    pub(crate) size: u64,
    pub(crate) sha256: String,
    pub(crate) format: ArchiveFormat,
    pub(crate) max_expanded_bytes: u64,
    pub(crate) max_entries: u64,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct RestartOptions {
    pub(crate) entry_point: PathBuf,
    pub(crate) arguments: Vec<String>,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct ApplyPlan {
    pub(crate) schema_version: u32,
    pub(crate) operation_id: String,
    pub(crate) install_directory: PathBuf,
    pub(crate) target_version: String,
    pub(crate) package: Package,
    pub(crate) parent_process: Option<ProcessIdentity>,
    pub(crate) wait_timeout_seconds: u64,
    pub(crate) restart: Option<RestartOptions>,
    pub(crate) preserve_paths: Vec<String>,
}

impl ApplyPlan {
    pub(crate) fn validate(&self) -> Result<()> {
        ensure!(
            self.schema_version == SCHEMA_VERSION,
            "Unsupported plan schemaVersion."
        );
        validate_operation_id(&self.operation_id)?;
        for path in &self.preserve_paths {
            crate::paths::install_relative(Path::new(path))?;
        }
        ensure!(
            !cfg!(target_os = "macos") || self.preserve_paths.is_empty(),
            "Preserve paths cannot be used inside a macOS app bundle."
        );
        ensure!(
            self.install_directory.is_absolute(),
            "Install directory must be absolute."
        );
        ensure!(
            self.package.path.is_absolute(),
            "Package path must be absolute."
        );
        ensure!(
            !self.target_version.trim().is_empty(),
            "Target version is required."
        );
        ensure!(
            (1..=300).contains(&self.wait_timeout_seconds),
            "Parent wait must be between 1 and 300 seconds."
        );
        if let Some(parent) = &self.parent_process {
            ensure!(
                parent.pid > 0 && parent.start_token > 0,
                "Invalid parent process identity."
            );
        }
        if let Some(restart) = &self.restart {
            crate::paths::install_relative(&restart.entry_point)?;
            ensure!(
                !restart.arguments.iter().any(|s| s.contains('\0')),
                "Restart arguments contain NUL."
            );
        }
        ensure!(self.package.size > 0, "Package is empty.");
        ensure!(
            self.package.max_expanded_bytes > 0,
            "Expanded size limit must be positive."
        );
        ensure!(
            (1..=MAX_FILE_COUNT).contains(&self.package.max_entries),
            "Invalid archive entry limit."
        );
        ensure!(
            self.package.sha256.len() == 64
                && self.package.sha256.bytes().all(|b| b.is_ascii_hexdigit()),
            "Invalid package SHA256."
        );
        Ok(())
    }
}

pub(crate) fn validate_operation_id(value: &str) -> Result<()> {
    ensure!(
        value.len() == 32
            && value
                .bytes()
                .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b)),
        "operationId must contain 32 lowercase hexadecimal characters."
    );
    Ok(())
}

pub(crate) fn read_json<T: serde::de::DeserializeOwned>(path: &Path) -> Result<T> {
    read_json_limit(path, MAX_JSON_BYTES)
}

pub(crate) fn read_json_limit<T: serde::de::DeserializeOwned>(
    path: &Path,
    limit: u64,
) -> Result<T> {
    serde_json::from_slice(&read_bounded(path, limit)?)
        .with_context(|| format!("Invalid JSON in '{}'", path.display()))
}

pub(crate) fn read_plan(path: &Path) -> Result<(ApplyPlan, String)> {
    let bytes = read_bounded(path, MAX_JSON_BYTES)?;
    let plan: ApplyPlan = serde_json::from_slice(&bytes).context("Invalid apply plan")?;
    plan.validate()?;
    Ok((plan, hex_digest(&Sha256::digest(&bytes))))
}

pub(crate) fn hex_digest(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

fn read_bounded(path: &Path, limit: u64) -> Result<Vec<u8>> {
    crate::paths::require_regular_file(path)?;
    let mut bytes = Vec::new();
    File::open(path)?.take(limit + 1).read_to_end(&mut bytes)?;
    ensure!(
        !bytes.is_empty() && bytes.len() as u64 <= limit,
        "Local JSON is empty or too large."
    );
    Ok(bytes)
}
