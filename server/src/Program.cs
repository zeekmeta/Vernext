using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Data.Sqlite;
using Microsoft.OpenApi;
using Vernext.Server;

try
{
    await RunServerAsync(args);
    return 0;
}
catch (Exception error) when (error is InvalidOperationException or InvalidDataException or IOException or
    UnauthorizedAccessException or SqliteException or CryptographicException or ArgumentException or ApiException)
{
    Console.Error.WriteLine($"Vernext Server startup failed: {error.Message}");
    return 1;
}

/// <summary>
/// 初始化并运行服务，或导出同一路由定义的 OpenAPI 文档。
/// </summary>
static async Task RunServerAsync(string[] args)
{
    // 正常运行与 OpenAPI 导出共用路由定义；导出使用临时目录和临时会话密钥，
    // 不应触碰已部署服务的数据目录，也不要求管理台静态资源已经构建。
    var exporting = args.Length == 2 && args[0] is "--export-api" or "--export-openapi";
    var builder = WebApplication.CreateSlimBuilder(exporting ? [] : args);
    // Windows 默认随程序放 data；Unix 使用用户数据目录，避免写入只读安装位置。
    // Docker/服务部署可通过 data 配置指定持久目录，路径规则仍由同一入口处理。
    var dataRoot = exporting
        ? Path.Combine(Path.GetTempPath(), "vernext-openapi-" + Guid.NewGuid().ToString("N"))
        : Path.GetFullPath(builder.Configuration["data"] ??
            (OperatingSystem.IsWindows()
                ? Path.Combine(AppContext.BaseDirectory, "data")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                    Environment.SpecialFolderOption.DoNotVerify), OperatingSystem.IsMacOS() ? "Vernext" : "vernext")));
    builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://127.0.0.1:8765");
    var maxUpload = builder.Configuration.GetValue<long?>("max-upload-bytes") ?? 4L * 1024 * 1024 * 1024;
    if (maxUpload <= 0) throw new ArgumentException("The upload limit must be positive.");
    builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxUpload);
    // 生成的路由对可选整数解析失败直接设置 400，必填参数缺失也统一走状态码响应。
    builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
    builder.Services.ConfigureHttpJsonOptions(options =>
    {
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, ServerJsonContext.Default);
        options.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict;
    });
    builder.Services.AddOpenApi("v1", options =>
    {
        options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_0;
        options.AddOperationTransformer((operation, context, token) =>
        {
            if (operation.OperationId == "UploadArtifact")
            {
                if (operation.RequestBody?.Content?.TryGetValue("application/octet-stream", out var content) != true ||
                    content is not OpenApiMediaType mediaType)
                    throw new InvalidOperationException("UploadArtifact must declare an application/octet-stream media type.");

                mediaType.Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" };
            }
            return Task.CompletedTask;
        });
    });
    builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
    {
        options.Cookie.Name = "Vernext.Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; };
        options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
        options.Events.OnValidatePrincipal = context =>
        {
            // 修改管理员凭据会更新 stamp，让旧 Cookie 在下一次请求时失效。
            if (context.Principal?.FindFirstValue("stamp") != context.HttpContext.RequestServices.GetRequiredService<CatalogStore>().AdminStamp)
                context.RejectPrincipal();
            return Task.CompletedTask;
        };
    });
    builder.Services.AddAntiforgery(options =>
    {
        options.HeaderName = "X-CSRF-TOKEN";
        options.Cookie.Name = "Vernext.Csrf";
        options.Cookie.SameSite = SameSiteMode.Strict;
    });
    if (!exporting)
    {
        System.IO.Directory.CreateDirectory(Path.Combine(dataRoot, "security", "sessions"));
        builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataRoot, "security", "sessions")));
    }
    else builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
    builder.Services.AddSingleton(_ => new CatalogStore(dataRoot));
    builder.Services.AddSingleton(new ServerSettings(maxUpload, builder.Configuration["public-url"]));
    await using var app = builder.Build();
    app.MapOpenApi().ExcludeFromDescription();
    ApiEndpoints.Map(app);

    if (exporting)
    {
        // 绑定 loopback 随机端口初始化路由元数据；不访问生产数据、不要求 Web 已构建。
        app.Urls.Clear();
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var provider = app.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync(CancellationToken.None);
        document.Info.Title = "Vernext management API";
        document.Info.Version = "v1";
        var outputPath = Path.GetFullPath(args[1]);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        await using var output = File.Create(outputPath);
        await document.SerializeAsJsonAsync(output, OpenApiSpecVersion.OpenApi3_0);
        await app.StopAsync();
        return;
    }

    // 数据和签名身份必须在开始监听之前就绪；初始化失败不能留下一项看似存活的服务。
    var store = app.Services.GetRequiredService<CatalogStore>();
    app.Use(async (context, next) =>
    {
        try { await next(context); }
        catch (ApiException error)
        {
            if (context.Response.HasStarted) throw;
            context.Response.StatusCode = error.Status;
            await context.Response.WriteAsJsonAsync(new ApiProblem("about:blank", error.Code, error.Status,
                error.Message, error.Code, context.TraceIdentifier), ServerJsonContext.Default.ApiProblem);
        }
        catch (AntiforgeryValidationException)
        {
            context.Response.StatusCode = 400;
            await context.Response.WriteAsJsonAsync(new ApiProblem("about:blank", "csrf_invalid", 400,
                "会话验证已失效，请刷新页面后重试。", "csrf_invalid", context.TraceIdentifier), ServerJsonContext.Default.ApiProblem);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or CryptographicException or SqliteException)
        {
            if (context.Response.HasStarted) throw;
            app.Logger.LogError(error, "Storage or signing failed for {Path}", context.Request.Path);
            context.Response.StatusCode = 500;
            await context.Response.WriteAsJsonAsync(new ApiProblem("about:blank", "storage_failure", 500,
                "服务未完成保存或签名，请查看服务日志后重试。", "storage_failure", context.TraceIdentifier), ServerJsonContext.Default.ApiProblem);
        }
    });
    // 仅为参数绑定产生的空 400 补齐正文，业务错误由外层异常处理保留原错误码。
    app.UseStatusCodePages(async status =>
    {
        var context = status.HttpContext;
        if (context.Response.StatusCode != StatusCodes.Status400BadRequest) return;
        await context.Response.WriteAsJsonAsync(new ApiProblem("about:blank", "request_invalid", 400,
            "请求参数或正文不符合接口要求，请核对后重试。", "request_invalid", context.TraceIdentifier), ServerJsonContext.Default.ApiProblem);
    });
    app.UseAuthentication();
    EmbeddedWeb.Map(app);
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        // 监听成功后再打印实际入口；首次启动提供本次进程的初始化令牌，管理员自行设置密码。
        var settings = app.Services.GetRequiredService<ServerSettings>();
        var listeningAddresses = app.Urls.ToArray();
        var managementAddress = (settings.PublicUrl ?? listeningAddresses.FirstOrDefault() ?? "http://127.0.0.1:8765")
            .TrimEnd('/') + "/";

        Console.WriteLine();
        Console.WriteLine("Vernext Server");
        Console.WriteLine("--------------");
        Console.WriteLine($"Management console: {managementAddress}");
        if (listeningAddresses.Length > 0)
            Console.WriteLine($"Listening on: {string.Join(", ", listeningAddresses)}");
        Console.WriteLine($"Data directory: {store.Root}");
        Console.WriteLine("Storage: SQLite metadata + archive files");
        Console.WriteLine($"Administrator: {(store.Initialized ? "initialized" : "not initialized")}");
        if (!store.Initialized)
        {
            Console.WriteLine();
            Console.WriteLine("First-run setup:");
            Console.WriteLine($"{managementAddress}?setup={Uri.EscapeDataString(store.SetupToken)}");
            Console.WriteLine("Open the URL to choose the administrator username and password.");
            Console.WriteLine("No default administrator password is generated.");
        }
        Console.WriteLine("Press Ctrl+C to stop.");
    });
    await app.StartAsync();
    await app.WaitForShutdownAsync();
}

/// <summary>
/// 服务启动时固定的上传限制与外部访问根地址，供管理 API 和启动摘要使用。
/// </summary>
/// <param name="MaxUploadBytes">单个完整归档的上传字节上限。</param>
/// <param name="PublicUrl">可选外部访问根地址，用于生成客户端接入信息。</param>
internal sealed record ServerSettings(long MaxUploadBytes, string? PublicUrl);
