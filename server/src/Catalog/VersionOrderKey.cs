using System.Globalization;
using System.Text;

namespace Vernext.Server;

/// <summary>
/// 将 SDK 版本优先级编码为 SQLite 可按 BINARY 序直接比较的 ASCII 文本。
/// </summary>
internal static class VersionOrderKey
{
    /// <summary>
    /// 校验完整版本号后忽略构建元数据，省略的数字段补零。
    /// </summary>
    /// <exception cref="InvalidDataException">版本号不符合 <see cref="UpdateVersion.Compare"/> 的语法。</exception>
    internal static string Encode(string version)
    {
        _ = UpdateVersion.Compare(version, version);
        var parts = version.Split('+', 2)[0].Split('-', 2);
        var core = parts[0].Split('.');
        var key = new StringBuilder(65);
        for (var i = 0; i < 4; i++)
        {
            var number = i < core.Length ? ulong.Parse(core[i], NumberStyles.None, CultureInfo.InvariantCulture) : 0UL;
            key.Append(number.ToString("x16", CultureInfo.InvariantCulture));
        }
        if (parts.Length == 1) return key.Append('1').ToString();

        key.Append('0');
        foreach (var id in parts[1].Split('.'))
        {
            // ! 小于标识内所有合法字符，使较短的前缀在接有下一段时仍排在长标识之前。
            key.Append('!');
            if (id.All(char.IsAsciiDigit))
                key.Append('#').Append(id.Length.ToString("x8", CultureInfo.InvariantCulture));
            else
                key.Append('$');
            key.Append(id);
        }
        return key.ToString();
    }
}
