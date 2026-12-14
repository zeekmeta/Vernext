using Vernext.Server;

// 各检查只操作本进程创建的临时目录，退出前释放存储、密钥和 SQLite 句柄。
var root = Directory.CreateTempSubdirectory("vernext-catalog-");
try
{
    await StartupChecks.RunAsync(root.CreateSubdirectory("startup").FullName);
    await IndexChecks.RunAsync(root.CreateSubdirectory("indexes").FullName);
    await SigningChecks.RunAsync(root.CreateSubdirectory("signing").FullName);
    await QueryChecks.RunAsync(root.CreateSubdirectory("queries").FullName);
    Console.WriteLine("Catalog probe passed.");
}
finally
{
    root.Delete(recursive: true);
}
