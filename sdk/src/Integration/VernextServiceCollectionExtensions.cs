using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vernext.Directory;

namespace Vernext;

/// <summary>
/// 将更新组件注册到标准 .NET 容器，不创建 Host 或提前解析服务。
/// </summary>
/// <remarks>
/// 注册只组合组件，不取得运行租约、不订阅宿主退出。需要生命周期集成时，由对应框架的适配统一接线，
/// 管理器与手动创建使用相同契约，已返回交接对象由调用方独立持有。
/// </remarks>
public static class VernextServiceCollectionExtensions
{
    /// <summary>
    /// 注册单例更新管理器及缺失的默认组件，使用 JSON 更新地址。
    /// </summary>
    /// <param name="services">服务集合；自定义单接口注册可放在本调用前后。</param>
    /// <param name="updateUrl">完整更新信息地址。</param>
    /// <param name="options">可选默认配置；集合在注册时复制，容器已有的 UpdateOptions 注册优先。</param>
    /// <returns>原服务集合。</returns>
    public static IServiceCollection AddVernext(this IServiceCollection services, Uri updateUrl, UpdateOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(updateUrl);
        return Register(services, options ?? new UpdateOptions(), updateUrl);
    }

    /// <summary>
    /// 注册单例管理器及默认组件；默认检查器在解析时使用容器最终选定的配置。
    /// </summary>
    /// <param name="services">服务集合；默认服务使用 TryAdd，不覆盖已有注册。</param>
    /// <param name="options">可选配置；仅在容器尚未注册 UpdateOptions 时作为默认值。</param>
    /// <returns>原服务集合；未提供来源配置或自定义检查器时，解析管理器会明确失败。</returns>
    public static IServiceCollection AddVernext(this IServiceCollection services, UpdateOptions? options = null)
        => Register(services, options ?? new UpdateOptions(), null);

    /// <summary>
    /// 向标准容器注册缺失的默认组件与单例管理器，保持用户已有的单服务注册。
    /// </summary>
    /// <param name="services">待注册的标准服务集合。</param>
    /// <param name="options">容器尚未注册 UpdateOptions 时使用的默认配置。</param>
    /// <param name="updateUrl">显式清单地址；为空时按服务配置构造检查器，或由应用提供检查器。</param>
    /// <returns>原服务集合；此阶段不解析服务或执行业务操作。</returns>
    private static IServiceCollection Register(IServiceCollection services, UpdateOptions options, Uri? updateUrl)
    {
        ArgumentNullException.ThrowIfNull(services);
        // TryAdd 保留先注册的自定义实现；后注册的 AddSingleton 按标准容器规则
        // 成为单服务解析结果。以下工厂在解析时才执行，不在注册阶段创建管理器。
        services.TryAddSingleton(options.Snapshot());
        services.TryAddSingleton<IUpdateChecker>(provider =>
            JsonUpdateChecker.FromOptions(provider.GetRequiredService<UpdateOptions>(), updateUrl));
        services.TryAddSingleton<IUpdateFileProvider>(provider =>
        {
            var settings = provider.GetRequiredService<UpdateOptions>();
            return new UpdateFileDownloader(directory: settings.DownloadDirectory, maxBytes: settings.MaxDownloadBytes,
                maxCacheBytes: settings.MaxCacheBytes, cacheRetention: settings.CacheRetention);
        });
        services.TryAddSingleton<IUpdateFileVerifier, Sha256Verifier>();
        // 具体类型供需要运行租约的应用使用，接口供管理器使用，两者指向同一执行器。
        services.TryAddSingleton<DirectoryUpdateExecutor>(provider => new(provider.GetRequiredService<UpdateOptions>()));
        services.TryAddSingleton<IUpdateExecutor>(provider => provider.GetRequiredService<DirectoryUpdateExecutor>());
        services.TryAddSingleton<IUpdateManager, UpdateManager>();
        return services;
    }
}
