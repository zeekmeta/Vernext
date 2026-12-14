namespace Vernext;

/// <summary>
/// 获取发布信息并按来源策略选择本次更新，返回的候选不会被管理器再次筛选。
/// </summary>
public interface IUpdateChecker
{
    /// <summary>
    /// 检查是否存在适用于当前应用的更新。
    /// </summary>
    /// <param name="currentVersion">当前应用版本；自定义实现决定比较和选择策略。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>最新发布及来源决定的版本关系。网络、协议和验证错误应抛出，不得伪装成无更新。</returns>
    Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default);

    /// <summary>
    /// 查询当前来源的一页发布说明；不提供历史的来源无需实现，返回空引用。
    /// </summary>
    /// <param name="offset">从零开始的记录偏移。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>空引用表示不支持；空列表表示暂无记录；请求失败应抛出异常。</returns>
    Task<UpdateHistory?> GetHistoryAsync(int offset = 0, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<UpdateHistory?>(null);
    }
}
