//! 目录更新的独立执行入口，接收 prepare/apply/recover 命令，不承担下载或应用交互。

mod archive_limits;
mod files;
mod package;
mod paths;
mod process;
mod protocol;
mod transaction;

use std::env;
use std::path::Path;
use std::process::ExitCode;

fn main() -> ExitCode {
    let args: Vec<_> = env::args_os().skip(1).collect();
    let result = match args.as_slice() {
        [command, option, path] if command == "prepare" && option == "--plan" => {
            transaction::prepare(Path::new(path)).map(|()| None)
        }
        [command, option, path] if command == "apply" && option == "--plan" => {
            process::detach_from_parent()
                .and_then(|()| transaction::apply(Path::new(path), true))
                .map(Some)
        }
        [command, option, path, flag]
            if command == "apply" && option == "--plan" && flag == "--no-restart" =>
        {
            process::detach_from_parent()
                .and_then(|()| transaction::apply(Path::new(path), false))
                .map(Some)
        }
        [command, option, path] if command == "recover" && option == "--install" => {
            transaction::recover(Path::new(path))
        }
        _ => {
            eprintln!(
                "Usage: Vernext.Directory.Helper prepare --plan <absolute-plan-path>\n       Vernext.Directory.Helper apply --plan <absolute-plan-path> [--no-restart]\n       Vernext.Directory.Helper recover --install <absolute-install-path>"
            );
            return ExitCode::from(1);
        }
    };
    match result {
        Ok(Some(outcome)) => {
            if let Some(error) = &outcome.error {
                eprintln!("{error}");
            }
            for warning in &outcome.warnings {
                eprintln!("{warning}");
            }
            ExitCode::from(outcome.exit_code())
        }
        Ok(None) => ExitCode::SUCCESS,
        Err(error) => {
            eprintln!("{error:#}");
            // 退出码 5 表示未生成本次结果，调用方不得复用之前的结果文件。
            ExitCode::from(if transaction::is_busy(&error) { 4 } else { 5 })
        }
    }
}
