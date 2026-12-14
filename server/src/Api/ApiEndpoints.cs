using System.Net.Mime;
using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Net.Http.Headers;

namespace Vernext.Server;

/// <summary>
/// 将管理请求映射为目录操作，统一处理会话与应用级发布令牌。
/// </summary>
/// <remarks>
/// 管理 API 的命名与 DTO 用于生成 Web/Publisher 客户端；业务约束由 CatalogStore 维护。
/// 客户端检查和归档下载是独立的公开入口，不要求持有管理员会话或发布令牌。
/// </remarks>
internal static class ApiEndpoints
{
    /// <summary>
    /// 签名清单链接到的公共归档下载端点。
    /// </summary>
    private const string DownloadArtifactEndpoint = "DownloadArtifact";

    /// <summary>
    /// 注册管理、会话及公开更新端点，将请求交给 CatalogStore 执行业务规则。
    /// </summary>
    internal static void Map(WebApplication app)
    {
        app.MapGet("/health/live", () => TypedResults.Text("live")).ExcludeFromDescription();
        app.MapGet("/health/ready", (CatalogStore store) => store.Initialized ? Results.Text("ready") : Results.StatusCode(503)).ExcludeFromDescription();

        app.MapGet("/api/session", (HttpContext context, CatalogStore store, IAntiforgery csrf) =>
        {
            var tokens = csrf.GetAndStoreTokens(context);
            return TypedResults.Ok(new SessionView(store.Initialized, context.User.Identity?.IsAuthenticated == true,
                context.User.Identity?.Name, tokens.RequestToken!));
        }).WithName("GetSession");
        app.MapPost("/api/setup", async (SetupRequest request, HttpContext context, CatalogStore store, IAntiforgery csrf) =>
        {
            await csrf.ValidateRequestAsync(context);
            await store.SetupAsync(request, context.RequestAborted);
            await SignInAsync(context, request.Username, store);
            return TypedResults.NoContent();
        }).WithName("Setup");
        app.MapPost("/api/login", async (CredentialsRequest request, HttpContext context, CatalogStore store, IAntiforgery csrf) =>
        {
            await csrf.ValidateRequestAsync(context);
            if (!store.Authenticate(request.Username, request.Password))
                throw new ApiException(401, "credentials_invalid", "账号或密码不正确。");
            await SignInAsync(context, request.Username, store);
            return TypedResults.NoContent();
        }).WithName("Login");
        app.MapPost("/api/logout", async (HttpContext context, IAntiforgery csrf) =>
        {
            await csrf.ValidateRequestAsync(context);
            await context.SignOutAsync();
            return TypedResults.NoContent();
        }).WithName("Logout");
        app.MapGet("/api/system", async (HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, administrator: true);
            return TypedResults.Ok(new ServiceView(typeof(ApiEndpoints).Assembly.GetName().Version!.ToString(3),
                store.Root, app.Urls.ToArray()));
        }).WithName("GetSystem");
        app.MapPut("/api/system/administrator", async (AdminRequest request, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, administrator: true);
            await store.UpdateAdministratorAsync(request, context.RequestAborted);
            await SignInAsync(context, request.Username, store);
            return TypedResults.NoContent();
        }).WithName("UpdateAdministrator");

        app.MapGet("/api/apps", async (HttpContext context, CatalogStore store) =>
        {
            var scope = await AuthorizeAsync(context, store);
            return TypedResults.Ok(store.ListApps(scope));
        }).WithName("ListApps");
        app.MapGet("/api/app-options", async (HttpContext context, CatalogStore store) =>
        {
            var onlyApp = await AuthorizeAsync(context, store);
            return TypedResults.Ok(store.ListAppOptions(onlyApp));
        }).WithName("ListAppOptions");
        app.MapPost("/api/apps", async (CreateAppRequest request, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, administrator: true);
            return TypedResults.Ok(await store.CreateAsync(request, context.RequestAborted));
        }).WithName("CreateApp");
        app.MapGet("/api/apps/{appId}", async (string appId, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId);
            return TypedResults.Ok(store.GetApp(appId));
        }).WithName("GetApp");
        app.MapPatch("/api/apps/{appId}", async (string appId, EditAppRequest request, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId, administrator: true);
            return TypedResults.Ok(await store.EditAsync(appId, request, context.RequestAborted));
        }).WithName("EditApp");
        app.MapGet("/api/apps/{appId}/integration", async (string appId, HttpContext context, CatalogStore store, ServerSettings settings) =>
        {
            await AuthorizeAsync(context, store, appId);
            var catalog = store.GetAppInfo(appId);
            var root = settings.PublicUrl ?? $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}/";
            return TypedResults.Ok(new IntegrationView(root.TrimEnd('/') + "/", appId, catalog.PublicKeyPem, catalog.Channels));
        }).WithName("GetIntegration");
        app.MapGet("/api/apps/{appId}/tokens", async (string appId, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId, administrator: true);
            return TypedResults.Ok(store.Tokens(appId));
        }).WithName("ListTokens");
        app.MapPost("/api/apps/{appId}/tokens", async (string appId, TokenRequest request, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId, administrator: true);
            return TypedResults.Ok(await store.CreateTokenAsync(appId, request, context.RequestAborted));
        }).WithName("CreateToken");
        app.MapDelete("/api/apps/{appId}/tokens/{tokenId}", async (string appId, string tokenId, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId, administrator: true);
            await store.RevokeTokenAsync(appId, tokenId, context.RequestAborted);
            return TypedResults.NoContent();
        }).WithName("RevokeToken");

        app.MapGet("/api/apps/{appId}/releases", async (string appId, int? offset, int? limit, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId);
            if (offset < 0) throw new ApiException(400, "offset_invalid", "分页偏移不能为负。");
            if (limit is < 1 or > 200) throw new ApiException(400, "limit_invalid", "每页记录数需要在 1～200 之间。");
            return TypedResults.Ok(store.ListReleases(appId, offset ?? 0, limit ?? 50));
        }).WithName("ListReleases").Produces<ApiProblem>(400);
        app.MapPost("/api/apps/{appId}/releases", async (string appId, DraftRequest request, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId);
            return TypedResults.Ok(await store.CreateDraftAsync(appId, request, context.RequestAborted));
        }).WithName("CreateDraft");
        app.MapGet("/api/apps/{appId}/release-by-version", async (string appId, string version, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId);
            return TypedResults.Ok(store.FindReleaseByVersion(appId, version));
        }).WithName("GetReleaseByVersion").Produces<ApiProblem>(400).Produces<ApiProblem>(404);
        app.MapGet("/api/apps/{appId}/releases/{releaseId}", async (string appId, string releaseId, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId);
            return TypedResults.Ok(store.Release(appId, releaseId));
        }).WithName("GetRelease");
        app.MapPatch("/api/apps/{appId}/releases/{releaseId}", async (string appId, string releaseId, EditDraftRequest request,
            HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId);
            return TypedResults.Ok(await store.EditDraftAsync(appId, releaseId, request, context.RequestAborted));
        }).WithName("EditDraft");
        app.MapDelete("/api/apps/{appId}/releases/{releaseId}", async (string appId, string releaseId, long revision,
            HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId);
            await store.DeleteDraftAsync(appId, releaseId, revision, context.RequestAborted);
            return TypedResults.NoContent();
        }).WithName("DeleteDraft");
        app.MapPut("/api/apps/{appId}/releases/{releaseId}/artifacts/{rid}", async (string appId, string releaseId,
            string rid, long revision, string fileName, string format, HttpContext context, CatalogStore store, ServerSettings settings) =>
        {
            // 直接流式读取请求体，不做表单文件绑定。DisableAntiforgery 关闭端点自动检查，
            // Cookie 会话的 CSRF 仍由下面的 AuthorizeAsync 显式验证。
            await AuthorizeAsync(context, store, appId);
            return TypedResults.Ok(await store.UploadAsync(appId, releaseId, rid, revision, fileName, format,
                context.Request.Body, settings.MaxUploadBytes, context.RequestAborted));
        }).WithName("UploadArtifact").Accepts<byte[]>(MediaTypeNames.Application.Octet).DisableAntiforgery();
        app.MapPut("/api/apps/{appId}/releases/{releaseId}/publications/{channel}", async (string appId, string releaseId,
            string channel, PublishReleaseRequest request, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId);
            return TypedResults.Ok(await store.PublishAsync(appId, releaseId, channel, request, context.RequestAborted));
        }).WithName("Publish");
        app.MapPut("/api/apps/{appId}/releases/{releaseId}/publications/{channel}/forced", async (string appId, string releaseId,
            string channel, UpdateForcedRequest request, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId);
            return TypedResults.Ok(await store.SetForcedAsync(appId, releaseId, channel, request.Revision, request.IsForced, context.RequestAborted));
        }).WithName("SetForced");
        app.MapGet("/api/apps/{appId}/releases/{releaseId}/publication-impact", async (string appId, string releaseId,
            HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId);
            return TypedResults.Ok(store.ReadPublicationImpact(appId, releaseId));
        }).WithName("GetPublicationImpact");
        app.MapDelete("/api/apps/{appId}/releases/{releaseId}/publications/{channel}", async (string appId, string releaseId,
            string channel, long revision, HttpContext context, CatalogStore store) =>
        {
            await AuthorizeAsync(context, store, appId);
            return TypedResults.Ok(await store.WithdrawAsync(appId, releaseId, channel, revision, context.RequestAborted));
        }).WithName("Withdraw");

        app.MapGet("/api/updates/{appId}/channels", (string appId, HttpContext context, CatalogStore store) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return TypedResults.Ok(new UpdateChannels { Channels = store.GetAppInfo(appId).Channels });
        }).ExcludeFromDescription();
        app.MapGet("/api/updates/{appId}/{channel}/{rid}", (string appId, string channel, string rid,
            HttpContext context, CatalogStore store, LinkGenerator links) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var manifestUri = new Uri(context.Request.GetEncodedUrl());
            var response = store.ReadUpdate(appId, channel, rid, artifactId =>
            {
                var path = links.GetPathByName(context, DownloadArtifactEndpoint, new RouteValueDictionary { ["artifactId"] = artifactId })
                    ?? throw new InvalidOperationException("The artifact download route could not be generated.");
                return manifestUri.MakeRelativeUri(new Uri(manifestUri, path)).OriginalString;
            });
            return Results.Bytes(response, MediaTypeNames.Application.Json);
        }).ExcludeFromDescription();
        app.MapGet("/api/updates/{appId}/{channel}/{rid}/history", (string appId, string channel, string rid, int? offset, HttpContext context, CatalogStore store) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Bytes(store.ReadHistory(appId, channel, rid, offset ?? 0), MediaTypeNames.Application.Json);
        }).ExcludeFromDescription();
        app.MapGet("/api/artifacts/{artifactId}", (string artifactId, CatalogStore store) =>
        {
            var found = store.FindPublishedArtifact(artifactId);
            if (found is null) throw new ApiException(404, "artifact_missing", "归档不存在或尚未发布。");
            return TypedResults.PhysicalFile(found.Value.Path, MediaTypeNames.Application.Octet,
                entityTag: new EntityTagHeaderValue("\"" + found.Value.Artifact.Sha256 + "\""), enableRangeProcessing: true);
        }).WithName(DownloadArtifactEndpoint).ExcludeFromDescription();
    }

    /// <summary>
    /// 返回令牌限定的应用标识；管理员返回 null，表示查询不按单个应用过滤。
    /// </summary>
    /// <remarks>
    /// 浏览器会话依靠 Cookie，写请求额外验证 CSRF；发布工具显式携带 Bearer 令牌，
    /// 只能操作令牌所属应用，不能管理管理员账号、应用身份或发布令牌。
    /// </remarks>
    private static async Task<string?> AuthorizeAsync(HttpContext context, CatalogStore store, string? appId = null, bool administrator = false)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            return null;
        }
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(401, "authentication_required", "请登录或配置发布令牌。");
        var scope = store.FindTokenApp(header[7..]);
        if (scope is null) throw new ApiException(401, "token_invalid", "发布令牌无效或已撤销。");
        if (administrator || appId is not null && scope != appId)
            throw new ApiException(403, "permission_denied", "此凭据没有该操作权限。");
        return scope;
    }

    /// <summary>
    /// 签发绑定当前管理员安全戳的 Cookie 会话，便于凭据变更后使旧会话失效。
    /// </summary>
    private static Task SignInAsync(HttpContext context, string username, CatalogStore store) =>
        context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, username), new Claim("stamp", store.AdminStamp!)],
                CookieAuthenticationDefaults.AuthenticationScheme)));
}
