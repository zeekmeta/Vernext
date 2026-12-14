// 隔离安装测试使用的真实可执行文件，不作为 helper 或应用资产发布。
use std::fs::{self, OpenOptions};
use std::io::Result;
use std::path::Path;
use std::time::{Duration, Instant};

fn main() -> Result<()> {
    let args: Vec<_> = std::env::args_os().skip(1).collect();
    if let [command, ready, release] = args.as_slice() {
        assert_eq!(command, "wait");
        fs::write(ready, b"ready")?;
        let deadline = Instant::now() + Duration::from_secs(20);
        while !Path::new(release).exists() {
            assert!(Instant::now() < deadline, "Probe release signal timed out.");
            std::thread::sleep(Duration::from_millis(10));
        }
        return Ok(());
    }
    assert!(
        args.is_empty(),
        "The updater must not replay old business arguments."
    );
    // LaunchServices 不继承 open 的工作目录；从实际入口定位安装，不把 cwd 当作安装身份。
    let executable = std::env::current_exe()?;
    let install = executable.parent().unwrap();
    #[cfg(target_os = "macos")]
    let install = install.parent().unwrap().parent().unwrap();
    let parent = install.parent().unwrap();
    let state = if cfg!(target_os = "macos") {
        let name = install.file_name().unwrap().to_str().unwrap();
        parent.join(format!(".{name}.vernext-update"))
    } else {
        install.join(".vernext")
    };
    let lock = OpenOptions::new()
        .read(true)
        .write(true)
        .open(state.join("install.lock"))?;
    lock.try_lock_shared().map_err(std::io::Error::other)?;
    fs::write(
        parent.join("restarted.txt"),
        fs::read(install.join("version.txt"))?,
    )?;
    Ok(())
}
