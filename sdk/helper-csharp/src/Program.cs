namespace Vernext.Directory.Internal;

/// <summary>
/// 解析 helper 维护命令并将安装、恢复和重启结果映射为进程退出码。
/// </summary>
internal static class Program
{
    /// <summary>
    /// 执行 prepare、apply 或 recover 命令；错误输出到标准错误，不启动 UI。
    /// </summary>
    /// <returns>0 成功；1 已有失败结果；2 待恢复；3 重启失败；4 被占用；5 未生成本次结果。</returns>
    private static int Main(string[] args)
    {
        try
        {
            DirectoryOutcome? outcome;
            switch (args)
            {
                case ["prepare", "--plan", var path]: Transaction.Prepare(path); return 0;
                case ["apply", "--plan", var path]: HelperPlatform.Detach(); outcome = Transaction.Apply(path, restart: true); break;
                case ["apply", "--plan", var path, "--no-restart"]: HelperPlatform.Detach(); outcome = Transaction.Apply(path, restart: false); break;
                case ["recover", "--install", var path]: outcome = Transaction.Recover(path); break;
                default:
                    Console.Error.WriteLine("Usage: Vernext.Directory.Helper prepare --plan <absolute-plan-path>\n       Vernext.Directory.Helper apply --plan <absolute-plan-path> [--no-restart]\n       Vernext.Directory.Helper recover --install <absolute-install-path>");
                    return 1;
            }
            if (outcome is null) return 0;
            if (outcome.Error is not null) Console.Error.WriteLine(outcome.Error);
            foreach (var warning in outcome.Warnings) Console.Error.WriteLine(warning);
            return outcome.Installation == "busy" ? 4 : outcome.Installation == "recoveryRequired" ? 2 :
                outcome.Restart == "failed" ? 3 : outcome.Error is not null ? 1 : 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            // 5 表示没有生成本次结果，调用方不能复用之前的结果文件。
            return error is DirectoryLockBusyException ? 4 : 5;
        }
    }
}
