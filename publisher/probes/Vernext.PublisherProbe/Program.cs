using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Vernext.Publisher;
using Vernext.Publisher.Api;

/// <summary>
/// 直接验证上传身份、失败恢复和构建行为，并通过窗口事件核对控件接线。
/// </summary>
internal static class Program
{
    /// <summary>
    /// 选择隔离服务演练或本机回归。窗口测试始终在 STA 上运行。
    /// </summary>
    /// <param name="args">无参数时执行本机回归，发布参数由 PublishingVerification 解释。</param>
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length != 0)
        {
            PublishingVerification.RunAsync(args).GetAwaiter().GetResult();
            return;
        }
        var root = Directory.CreateTempSubdirectory("vernext-publisher-probe-");
        try
        {
            VerifyDraftLookupAsync(root.FullName).GetAwaiter().GetResult();
            Console.WriteLine("Verified version lookup, build metadata encoding and draft creation conditions.");
            VerifyBuildLog();
            VerifyProjectSdkSelection();
            VerifySessionAsync(root.FullName).GetAwaiter().GetResult();
            VerifyWindow(root.FullName);
        }
        finally { root.Delete(recursive: true); }
        Console.WriteLine("Passed: UTF-8 logs, archive retries, upload identity, read-only reconciliation, 64-bit publication revisions, preference write failure, input locking and context changes.");
    }

    /// <summary>
    /// 验证完整版本号的查询编码，只有当前目标明确缺少该版本时才允许建稿。
    /// </summary>
    private static async Task VerifyDraftLookupAsync(string root)
    {
        const string version = "2.0.0+build.7";
        var path = Path.Combine(root, "lookup.zip");
        File.WriteAllBytes(path, [0x50, 0x4b, 3, 4]);
        using var handler = new DraftHandler { ExpectedVersion = version };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://probe.invalid/") };
        var api = new ManagementClient(http);
        var session = new PublishingSession();
        Task<ReleaseView> Upload() =>
            session.UploadAsync(api, "probe", version, "new notes", "win-x64", path, true, _ => { }, new Progress<double>(), default);

        static HttpResponseMessage Missing(string code) => new(HttpStatusCode.NotFound)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { type = "about:blank", title = code, status = 404, detail = code, code }))
        };

        // 服务按优先级命中 2.0.0，但客户端不得以带构建元数据的版本覆盖它。
        await ExpectAsync<InvalidOperationException>(Upload);
        handler.Release.Version = version;
        handler.Release.Sealed = true;
        await ExpectAsync<InvalidOperationException>(Upload);
        handler.Release.Sealed = false;
        foreach (var code in new[] { "app_missing", "Release_missing", "unknown" })
        {
            handler.LookupResponse = () => Missing(code);
            await ExpectAsync<ApiException<ApiProblem>>(Upload);
        }
        handler.LookupResponse = () => new HttpResponseMessage(HttpStatusCode.NotFound);
        await ExpectAsync<ApiException>(Upload);
        handler.LookupResponse = () => new HttpResponseMessage(HttpStatusCode.Conflict);
        await ExpectAsync<ApiException>(Upload);
        handler.LookupResponse = () => throw new HttpRequestException("Lookup failed.");
        await ExpectAsync<HttpRequestException>(Upload);
        handler.LookupResponse = () =>
        {
            session.ClearTarget();
            return Missing("release_missing");
        };
        await ExpectAsync<InvalidOperationException>(Upload);
        if (handler.Creates != 0 || handler.Edits != 0 || handler.Uploads != 0)
            throw new Exception("A failed or stale lookup triggered a write.");

        handler.LookupResponse = () => Missing("release_missing");
        var draft = await Upload();
        if (handler.Creates != 1 || handler.Edits != 0 || handler.Uploads != 1 || draft.Version != version ||
            draft.Notes != "new notes" || !draft.Rids.SequenceEqual(["win-x64"]) || session.Confirmed?.ReleaseId != draft.Id)
            throw new Exception("Missing release did not create and upload the requested draft exactly once.");

        handler.LookupResponse = null;
        handler.Release.Notes = "edited in console";
        var existing = await Upload();
        if (handler.Creates != 1 || handler.Edits != 0 || handler.Uploads != 2 ||
            existing.Id != draft.Id || existing.Notes != "edited in console" || existing.Revision != draft.Revision + 1)
            throw new Exception("Uploading an existing platform changed the draft metadata or repeated a write.");
    }

    /// <summary>
    /// 通过生成客户端和内存 HTTP 服务验证归档字节身份、重试、复核及提交边界。
    /// </summary>
    private static async Task VerifySessionAsync(string root)
    {
        var input = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
        File.WriteAllText(Path.Combine(input, "app.txt"), "original");
        Directory.CreateDirectory(Path.Combine(input, ".vernext"));
        File.WriteAllText(Path.Combine(input, ".vernext", "install.lock"), "reserved");
        using var handler = new DraftHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://probe.invalid/") };
        var api = new ManagementClient(http);
        var session = new PublishingSession();
        Task<ReleaseView> Upload(string path, bool archive = false, string rid = "win-x64") =>
            session.UploadAsync(api, "probe", "2.0.0", "stale notes", rid, path, archive, _ => { }, new Progress<double>(), default);

        handler.RejectUpload = true;
        await ExpectAsync<HttpRequestException>(() => Upload(input));
        var first = session.Archive ?? throw new Exception("No archive prepared.");
        try
        {
            using (var zip = ZipFile.OpenRead(first.Path))
                if (zip.Entries.Count != 1 || zip.Entries[0].FullName != "app.txt")
                    throw new Exception("The archive must contain only application files.");
            File.WriteAllText(Path.Combine(input, "app.txt"), "changed after packaging");
            handler.RejectUpload = false;
            await Upload(input);
            if (session.Archive != first || handler.Creates != 0 || handler.Uploads != 2 || handler.Edits != 1 || handler.Release.Notes != "server notes")
                throw new Exception("The archive or server metadata changed during retry.");
            var confirmed = session.Confirmed ?? throw new Exception("Successful upload was not confirmed.");
            if (confirmed.AppId != "probe" || confirmed.ReleaseId != "draft" || confirmed.Version != "2.0.0" ||
                confirmed.Revision <= int.MaxValue || confirmed.Revision != handler.Release.Revision ||
                confirmed.ExpectedArtifacts.Count != 2 || confirmed.ExpectedArtifacts[first.Rid] != first.Sha256)
                throw new Exception("Missing platform identity in confirmation.");

            // 替换前已有可发布归档。新文件传输失败后，重读旧记录不能恢复发布资格。
            var other = Path.Combine(root, "replacement.zip");
            File.WriteAllBytes(other, [0x50, 0x4b, 3, 4, 5, 6]);
            handler.RejectUpload = true;
            await ExpectAsync<HttpRequestException>(() => Upload(other, true));
            var replacement = session.Archive ?? throw new Exception("Lost pending archive.");
            await ExpectAsync<InvalidOperationException>(() => session.RecheckAsync(default));
            await ExpectAsync<InvalidOperationException>(() => session.SubmitAsync(confirmed, "stable", false, false, default));
            if (session.Confirmed is not null || session.Archive != replacement || replacement.Sha256 == first.Sha256 ||
                handler.PublicationWrites != 0 || handler.Uploads != 3)
                throw new Exception("Replacement failure allowed publishing an old archive.");

            // 服务已提交上传但响应丢失。只有显式重读与本地归档匹配的同一版本才能继续。
            handler.RejectUpload = false;
            handler.CommitResponse = () => throw new HttpRequestException("Lost response after commit.");
            await ExpectAsync<HttpRequestException>(() => Upload(other, true));
            if (session.Confirmed is not null) throw new Exception("An unknown result enabled publication.");
            handler.Release.Version = "2.0.0+other";
            await ExpectAsync<InvalidOperationException>(() => session.RecheckAsync(default));
            if (session.Confirmed is not null) throw new Exception("A renamed version retained publication authority.");
            handler.Release.Version = "2.0.0";
            var remote = handler.Release.Artifacts.Single(a => a.Rid == replacement.Rid);
            remote.Size++;
            await ExpectAsync<InvalidOperationException>(() => session.RecheckAsync(default));
            remote.Size--;
            handler.Release.Rids = [.. handler.Release.Rids, "win-arm64"];
            await session.RecheckAsync(default);
            if (session.Confirmed is not null) throw new Exception("An incomplete platform set enabled publication.");
            handler.Release.Rids = ["linux-x64", "win-x64"];
            await session.RecheckAsync(default);
            var current = session.Confirmed ?? throw new Exception("Matching uploaded bytes did not restore confirmation.");
            if (handler.Uploads != 4 || handler.Edits != 1 || current.ExpectedArtifacts[replacement.Rid] != replacement.Sha256)
                throw new Exception("Reconciliation repeated a write or changed the local digest.");

            handler.Conflict = true;
            var reads = handler.ReleaseReads;
            await ExpectAsync<ApiException>(() => session.SubmitAsync(current, "stable", true, false, default));
            if (session.Confirmed is not null || handler.PublicationWrites != 1 || handler.ReleaseReads != reads)
                throw new Exception("A conflict must invalidate confirmation without another request.");
            await session.RecheckAsync(default);
            handler.Conflict = false;
            await VerifyCommitAsync(true, false);
            handler.CommitResponse = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
            await VerifyCommitAsync(false, true);
            handler.CommitResponse = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{") };
            await VerifyCommitAsync(true, true);
            using var interrupted = new InterruptedStream();
            handler.CommitResponse = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(interrupted) };
            await VerifyCommitAsync(false, true);
            if (!interrupted.ReadAttempted) throw new Exception("The client did not read the interrupted response stream.");
            handler.CommitResponse = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            await VerifyCommitAsync(true, true);
            handler.CommitResponse = null;
            await VerifyCommitAsync(false, true);

            async Task VerifyCommitAsync(bool forced, bool changeForcedOnly)
            {
                var expectedReads = handler.ReleaseReads + (handler.CommitResponse is null ? 0 : 1);
                var expectedWrites = handler.PublicationWrites + 1;
                await session.SubmitAsync(session.Confirmed!, "stable", forced, changeForcedOnly, default);
                if (handler.PublicationWrites != expectedWrites || handler.ReleaseReads != expectedReads ||
                    session.Confirmed is not { } published || !published.ActiveChannels.Contains("stable") ||
                    published.Revision != handler.Release.Revision || handler.Release.Publications.Single().IsForced != forced)
                    throw new Exception("Unexpected publication state or read/write count during reconciliation.");
            }

            session.ClearTarget();
            if (session.Archive != replacement || session.Confirmed is not null || session.ReleaseId is not null)
                throw new Exception("Changing target did not isolate remote state.");
            session.ClearInput();
            if (session.Archive is not null) throw new Exception("Changing input kept stale bytes.");
            await ExpectAsync<InvalidOperationException>(() => Upload(input, false, "linux-x64"));
            if (handler.Uploads != 4) throw new Exception("Unix directory packaging reached the server.");

            // 上传完成前已切换上下文，迟到响应不能恢复旧目标。
            handler.Release.Sealed = false;
            handler.ContinueUpload = new(TaskCreationOptions.RunContinuationsAsynchronously);
            handler.UploadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = Upload(other, true);
            await handler.UploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            session.ClearInput();
            handler.ContinueUpload.SetResult();
            await ExpectAsync<InvalidOperationException>(() => pending);
            if (session.Confirmed is not null || session.Archive is not null || session.ReleaseId is not null)
                throw new Exception("A late response restored an old upload.");
        }
        finally
        {
            var run = Directory.GetParent(first.Path)!;
            if (run.Parent?.FullName != PublisherBuild.RunsRoot || !Guid.TryParseExact(run.Name, "N", out _) ||
                (run.Attributes & FileAttributes.ReparsePoint) != 0 || (run.Parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unexpected Publisher archive directory.");
            run.Delete(recursive: true);
        }
    }

    /// <summary>
    /// 验证拒绝路径实际抛出指定类型的异常。
    /// </summary>
    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    /// <summary>
    /// 操作 WPF 控件，验证上传时输入锁定及编辑、重建和更换目标后的按钮状态。
    /// </summary>
    private static void VerifyWindow(string root)
    {
        var application = new App();
        application.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var settings = Path.Combine(root, "settings.json");
        var window = new MainWindow(settings);
        using var handler = new DraftHandler { ContinueUpload = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://probe.invalid/") };
        window.SetConnection(new PublisherConnection(client),
            [new AppView { AppId = "probe", Name = "Probe", Channels = [new ChannelView { Name = "stable" }] },
             new AppView { AppId = "other", Name = "Other", Channels = [new ChannelView { Name = "stable" }] }]);
        window.InputKind.SelectedIndex = 2;
        window.InputPath.Text = Path.Combine(root, "replacement.zip");
        window.ReleaseVersion.Text = "2.0.0";
        window.Rid.Text = "win-x64";

        void Click(Button button)
        {
            if (!button.IsEnabled) throw new Exception($"Button {button.Name} is disabled.");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var frame = new DispatcherFrame();
            var deadline = DateTime.UtcNow.AddSeconds(20);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) =>
            {
                if (handler.Uploads > 0 && handler.ContinueUpload is { Task.IsCompleted: false } waiting)
                {
                    if (window.ChooseInputButton.IsEnabled || window.PublishButton.IsEnabled)
                        throw new Exception("Upload did not lock the input and publication.");
                    waiting.SetResult();
                }
                if (!window.CancelButton.IsEnabled || DateTime.UtcNow > deadline) frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
            if (window.CancelButton.IsEnabled || !window.ChooseInputButton.IsEnabled)
                throw new Exception("Window did not unlock after operation.");
        }

        void VerifyInvalidation(Action change)
        {
            Click(window.UploadButton);
            if (!window.PublishButton.IsEnabled) throw new Exception("Upload failed: " + window.Status.Text);
            change();
            if (window.PublishButton.IsEnabled || window.RecheckButton.IsEnabled)
                throw new Exception("Changing inputs retained the previous remote upload.");
        }

        void VerifyLookupError(HttpStatusCode status, string code, string detail, string expected)
        {
            handler.LookupResponse = () => new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { status = (int)status, code, detail }))
            };
            Click(window.UploadButton);
            if (window.Status.Text != expected)
                throw new Exception($"Unexpected Publisher error for {code}: {window.Status.Text}");
        }

        // 生成客户端默认流式读取类型化问题，异常只在 Result 中保留详情，Response 为空。
        VerifyLookupError(HttpStatusCode.NotFound, "app_missing", "找不到应用。", "找不到应用。");
        VerifyLookupError(HttpStatusCode.BadRequest, "version_invalid", "  ", "服务响应不完整，请检查连接后重试。");
        VerifyLookupError(HttpStatusCode.Conflict, "draft_changed", "草稿已更改。", "草稿已更改。 请重新核对版本和归档后再确认。");
        handler.LookupResponse = null;

        // 独占测试偏好文件，让上传成功后的本机保存失败。
        using (File.Open(settings, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            Click(window.UploadButton);
            if (!window.PublishButton.IsEnabled || !window.StageText.Text.Contains("归档已核对") ||
                !window.Status.Text.StartsWith(window.StageText.Text, StringComparison.Ordinal) ||
                !window.Status.Text.Contains("本机配置未保存"))
                throw new Exception("Preference write failure hid a successful upload: " + window.Status.Text);
        }
        handler.RejectUpload = true;
        Click(window.UploadButton);
        if (window.PublishButton.IsEnabled || !window.RecheckButton.IsEnabled)
            throw new Exception("An upload failure did not require explicit reconciliation.");
        Click(window.RecheckButton);
        if (!window.PublishButton.IsEnabled) throw new Exception("Matching bytes could not be reconfirmed.");
        handler.RejectUpload = false;
        VerifyInvalidation(() => window.ReleaseVersion.Text = "2.0.1");
        window.ReleaseVersion.Text = "2.0.0";
        VerifyInvalidation(() => window.Rid.Text = "linux-x64");
        window.Rid.Text = "win-x64";
        VerifyInvalidation(() => Click(window.BuildButton));
        VerifyInvalidation(() => window.Applications.SelectedIndex = 1);
        window.Applications.SelectedIndex = 0;
        VerifyInvalidation(() => window.ServerAddress.Text = "file:///invalid");
        Click(window.ConnectButton);
        if (window.Applications.SelectedItem is not null || window.UploadButton.IsEnabled || window.PublishButton.IsEnabled)
            throw new Exception("A failed connection retained a writable old target.");
        window.Close();
        application.Shutdown();
    }

    /// <summary>
    /// 让实际 dotnet 子进程输出中文，核对共享构建入口返回及转发的日志均未乱码。
    /// </summary>
    private static void VerifyBuildLog()
    {
        const string expected = "Vernext 编译日志中文验收";
        var project = Path.Combine(Path.GetTempPath(), "vernext-log-" + Guid.NewGuid().ToString("N") + ".proj");
        try
        {
            File.WriteAllText(project, $"<Project><Target Name=\"CheckLog\"><Message Text=\"{expected}\" Importance=\"high\" /></Target></Project>");
            var lines = new ConcurrentQueue<string>();
            var output = PublisherBuild.RunAsync(["msbuild", project, "-t:CheckLog", "-nologo"],
                Path.GetDirectoryName(project)!, lines.Enqueue, CancellationToken.None).GetAwaiter().GetResult();
            if (!output.Contains(expected, StringComparison.Ordinal) || !lines.Any(line => line.Contains(expected, StringComparison.Ordinal)))
                throw new Exception("Build output or forwarded log lost Chinese text.");
        }
        finally { File.Delete(project); }
    }

    /// <summary>
    /// 验证项目选定的 SDK，并回收本轮成功发布和项目夹具的临时目录。
    /// </summary>
    private static void VerifyProjectSdkSelection()
    {
        var runsRoot = new DirectoryInfo(PublisherBuild.RunsRoot);
        var runs = new List<DirectoryInfo>();
        var root = Directory.CreateTempSubdirectory("vernext-project-sdk-").FullName;
        var previousDirectory = Environment.CurrentDirectory;
        try
        {
            var caller = Directory.CreateDirectory(Path.Combine(root, "unrelated")).FullName;
            Environment.CurrentDirectory = caller;
            var installed = ReadDotnet("--list-sdks", caller).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(' ', 2)[0]).ToArray();
            foreach (var major in new[] { 10, 11 })
            {
                var version = installed.LastOrDefault(sdk => sdk.StartsWith($"{major}.", StringComparison.Ordinal))
                    ?? throw new InvalidOperationException($"The Publisher probe requires an installed .NET {major} SDK.");
                var project = CreateProject(version, major);
                var directory = Path.GetDirectoryName(project)!;
                var expected = ReadDotnet("--version", directory);
                var lines = new ConcurrentQueue<string>();
                Publish(project, lines);
                var summary = $"项目目录 {directory}，SDK {expected}，TFM net{major}.0，RID win-x64";
                if (expected != version || !lines.Contains(summary) || !lines.Any(line => line.Contains($"Verified SDK during publish: {expected}", StringComparison.Ordinal)))
                    throw new InvalidOperationException($"Project SDK selection did not match dotnet --version in {directory}.");
                Console.WriteLine($"Verified project SDK selection: {expected} (net{major}.0/win-x64).");
            }

            const string missing = "99.0.100";
            var missingProject = CreateProject(missing, 11);
            var failure = new ConcurrentQueue<string>();
            try { Publish(missingProject, failure); }
            catch (InvalidOperationException) when (
                failure.Any(line => line.Contains(missing, StringComparison.Ordinal)) &&
                failure.Any(line => line.Contains(Path.Combine(Path.GetDirectoryName(missingProject)!, "global.json"), StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine($"Verified missing SDK diagnostic: {missing} and the project's global.json.");
                return;
            }
            throw new InvalidOperationException("Publisher did not reject the project with a missing SDK.");
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            foreach (var run in runs)
            {
                try
                {
                    if ((runsRoot.Attributes & FileAttributes.ReparsePoint) != 0 || (run.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("The Publisher run directory or its root is a link.");
                    run.Delete(recursive: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not clean the Publisher run {run.FullName}: {error.Message}");
                }
            }
            Directory.Delete(root, recursive: true);
        }

        string CreateProject(string version, int major)
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, version, "src")).FullName;
            File.WriteAllText(Path.Combine(directory, "global.json"), JsonSerializer.Serialize(new { sdk = new { version, rollForward = "disable" } }));
            var project = Path.Combine(directory, "SdkSelection.csproj");
            File.WriteAllText(project, $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net{{major}}.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                  </PropertyGroup>
                  <Target Name="CheckSelectedSdk" BeforeTargets="Publish">
                    <Error Condition="'$(NETCoreSdkVersion)' != '{{version}}'" Text="Unexpected publish SDK: $(NETCoreSdkVersion)" />
                    <Message Text="Verified SDK during publish: $(NETCoreSdkVersion)" Importance="high" />
                  </Target>
                </Project>
                """);
            File.WriteAllText(Path.Combine(directory, "Program.cs"), "System.Console.WriteLine(\"Vernext SDK selection\");");
            return project;
        }

        void Publish(string project, ConcurrentQueue<string> lines)
        {
            var output = PublisherBuild.PublishAsync(project, "", "Release", "win-x64", lines.Enqueue, CancellationToken.None)
                .GetAwaiter().GetResult().Directory;
            var run = Directory.GetParent(output);
            if (run is null || !string.Equals(run.Parent?.FullName, runsRoot.FullName, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(run.Name, "N", out _))
                throw new InvalidOperationException($"Unexpected Publisher run directory for {output}.");
            runs.Add(run);
        }
    }

    /// <summary>
    /// 在指定项目目录直接读取 dotnet 的 SDK 选择，供构建结果对照。
    /// </summary>
    private static string ReadDotnet(string argument, string directory)
    {
        var start = new ProcessStartInfo("dotnet", argument)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true
        };
        using var process = Process.Start(start) ?? throw new IOException("Could not start dotnet.");
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"dotnet {argument} failed in {directory}.");
        return output.Trim();
    }

    /// <summary>
    /// 模拟生成客户端收到成功响应头后，读取响应正文时流中断。
    /// </summary>
    private sealed class InterruptedStream : MemoryStream
    {
        /// <summary>
        /// 确认客户端实际触发了读取异常，避免仅覆盖空正文分支。
        /// </summary>
        internal bool ReadAttempted { get; private set; }

        /// <inheritdoc />
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadAttempted = true;
            return ValueTask.FromException<int>(new IOException("Response stream interrupted."));
        }
    }

    /// <summary>
    /// 模拟同一多平台草稿和写入前失败、写入后丢失响应两种边界，校验生成客户端的实际请求体。
    /// </summary>
    private sealed class DraftHandler : HttpMessageHandler
    {
        /// <summary>
        /// 服务端保留的 Linux 归档和待补充的 Windows 归档。
        /// </summary>
        internal ReleaseView Release { get; } = new()
        {
            Id = "draft", Version = "2.0.0", Revision = (long)int.MaxValue + 1, Notes = "server notes", Rids = ["linux-x64"],
            Artifacts = [new ArtifactView { Rid = "linux-x64", Size = 100, Sha256 = new string('A', 64) }]
        };
        /// <summary>
        /// 查询参数应保留的完整版本号，包含构建元数据。
        /// </summary>
        internal string ExpectedVersion { get; init; } = "2.0.0";
        /// <summary>
        /// 模拟按版本查询失败或响应延迟，默认返回已有草稿。
        /// </summary>
        internal Func<HttpResponseMessage>? LookupResponse;
        /// <summary>
        /// 实际收到的建稿次数。
        /// </summary>
        internal int Creates;
        /// <summary>
        /// 窗口观察输入锁定前暂停首次上传。
        /// </summary>
        internal TaskCompletionSource? ContinueUpload;
        /// <summary>
        /// 通知测试可以在等待服务响应时切换上下文。
        /// </summary>
        internal TaskCompletionSource? UploadStarted;
        /// <summary>
        /// 模拟归档尚未落盘时断开连接。
        /// </summary>
        internal bool RejectUpload;
        /// <summary>
        /// 自定义服务已完成写入后的响应，默认返回完整版本。
        /// </summary>
        internal Func<HttpResponseMessage>? CommitResponse;
        /// <summary>
        /// 模拟提交时版本发生冲突。
        /// </summary>
        internal bool Conflict;
        /// <summary>
        /// 实际收到的上传次数。
        /// </summary>
        internal int Uploads;
        /// <summary>
        /// 实际收到的草稿编辑次数。
        /// </summary>
        internal int Edits;
        /// <summary>
        /// 实际收到的渠道发布和强制标记修改次数。
        /// </summary>
        internal int PublicationWrites;
        /// <summary>
        /// 实际收到的版本详情查询次数。
        /// </summary>
        internal int ReleaseReads;

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/api/apps/probe/release-by-version")
            {
                if (request.RequestUri.Query != "?version=" + Uri.EscapeDataString(ExpectedVersion))
                    throw new Exception("The release lookup did not encode the complete version.");
                return LookupResponse?.Invoke() ?? Response(Release);
            }
            if (request.Method == HttpMethod.Post && path == "/api/apps/probe/releases")
            {
                Creates++;
                var create = JsonSerializer.Deserialize<DraftRequest>(await request.Content!.ReadAsStringAsync(token))!;
                Release.Version = create.Version;
                Release.Notes = create.Notes;
                Release.Rids = create.Rids;
                Release.Revision = 1;
                Release.Artifacts = [];
                return Response(Release);
            }
            if (request.Method == HttpMethod.Get && path == "/api/apps/probe/releases/draft")
            {
                ReleaseReads++;
                return Response(Release);
            }
            if (request.Method == HttpMethod.Patch)
            {
                var edit = JsonSerializer.Deserialize<EditDraftRequest>(await request.Content!.ReadAsStringAsync(token))!;
                if (edit.Revision != Release.Revision || edit.Version != Release.Version || edit.Notes != Release.Notes)
                    throw new Exception("Adding a platform did not preserve server metadata and revision.");
                Release.Notes = edit.Notes;
                Release.Rids = edit.Rids;
                Edits++;
            }
            else if (path.EndsWith("/artifacts/win-x64", StringComparison.Ordinal))
            {
                Uploads++;
                if (!request.RequestUri.Query.TrimStart('?').Split('&').Contains(FormattableString.Invariant($"revision={Release.Revision}")))
                    throw new Exception("Upload did not use the current draft revision.");
                UploadStarted?.TrySetResult();
                if (ContinueUpload is { } waiting) await waiting.Task.WaitAsync(token);
                if (RejectUpload) throw new HttpRequestException("Upload failed before commit.");
                var bytes = await request.Content!.ReadAsByteArrayAsync(token);
                Release.Artifacts = [.. Release.Artifacts.Where(a => a.Rid != "win-x64"),
                    new ArtifactView { Rid = "win-x64", Size = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) }];
            }
            else if (path.EndsWith("/publications/stable", StringComparison.Ordinal))
            {
                PublicationWrites++;
                var body = JsonSerializer.Deserialize<PublishReleaseRequest>(await request.Content!.ReadAsStringAsync(token))!;
                if (body.Revision != Release.Revision || body.ExpectedArtifacts.Count != Release.Artifacts.Count ||
                    !Release.Artifacts.All(a => body.ExpectedArtifacts.Any(e => a.Rid == e.Rid && a.Sha256 == e.Sha256)))
                    throw new Exception("Publication did not use the confirmed revision and all digests.");
                if (Conflict) return new HttpResponseMessage(HttpStatusCode.Conflict);
                Release.Sealed = true;
                Release.Publications = [new PublicationView { Channel = "stable", Active = true, IsForced = body.IsForced }];
            }
            else if (path.EndsWith("/publications/stable/forced", StringComparison.Ordinal))
            {
                PublicationWrites++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                if (body.RootElement.GetProperty("revision").GetInt64() != Release.Revision ||
                    body.RootElement.TryGetProperty("expectedArtifacts", out _))
                    throw new Exception("The forced flag update used the wrong request contract.");
                Release.Publications.Single().IsForced = body.RootElement.GetProperty("isForced").GetBoolean();
            }
            else throw new Exception($"Unexpected request: {request.Method} {path}.");
            Release.Revision++;
            return CommitResponse?.Invoke() ?? Response(Release);
        }

        /// <summary>
        /// 将当前服务快照序列化给实际生成客户端。
        /// </summary>
        private static HttpResponseMessage Response(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value))
        };
    }
}
