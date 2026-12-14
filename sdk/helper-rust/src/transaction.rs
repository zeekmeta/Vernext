//! 统一协调准备、文件更新、macOS bundle 交换及恢复，分别记录安装、清理与重启结果。
//!
//! SDK 负责下载和交接，本模块只消费操作目录里的本地计划。prepare 在应用仍运行时完成；
//! apply 确认接管后等待父进程退出，取得安装锁才修改目标；recover 只收尾已有磁盘事务。
//! current.json 是安装目录当前事务的恢复入口，files.json 是普通目录的文件变更清单，
//! result.json 是诊断结果。恢复和清理顺序依赖这些记录，不能把它们当作普通日志删除。

use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::Path;
use std::time::{SystemTime, UNIX_EPOCH};

use crate::files::FileTransaction;
use crate::paths::{
    InstallPaths, OperationPaths, directory_id, exists, json_bytes, move_directory, reject_link,
    sync_directory, verify_entry, verify_staged, write_json, write_json_bytes,
};
use crate::process;
use crate::protocol::{
    ApplyPlan, MAX_JSON_BYTES, SCHEMA_VERSION, read_json, read_json_limit, read_plan,
};
use crate::{files, package};

/// 已持久化的事务进度。崩溃可能发生在文件移动与记录更新之间，恢复还须核对实际目录身份。
#[derive(Clone, Copy, Debug, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
enum Phase {
    Prepared,
    OldMoved,
    NewActivated,
    Committed,
    RolledBack,
}

#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Journal {
    schema_version: u32,
    plan_sha256: String,
    phase: Phase,
    old_directory_id: String,
    new_directory_id: Option<String>,
    files: bool,
    plan: ApplyPlan,
    // 与 rolledBack 原子落盘；其他阶段省略，不能根据文件清单推断实际移动。
    #[serde(skip_serializing_if = "Option::is_none")]
    rollback_installation: Option<Installation>,
}

/// 将准备结果绑定到计划、暂存目录身份及内容，防止等待用户确认期间的材料变化被忽略。
#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Prepared {
    plan_sha256: String,
    directory_id: String,
    fingerprint: String,
}

/// 提前完成归档验证与解压；不修改安装目录，不等待应用退出。
pub(crate) fn prepare(plan_path: &Path) -> Result<()> {
    let (plan, hash) = read_plan(plan_path)?;
    let paths = InstallPaths::resolve(&plan.install_directory)?;
    let operation = checked_operation(&paths, &plan)?;
    let _guard = operation.lock()?;
    ensure!(
        plan_path.canonicalize()? == operation.work.join("plan.json").canonicalize()?,
        "Plan must belong to the operation directory."
    );
    ensure!(
        !exists(&operation.staging)? && !exists(&operation.backup)?,
        "Unowned staging or backup directory already exists."
    );
    let input = plan.package.path.canonicalize()?;
    ensure!(
        !input.starts_with(paths.install.canonicalize()?)
            || input == operation.work.canonicalize()?.join("payload"),
        "A package inside the install directory must be this transaction's payload."
    );
    log(&operation, "Verifying and extracting package");
    let result = (|| {
        package::extract(
            package::open_verified(&plan.package)?,
            &operation.staging,
            &plan.package,
        )?;
        verify_staged(
            &operation.staging,
            plan.restart.as_ref().map(|r| r.entry_point.as_path()),
        )?;
        // 此时新旧目录均已存在，按包含实际回滚结果的最大记录预检。
        let staged_id = directory_id(&operation.staging)?;
        check_journal_budget(Journal {
            schema_version: SCHEMA_VERSION,
            plan_sha256: hash.clone(),
            phase: Phase::Prepared,
            old_directory_id: directory_id(&paths.install)?,
            new_directory_id: Some(staged_id.clone()),
            files: false,
            plan,
            rollback_installation: None,
        })?;
        write_json(
            &operation.work.join("prepared.json"),
            &Prepared {
                plan_sha256: hash,
                directory_id: staged_id,
                fingerprint: files::fingerprint(&operation.staging)?,
            },
        )
    })();
    if let Err(error) = &result {
        log(&operation, &format!("Preparation failed: {error:#}"));
        if let Err(cleanup) = paths.remove_owned_directory(&operation, &operation.staging) {
            log(
                &operation,
                &format!("Preparation cleanup failed: {cleanup:#}"),
            );
        }
    }
    result
}

#[derive(Clone, Copy, Debug, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
enum Installation {
    Installed,
    Unchanged,
    Busy,
    Restored,
    RecoveryRequired,
}

#[derive(Clone, Copy, Debug, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
enum Restart {
    NotRequested,
    Requested,
    Started,
    Failed,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct Outcome {
    schema_version: u32,
    operation_id: String,
    plan_sha256: String,
    target_version: String,
    installation: Installation,
    restart: Restart,
    pub(crate) error: Option<String>,
    pub(crate) warnings: Vec<String>,
}

impl Outcome {
    fn new(plan: &ApplyPlan, hash: &str, installation: Installation) -> Self {
        Self {
            schema_version: SCHEMA_VERSION,
            operation_id: plan.operation_id.clone(),
            plan_sha256: hash.to_owned(),
            target_version: plan.target_version.clone(),
            installation,
            restart: Restart::NotRequested,
            error: None,
            warnings: Vec::new(),
        }
    }

    pub(crate) fn exit_code(&self) -> u8 {
        if self.installation == Installation::Busy {
            4
        } else if self.installation == Installation::RecoveryRequired {
            2
        } else if self.restart == Restart::Failed {
            3
        } else if self.error.is_some() {
            1
        } else {
            0
        }
    }

    /// 按最终 JSON 字节数裁剪诊断，保留身份、状态和错误是否存在的语义。
    fn save(&mut self, operation: &OperationPaths) -> Result<()> {
        loop {
            let bytes = json_bytes(self)?;
            if bytes.len() as u64 <= MAX_JSON_BYTES {
                return write_json_bytes(&operation.work.join("result.json"), &bytes);
            }
            // 只在超限时缩短，重新编码以计入转义字符。按字符边界切分 UTF-8。
            if self.warnings.len() > 1 {
                self.warnings.truncate(self.warnings.len().div_ceil(2));
                continue;
            }
            let warning_len = self.warnings.first().map_or(0, String::len);
            let text = if let Some(error) = &mut self.error
                && error.len() > warning_len
            {
                error
            } else if warning_len > 0 {
                &mut self.warnings[0]
            } else {
                ensure!(
                    self.warnings.pop().is_some(),
                    "Result identity is too large."
                );
                continue;
            };
            let mut end = text.len() / 2;
            while !text.is_char_boundary(end) {
                end -= 1;
            }
            text.truncate(end);
        }
    }
}

pub(crate) fn is_busy(error: &anyhow::Error) -> bool {
    matches!(
        error.downcast_ref::<std::fs::TryLockError>(),
        Some(std::fs::TryLockError::WouldBlock)
    )
}

/// 消费本地计划，在父进程退出并取得安装锁后安装暂存文件，持久化最终结果。
pub(crate) fn apply(plan_path: &Path, restart: bool) -> Result<Outcome> {
    ensure!(plan_path.is_absolute(), "Plan path must be absolute.");
    let (plan, hash) = read_plan(plan_path)?;
    let paths = InstallPaths::resolve(&plan.install_directory)?;
    let operation = checked_operation(&paths, &plan)?;
    ensure!(
        plan_path.canonicalize()? == operation.work.join("plan.json").canonicalize()?,
        "Plan must be stored in its installation's operation directory."
    );
    // 安装锁必须在重启前释放；本次执行权保留到最终结果写完，防止并行恢复覆盖重启结果。
    let _operation_guard = operation.lock()?;
    // 新版可能已经持有运行租约。同一计划重放须先读取结果，不能用 busy 覆盖终态。
    let pending = read_journal(&paths)?;
    if let Some(journal) = &pending {
        ensure!(
            journal.plan_sha256 == hash && json_bytes(&journal.plan)? == json_bytes(&plan)?,
            "An unfinished installation exists. Recover it before applying another plan."
        );
    }
    let previous = read_outcome(&operation, &plan, &hash, pending.as_ref())?;
    match (pending, previous) {
        (_, Some(outcome)) if outcome.installation == Installation::RecoveryRequired => {
            return Ok(outcome);
        }
        (Some(journal), previous) => return recover_pending(&paths, &journal, previous, true),
        (None, Some(outcome)) if outcome.installation != Installation::Busy => return Ok(outcome),
        _ => {}
    }
    // 确认的是“已接受计划”，不是“安装完成”。SDK 收到此文件后才能通知应用正常退出。
    write_json(
        &operation.work.join("started.json"),
        &serde_json::json!({"operationId": plan.operation_id}),
    )?;
    log(&operation, "Waiting for parent process");
    let acquired = (|| {
        process::wait_for_parent(plan.parent_process.as_ref(), plan.wait_timeout_seconds)?;
        paths.lock(true)
    })();
    let guard = match acquired {
        Ok(guard) => guard,
        Err(error) => {
            log(
                &operation,
                &format!("Cannot acquire installation: {error:#}"),
            );
            // 本次已有磁盘事务时保留旧结果，不能把尚待恢复的安装报告成未修改。
            if read_journal(&paths)?.is_some_and(|j| j.plan.operation_id == plan.operation_id) {
                return Err(error);
            }
            let installation = if is_busy(&error) {
                Installation::Busy
            } else {
                Installation::Unchanged
            };
            let mut outcome = Outcome::new(&plan, &hash, installation);
            outcome.error = Some(format!("{error:#}"));
            outcome.save(&operation)?;
            return Ok(outcome);
        }
    };

    // 等待父进程期间，其他计划可能已进入替换阶段。
    ensure!(
        read_journal(&paths)?.is_none(),
        "An unfinished installation exists. Recover it before applying another plan."
    );

    let mut journal = Journal {
        schema_version: SCHEMA_VERSION,
        plan_sha256: hash.clone(),
        phase: Phase::Prepared,
        old_directory_id: directory_id(&paths.install)?,
        new_directory_id: None,
        files: false,
        plan,
        rollback_installation: None,
    };
    let applied = install_new(&paths, &operation, &mut journal);
    let mut outcome = match applied {
        Ok(()) => Outcome::new(&journal.plan, &hash, Installation::Installed),
        Err(error) => {
            log(&operation, &format!("Install failed: {error:#}"));
            if let Some(saved) = read_journal(&paths).with_context(|| {
                format!("Install failed: {error:#}; cannot inspect recovery state")
            })? {
                match recover_files(&paths, &saved) {
                    Ok(installation) => {
                        let mut result = Outcome::new(&journal.plan, &hash, installation);
                        if installation == Installation::Installed {
                            result.warnings.push(format!(
                                "Installation was completed during recovery: {error:#}"
                            ));
                        } else {
                            result.error = Some(format!("{error:#}"));
                        }
                        result
                    }
                    Err(recovery_error) => {
                        let mut result =
                            Outcome::new(&journal.plan, &hash, Installation::RecoveryRequired);
                        result.error =
                            Some(format!("{error:#}. Recovery failed: {recovery_error:#}"));
                        result
                    }
                }
            } else {
                let mut result = Outcome::new(&journal.plan, &hash, Installation::Unchanged);
                result.error = Some(format!("{error:#}"));
                result
            }
        }
    };
    // 只有确认新版安装成功才自动重启；恢复旧版或需要人工处理时保留失败结果。
    // 重启失败也不能反过来把已提交的新文件报告成安装失败并回滚。
    let should_restart = restart
        && outcome.installation == Installation::Installed
        && journal.plan.restart.is_some();
    if should_restart {
        outcome.restart = Restart::Requested;
    }
    finish_locked(&paths, &journal, &mut outcome, false)?;
    // 应用的启动协调也要取得此锁；不能持锁等待新进程启动。
    drop(guard);
    if should_restart {
        let restart = journal.plan.restart.as_ref().expect("restart requested");
        match verify_entry(&paths.install, &restart.entry_point)
            .and_then(|entry| process::restart(&paths.install, &entry, &restart.arguments))
        {
            Ok(()) => outcome.restart = Restart::Started,
            Err(error) => {
                outcome.restart = Restart::Failed;
                outcome.error = Some(format!(
                    "Installation succeeded, but restart failed: {error:#}"
                ));
            }
        }
        outcome.save(&operation).inspect_err(|error| {
            log(
                &operation,
                &format!(
                    "Cannot save final restart result (result.json, {:?}): {error:#}",
                    outcome.restart
                ),
            );
        })?;
    }
    log(
        &operation,
        &format!(
            "Completed: {:?}, restart {:?}",
            outcome.installation, outcome.restart
        ),
    );
    Ok(outcome)
}

/// 依据目标所属 journal 恢复中断事务；无记录时返回空，不重复启动应用。
pub(crate) fn recover(install: &Path) -> Result<Option<Outcome>> {
    let paths = InstallPaths::resolve(install)?;
    if !exists(&paths.state)? {
        return Ok(None);
    }
    let Some(journal) = read_journal(&paths)? else {
        return Ok(None);
    };
    let operation = checked_operation(&paths, &journal.plan)?;
    let _operation_guard = operation.lock()?;
    let previous = read_outcome(
        &operation,
        &journal.plan,
        &journal.plan_sha256,
        Some(&journal),
    )?;
    recover_pending(&paths, &journal, previous, false).map(Some)
}

/// 持有操作锁后，按已知阶段选择安装锁。终态清理不等待父进程，也不争用独占运行权。
fn recover_pending(
    paths: &InstallPaths,
    journal: &Journal,
    previous: Option<Outcome>,
    applying: bool,
) -> Result<Outcome> {
    let terminal = matches!(journal.phase, Phase::Committed | Phase::RolledBack);
    let _guard = paths.lock(!terminal)?;
    // 加锁前的快照只决定锁模式；锁内重新确认归属，不能用共享锁恢复另一个未完成事务。
    let current =
        read_journal(paths)?.context("Pending transaction disappeared; retry recovery.")?;
    ensure!(
        json_bytes(&current)? == json_bytes(journal)?,
        "Pending transaction changed; retry recovery."
    );
    if !terminal {
        process::wait_for_parent(
            current.plan.parent_process.as_ref(),
            current.plan.wait_timeout_seconds,
        )?;
    }
    recover_locked(paths, &current, previous, applying)
}

/// 在独占安装锁内复核准备结果，先持久化恢复依据，再执行文件变更。
fn install_new(
    paths: &InstallPaths,
    operation: &OperationPaths,
    journal: &mut Journal,
) -> Result<()> {
    ensure!(
        directory_id(&paths.install)? == journal.old_directory_id,
        "Installed directory changed."
    );
    ensure!(
        !exists(&operation.backup)?,
        "Unowned backup directory already exists."
    );
    let prepared: Prepared = read_json(&operation.work.join("prepared.json"))?;
    ensure!(
        prepared.plan_sha256 == journal.plan_sha256,
        "Prepared plan changed."
    );
    ensure!(
        directory_id(&operation.staging)? == prepared.directory_id,
        "Prepared directory changed."
    );
    journal.new_directory_id = Some(prepared.directory_id);
    // 另一份计划可能在准备和提交之间换入身份长度不同的 bundle。
    check_journal_budget(journal.clone())?;
    save_phase(paths, journal, Phase::Prepared)?;
    ensure!(
        files::fingerprint(&operation.staging)? == prepared.fingerprint,
        "Prepared files changed."
    );
    verify_staged(
        &operation.staging,
        journal
            .plan
            .restart
            .as_ref()
            .map(|r| r.entry_point.as_path()),
    )
    .context("Invalid staged entry point")?;
    if !cfg!(target_os = "macos") {
        fs::create_dir(&operation.backup)?;
        let transaction = FileTransaction::plan(
            &paths.install,
            &operation.staging,
            &operation.backup,
            &journal.plan.preserve_paths,
        )?;
        let record = operation.work.join("files.json");
        // 完整清单必须先落盘，并在 journal 中标记可恢复，之后才允许移动第一个文件。
        write_json(&record, &transaction)?;
        journal.files = true;
        save_phase(paths, journal, Phase::Prepared)?;
        transaction.apply(&paths.install, &operation.staging, &operation.backup)?;
        if let Some(restart) = &journal.plan.restart {
            verify_entry(&paths.install, &restart.entry_point)?;
        }
        save_phase(paths, journal, Phase::Committed)?;
        log(operation, "Installation committed");
        return Ok(());
    }
    // macOS 的 .app 作为整体交换，避免把旧资源混入新版 bundle。两次移动之间若中断，
    // 恢复按目录身份辨认新旧版本，不只依赖最后写入的 phase。
    log(operation, "Moving old installation");
    move_directory(&paths.install, &operation.backup)
        .context("Cannot move the old installation")?;
    sync_directory(&paths.parent)?;
    save_phase(paths, journal, Phase::OldMoved)?;
    move_directory(&operation.staging, &paths.install)
        .context("Cannot activate the staged installation")?;
    sync_directory(&paths.parent)?;
    save_phase(paths, journal, Phase::NewActivated)?;
    ensure!(
        Some(directory_id(&paths.install)?) == journal.new_directory_id,
        "Activated directory changed."
    );
    save_phase(paths, journal, Phase::Committed)?;
    log(operation, "Installation committed");
    Ok(())
}

fn checked_operation(paths: &InstallPaths, plan: &ApplyPlan) -> Result<OperationPaths> {
    let operation = paths.operation(&plan.operation_id)?;
    reject_link(&operation.work)?;
    ensure!(
        operation.work.is_dir(),
        "The prepared operation directory is missing."
    );
    let helper = std::env::current_exe()?.canonicalize()?;
    let transaction_helper = operation.work.canonicalize()?.join(if cfg!(windows) {
        "Vernext.Directory.Helper.exe"
    } else {
        "Vernext.Directory.Helper"
    });
    if helper != transaction_helper {
        for root in [&paths.install, &operation.staging, &operation.backup] {
            if exists(root)? {
                ensure!(
                    !helper.starts_with(root.canonicalize()?),
                    "The helper must execute outside all replaceable installation directories."
                );
            }
        }
    }
    #[cfg(target_os = "macos")]
    ensure!(
        paths.install.extension().is_some_and(|e| e == "app"),
        "macOS installations must be complete .app bundles."
    );
    Ok(operation)
}

fn read_journal(paths: &InstallPaths) -> Result<Option<Journal>> {
    if !exists(&paths.journal())? {
        return Ok(None);
    }
    let journal: Journal = read_json(&paths.journal())?;
    ensure!(
        journal.schema_version == SCHEMA_VERSION,
        "Unsupported journal schemaVersion; use the retained matching helper."
    );
    journal.plan.validate()?;
    let recorded = InstallPaths::resolve(&journal.plan.install_directory)?;
    ensure!(
        recorded.state.canonicalize()? == paths.state.canonicalize()?,
        "Journal belongs to a different installation."
    );
    ensure!(
        journal.plan_sha256.len() == 64
            && journal.plan_sha256.bytes().all(|b| b.is_ascii_hexdigit()),
        "Invalid journal plan hash."
    );
    ensure!(
        if journal.phase == Phase::RolledBack {
            matches!(
                journal.rollback_installation,
                Some(Installation::Unchanged | Installation::Restored)
            )
        } else {
            journal.rollback_installation.is_none()
        },
        "Invalid rollback installation state."
    );
    checked_operation(paths, &journal.plan)?;
    Ok(Some(journal))
}

fn check_journal_budget(mut journal: Journal) -> Result<()> {
    // 最大记录包含回滚结果，unchanged 和 false 分别占用最多字节。
    journal.phase = Phase::RolledBack;
    journal.rollback_installation = Some(Installation::Unchanged);
    journal.files = false;
    ensure!(
        json_bytes(&journal)?.len() as u64 <= MAX_JSON_BYTES,
        "Transaction record is too large."
    );
    Ok(())
}

fn save_phase(paths: &InstallPaths, journal: &mut Journal, phase: Phase) -> Result<()> {
    journal.phase = phase;
    write_json(&paths.journal(), journal).context("Cannot persist installation journal")
}

fn recover_locked(
    paths: &InstallPaths,
    journal: &Journal,
    previous: Option<Outcome>,
    applying: bool,
) -> Result<Outcome> {
    let operation = checked_operation(paths, &journal.plan)?;
    log(&operation, "Recovering pending installation");
    // 已持久化的终态决定回滚是否实际移动过文件。先核实目录身份，失败时保留原结果。
    if let Some(saved) = previous
        && !matches!(
            saved.installation,
            Installation::Busy | Installation::RecoveryRequired
        )
    {
        recover_files(paths, journal)?;
        let mut outcome = saved;
        finish_locked(paths, journal, &mut outcome, true)?;
        return Ok(outcome);
    }
    let mut outcome = match recover_files(paths, journal) {
        Ok(installation) => Outcome::new(&journal.plan, &journal.plan_sha256, installation),
        Err(error) => {
            let mut result = Outcome::new(
                &journal.plan,
                &journal.plan_sha256,
                Installation::RecoveryRequired,
            );
            result.error = Some(format!("Recovery failed: {error:#}"));
            result
        }
    };
    if applying && outcome.installation != Installation::Installed && outcome.error.is_none() {
        outcome.error = Some(
            "The interrupted update was not installed. Prepare a new operation before retrying."
                .into(),
        );
    }
    finish_locked(paths, journal, &mut outcome, false)?;
    Ok(outcome)
}

/// 判定磁盘实际状态：已提交的普通目录保留新版，未提交的文件事务逆序还原。
/// macOS 若新版目录已经就位则补记提交，否则仅还原可确认身份的旧目录。
fn recover_files(paths: &InstallPaths, journal: &Journal) -> Result<Installation> {
    let plan = &journal.plan;
    let operation = checked_operation(paths, plan)?;
    reject_link(&paths.install)?;
    reject_link(&operation.staging)?;
    reject_link(&operation.backup)?;
    // 终态在共享安装锁下只核实身份，不移动安装文件，也不重新写入安装阶段。
    if matches!(journal.phase, Phase::Committed | Phase::RolledBack) {
        let expected = if cfg!(target_os = "macos") && journal.phase == Phase::Committed {
            journal
                .new_directory_id
                .as_ref()
                .context("Missing committed directory identity")?
        } else {
            &journal.old_directory_id
        };
        ensure!(
            &directory_id(&paths.install)? == expected,
            "Installed directory changed; retaining backups."
        );
        if cfg!(target_os = "macos") {
            ensure!(
                if journal.phase == Phase::Committed {
                    !exists(&operation.staging)?
                } else {
                    !exists(&operation.backup)?
                },
                "Unexpected directory after completed bundle replacement."
            );
        }
        return if journal.phase == Phase::Committed {
            Ok(Installation::Installed)
        } else {
            journal
                .rollback_installation
                .context("Missing rollback installation state.")
        };
    }
    if !cfg!(target_os = "macos") {
        ensure!(
            directory_id(&paths.install)? == journal.old_directory_id,
            "Installed directory changed; retaining backups."
        );
        if !journal.files {
            return save_rollback(paths, journal, false);
        }
        ensure!(
            Some(directory_id(&operation.staging)?) == journal.new_directory_id,
            "Staging directory changed; retaining backups."
        );
        let transaction: FileTransaction =
            read_json_limit(&operation.work.join("files.json"), files::MAX_RECORD_BYTES)?;
        let changed = transaction.restore(&paths.install, &operation.staging, &operation.backup)?;
        return save_rollback(paths, journal, changed);
    }
    recover_bundle(paths, &operation, journal)
}

/// 根据 bundle 目录身份补记提交或恢复旧版，只有实际移回备份才记录 restored。
fn recover_bundle(
    paths: &InstallPaths,
    operation: &OperationPaths,
    journal: &Journal,
) -> Result<Installation> {
    if exists(&paths.install)? && Some(directory_id(&paths.install)?) == journal.new_directory_id {
        ensure!(
            !exists(&operation.staging)?,
            "Both target installation and staging exist; refusing ambiguous recovery."
        );
        save_phase(paths, &mut journal.clone(), Phase::Committed)?;
        return Ok(Installation::Installed);
    }
    ensure!(
        journal.phase != Phase::Committed,
        "Committed installation is missing or has changed; backups were retained."
    );
    if exists(&paths.install)? {
        ensure!(
            directory_id(&paths.install)? == journal.old_directory_id,
            "Unknown installation directory; refusing recovery."
        );
        ensure!(
            !exists(&operation.backup)?,
            "Both old installation and backup exist; refusing ambiguous recovery."
        );
        return save_rollback(paths, journal, false);
    }
    ensure!(
        directory_id(&operation.backup)? == journal.old_directory_id,
        "No owned old installation is available for recovery."
    );
    move_directory(&operation.backup, &paths.install)
        .context("Cannot restore the old installation")?;
    sync_directory(&paths.parent)?;
    save_rollback(paths, journal, true)
}

/// 结果文件可能尚未写入，必须让同一次 journal 替换同时提交终态和实际回滚结果。
fn save_rollback(paths: &InstallPaths, journal: &Journal, changed: bool) -> Result<Installation> {
    let installation = if changed {
        Installation::Restored
    } else {
        Installation::Unchanged
    };
    let mut rolled_back = journal.clone();
    rolled_back.rollback_installation = Some(installation);
    save_phase(paths, &mut rolled_back, Phase::RolledBack)?;
    Ok(installation)
}

/// 安装/恢复结果确定后清理暂存和备份；清理失败只追加警告，保留 journal 供下次收尾。
/// recoveryRequired 时不清理恢复材料，避免下一次恢复失去唯一备份。
fn finish_locked(
    paths: &InstallPaths,
    journal: &Journal,
    outcome: &mut Outcome,
    saved: bool,
) -> Result<()> {
    let operation = checked_operation(paths, &journal.plan)?;
    let original_warnings = outcome.warnings.len();
    let owns_directories =
        exists(&paths.journal())? && outcome.installation != Installation::RecoveryRequired;
    let mut cleanup_complete = owns_directories;
    if owns_directories {
        let cleanup = (|| {
            if exists(&operation.backup)? {
                if cfg!(target_os = "macos") {
                    ensure!(
                        outcome.installation == Installation::Installed,
                        "Unexpected backup after recovery."
                    );
                    ensure!(
                        directory_id(&operation.backup)? == journal.old_directory_id,
                        "Backup directory changed; retaining it."
                    );
                } else if journal.files {
                    let transaction: FileTransaction = read_json_limit(
                        &operation.work.join("files.json"),
                        files::MAX_RECORD_BYTES,
                    )?;
                    ensure!(
                        directory_id(&operation.backup)? == transaction.backup_id,
                        "Backup directory changed; retaining it."
                    );
                } else {
                    // 规划失败时还没有移动任何文件；仅删除空备份根，不能递归清理未知内容。
                    fs::remove_dir(&operation.backup)?;
                }
                paths.remove_owned_directory(&operation, &operation.backup)?;
            }
            if exists(&operation.staging)?
                && let Some(expected) = &journal.new_directory_id
            {
                ensure!(
                    directory_id(&operation.staging)? == *expected,
                    "Staging directory changed; retaining it."
                );
            }
            paths.remove_owned_directory(&operation, &operation.staging)
        })();
        if let Err(error) = cleanup {
            cleanup_complete = false;
            outcome
                .warnings
                .push(format!("Installation cleanup is incomplete: {error:#}"));
        }
    }
    // 结果持久化失败时仍保留 journal，不能清掉最后一份安装事实。
    if !saved || outcome.warnings.len() != original_warnings {
        outcome
            .save(&operation)
            .context("Cannot persist installation result")?;
    }
    if cleanup_complete
        && let Err(error) = fs::remove_file(paths.journal())
            .and_then(|_| sync_directory(&paths.state).map_err(std::io::Error::other))
    {
        outcome
            .warnings
            .push(format!("Cannot clear the completed journal: {error}"));
        outcome.save(&operation)?;
    }
    Ok(())
}

/// 修改安装或清理材料之前，必须先确认现有结果与计划、恢复阶段一致。
fn read_outcome(
    operation: &OperationPaths,
    plan: &ApplyPlan,
    hash: &str,
    journal: Option<&Journal>,
) -> Result<Option<Outcome>> {
    let path = operation.work.join("result.json");
    if !exists(&path)? {
        return Ok(None);
    }
    let outcome: Outcome = read_json(&path)?;
    ensure!(
        outcome.schema_version == SCHEMA_VERSION
            && outcome.operation_id == plan.operation_id
            && outcome.plan_sha256 == hash
            && outcome.target_version == plan.target_version,
        "Existing result does not match this operation."
    );
    ensure!(
        outcome.restart == Restart::NotRequested
            || plan.restart.is_some() && outcome.installation == Installation::Installed,
        "Invalid restart state for this installation result."
    );
    if let Some(journal) = journal {
        let consistent = match outcome.installation {
            Installation::Installed => journal.phase == Phase::Committed,
            Installation::Restored | Installation::Unchanged => {
                journal.rollback_installation == Some(outcome.installation)
            }
            Installation::Busy | Installation::RecoveryRequired => true,
        };
        ensure!(
            consistent,
            "Existing result contradicts the transaction phase."
        );
    }
    Ok(Some(outcome))
}

fn log(operation: &OperationPaths, message: &str) {
    let path = operation.work.join("helper.log");
    let written = (|| -> Result<()> {
        reject_link(&path)?;
        let mut file = OpenOptions::new().append(true).create(true).open(path)?;
        let timestamp = SystemTime::now().duration_since(UNIX_EPOCH)?.as_millis();
        writeln!(file, "{timestamp} {message}")?;
        Ok(())
    })();
    if let Err(error) = written {
        eprintln!("Cannot write applier diagnostic: {error:#}");
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// 在各宿主执行 bundle 的真实回移分支，模拟 journal 已提交而结果文件尚未写入。
    #[test]
    fn bundle_rollback_records_whether_the_backup_was_moved() -> Result<()> {
        for moved in [false, true] {
            let root = tempfile::tempdir()?;
            let paths = InstallPaths::resolve(&root.path().join("Probe.app"))?;
            let id = "a".repeat(32);
            let operation = paths.operation(&id)?;
            fs::create_dir(&paths.install)?;
            fs::create_dir_all(&operation.staging)?;
            let journal = Journal {
                schema_version: SCHEMA_VERSION,
                plan_sha256: "b".repeat(64),
                phase: Phase::Prepared,
                old_directory_id: directory_id(&paths.install)?,
                new_directory_id: Some(directory_id(&operation.staging)?),
                files: false,
                plan: serde_json::from_value(serde_json::json!({
                    "schemaVersion": SCHEMA_VERSION, "operationId": id,
                    "installDirectory": paths.install, "targetVersion": "2",
                    "package": { "path": operation.work.join("payload"), "size": 1,
                        "sha256": "c".repeat(64), "format": "zip", "maxExpandedBytes": 1, "maxEntries": 1 },
                    "waitTimeoutSeconds": 1, "preservePaths": []
                }))?,
                rollback_installation: None,
            };
            // 普通目录宿主的事务在安装目录内，改用外部备份位置模拟 bundle 布局。
            let bundle = OperationPaths {
                backup: root.path().join("backup"),
                ..operation
            };
            if moved {
                fs::rename(&paths.install, &bundle.backup)?;
            }
            let expected = if moved {
                Installation::Restored
            } else {
                Installation::Unchanged
            };
            assert_eq!(recover_bundle(&paths, &bundle, &journal)?, expected);
            let saved = read_journal(&paths)?.unwrap();
            assert_eq!(saved.phase, Phase::RolledBack);
            assert_eq!(saved.rollback_installation, Some(expected));
            assert_eq!(recover_files(&paths, &saved)?, expected);
            assert_eq!(directory_id(&paths.install)?, journal.old_directory_id);
        }
        Ok(())
    }

    #[test]
    fn protocol_uses_compact_system_text_json_escaping() -> Result<()> {
        assert_eq!(
            json_bytes(&"锁🔒\"\\\n\u{1b}\u{7f}&'+<>\x60")?,
            br#""\u9501\uD83D\uDD12\u0022\\\n\u001B\u007F\u0026\u0027\u002B\u003C\u003E\u0060""#
        );
        Ok(())
    }

    #[test]
    fn result_budget_includes_escaping_without_a_trailing_newline() -> Result<()> {
        let root = tempfile::tempdir()?;
        let operation = OperationPaths {
            work: root.path().to_owned(),
            staging: root.path().join("staged"),
            backup: root.path().join("backup"),
        };
        let text = "故障🛠\n\"\\\u{1}".repeat(12000);
        let mut outcome = Outcome {
            schema_version: SCHEMA_VERSION,
            operation_id: "0".repeat(32),
            plan_sha256: "a".repeat(64),
            target_version: "v".repeat(63000),
            installation: Installation::Installed,
            restart: Restart::Failed,
            error: Some(text.clone()),
            warnings: vec![text.clone(), "extra".into()],
        };
        outcome.save(&operation)?;
        let path = operation.work.join("result.json");
        let bytes = fs::read(&path)?;
        assert!(bytes.len() as u64 <= MAX_JSON_BYTES && bytes.ends_with(b"}"));
        let saved: Outcome = read_json(&path)?;
        assert_eq!(saved.exit_code(), 3);
        assert_eq!(saved.target_version, outcome.target_version);
        for diagnostic in [saved.error.unwrap(), saved.warnings[0].clone()] {
            assert!(!diagnostic.is_empty() && text.starts_with(&diagnostic));
        }
        Ok(())
    }
}
