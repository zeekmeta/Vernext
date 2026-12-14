using System.Globalization;

namespace Vernext;

/// <summary>
/// 比较两至四段数字版本，遵循 SemVer 预发布标识的优先级并忽略构建元数据。
/// </summary>
public static class UpdateVersion
{
    /// <summary>
    /// 版本排序所需的数字段和预发布标识；省略段补零，构建元数据不参与排序。
    /// </summary>
    /// <param name="Major">主版本数字段。</param>
    /// <param name="Minor">次版本数字段，省略时为零。</param>
    /// <param name="Patch">补丁数字段，省略时为零。</param>
    /// <param name="Revision">第四个数字段，省略时为零。</param>
    /// <param name="Prerelease">点分预发布标识；空数组表示正式版。</param>
    private sealed record Parsed(ulong Major, ulong Minor, ulong Patch, ulong Revision, string[] Prerelease);

    /// <summary>
    /// 比较两个版本的先后顺序；省略的数字段按零处理。
    /// </summary>
    /// <param name="left">左侧版本，例如 1.2、1.2.3.4 或 1.2.3-rc.1。</param>
    /// <param name="right">右侧版本，遵守相同格式。</param>
    /// <returns>左侧早于、等于或晚于右侧时，分别返回负数、零或正数。</returns>
    /// <exception cref="InvalidDataException">版本为空、数字段格式非法或标识不符合版本规则。</exception>
    public static int Compare(string left, string right) => Compare(Parse(left), Parse(right));

    /// <summary>
    /// 验证版本语法并提取可比较的数字段与预发布标识。
    /// </summary>
    /// <exception cref="InvalidDataException">版本段数、数字或 SemVer 标识不合法。</exception>
    private static Parsed Parse(string text)
    {
        if (string.IsNullOrEmpty(text))
            throw new InvalidDataException("A release version is required.");
        var build = text.Split('+');
        if (build.Length > 2 || build.Length == 2 && !Identifiers(build[1], false))
            throw new InvalidDataException("Invalid SemVer build metadata.");
        var parts = build[0].Split('-', 2);
        if (parts.Length == 2 && !Identifiers(parts[1], true))
            throw new InvalidDataException("Invalid SemVer prerelease.");
        var core = parts[0].Split('.');
        if (core.Length is < 2 or > 4)
            throw new InvalidDataException("Release version must have two to four numeric parts.");
        return new Parsed(Number(core[0]), Number(core[1]), core.Length > 2 ? Number(core[2]) : 0,
            core.Length > 3 ? Number(core[3]) : 0,
            parts.Length == 2 ? parts[1].Split('.') : []);
    }

    /// <summary>
    /// 先比较数字段，再按 SemVer 比较预发布标识；正式版高于相同数字段的预发布版。
    /// </summary>
    private static int Compare(Parsed value, Parsed other)
    {
        var result = value.Major.CompareTo(other.Major);
        if (result == 0) result = value.Minor.CompareTo(other.Minor);
        if (result == 0) result = value.Patch.CompareTo(other.Patch);
        if (result == 0) result = value.Revision.CompareTo(other.Revision);
        if (result != 0) return result;
        if (value.Prerelease.Length == 0 || other.Prerelease.Length == 0)
            return (value.Prerelease.Length == 0).CompareTo(other.Prerelease.Length == 0);
        for (var index = 0; index < Math.Min(value.Prerelease.Length, other.Prerelease.Length); index++)
        {
            var left = value.Prerelease[index];
            var right = other.Prerelease[index];
            var leftNumeric = Digits(left);
            var rightNumeric = Digits(right);
            result = leftNumeric && rightNumeric ? left.Length.CompareTo(right.Length) :
                leftNumeric != rightNumeric ? (leftNumeric ? -1 : 1) : 0;
            if (result == 0) result = string.CompareOrdinal(left, right);
            if (result != 0) return result;
        }
        return value.Prerelease.Length.CompareTo(other.Prerelease.Length);
    }

    /// <summary>
    /// 读取无前导零的非负数字版本段，拒绝空值、非数字及溢出。
    /// </summary>
    private static ulong Number(string text) => Digits(text) && (text.Length == 1 || text[0] != '0') &&
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value :
        throw new InvalidDataException("Invalid numeric version component.");

    /// <summary>
    /// 判断标识是否为非空的 ASCII 数字串，避免区域相关数字进入版本协议。
    /// </summary>
    private static bool Digits(string text) => text.Length != 0 && text.All(char.IsAsciiDigit);

    /// <summary>
    /// 校验点分 SemVer 标识；预发布数字标识禁止前导零，构建元数据不受此项约束。
    /// </summary>
    private static bool Identifiers(string text, bool prerelease) => text.Split('.').All(part =>
        part.Length != 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') &&
        (!prerelease || part.Length == 1 || part[0] != '0' || !Digits(part)));
}
