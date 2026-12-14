using System.Net.Mime;
using System.Security.Cryptography;

namespace Vernext.Server;

/// <summary>
/// 将编译嵌入程序集的管理台资源映射为 HTTP 响应，并处理 SPA 页面回退与缓存。
/// </summary>
internal static class EmbeddedWeb
{
    /// <summary>
    /// 描述一个嵌入资源的名称、媒体类型、内容摘要与长期缓存策略。
    /// </summary>
    /// <param name="Name">程序集中的完整嵌入资源名称。</param>
    /// <param name="ContentType">HTTP 响应媒体类型。</param>
    /// <param name="ETag">由内容摘要构成的带引号实体标签。</param>
    /// <param name="Immutable">资源文件名是否携带构建摘要，允许长期缓存。</param>
    private sealed record Resource(string Name, string ContentType, string ETag, bool Immutable);
    /// <summary>
    /// 持有 Web 静态资源的服务程序集，不依赖外部 wwwroot 文件。
    /// </summary>
    private static readonly System.Reflection.Assembly Assembly = typeof(EmbeddedWeb).Assembly;
    /// <summary>
    /// 启动时加载的只读使用资源索引，键为区分大小写的 Web 相对路径。
    /// </summary>
    private static readonly Dictionary<string, Resource> Resources = Load();

    /// <summary>
    /// 映射静态资源与已知 SPA 路由，保留 API、健康检查及缺失资源的 404 语义。
    /// </summary>
    internal static void Map(WebApplication app)
    {
        app.MapGet("/{**path}", async (HttpContext context, string? path) =>
        {
            path ??= "";
            if (path.StartsWith("api/", StringComparison.Ordinal) || path.StartsWith("health/", StringComparison.Ordinal))
            { context.Response.StatusCode = 404; return; }
            if (!Resources.TryGetValue(path, out var resource))
            {
                // SPA 回退只覆盖已知页面导航，缺少的资源不能伪装成 HTML。
                if (path == "" || path == "apps" || path.StartsWith("apps/", StringComparison.Ordinal) && !Path.HasExtension(path))
                    Resources.TryGetValue("index.html", out resource);
                if (resource is null) { context.Response.StatusCode = 404; return; }
            }
            context.Response.Headers.CacheControl = resource.Immutable ? "public,max-age=31536000,immutable" : "no-cache";
            context.Response.Headers.ETag = resource.ETag;
            context.Response.Headers.XContentTypeOptions = "nosniff";
            if (context.Request.Headers.IfNoneMatch == resource.ETag) { context.Response.StatusCode = 304; return; }
            context.Response.ContentType = resource.ContentType;
            await using var input = Assembly.GetManifestResourceStream(resource.Name)!;
            context.Response.ContentLength = input.Length;
            await input.CopyToAsync(context.Response.Body, context.RequestAborted);
        }).ExcludeFromDescription();
    }

    /// <summary>
    /// 读取嵌入资源名称并计算 ETag，带构建摘要的 assets 资源采用长期缓存。
    /// </summary>
    private static Dictionary<string, Resource> Load()
    {
        var resources = new Dictionary<string, Resource>(StringComparer.Ordinal);
        foreach (var name in Assembly.GetManifestResourceNames().Where(n => n.StartsWith("web/", StringComparison.Ordinal)))
        {
            var path = name[4..].Replace('\\', '/');
            using var stream = Assembly.GetManifestResourceStream(name)!;
            var type = Path.GetExtension(path) switch
            {
                ".html" => MediaTypeNames.Text.Html, ".js" => "text/javascript", ".css" => "text/css",
                ".svg" => "image/svg+xml", ".png" => "image/png", ".ico" => "image/x-icon",
                ".woff2" => "font/woff2", _ => MediaTypeNames.Application.Octet
            };
            resources[path] = new Resource(name, type, "\"" + Convert.ToHexString(SHA256.HashData(stream)) + "\"",
                path.StartsWith("assets/", StringComparison.Ordinal));
        }
        return resources;
    }
}
