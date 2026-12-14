using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Vernext.Publisher;

/// <summary>
/// 按服务器地址在当前用户的 Windows 凭据管理器中保存发布令牌。
/// </summary>
/// <remarks>偏好设置文件只保存非敏感选项；本类型不把令牌写入该文件。</remarks>
internal static class CredentialStore
{
    /// <summary>
    /// Windows 通用凭据类型，用于保存应用自己的令牌。
    /// </summary>
    private const uint Generic = 1;

    /// <summary>
    /// 与 Windows CREDENTIALW 对应的原生布局，字段顺序和大小由系统 ABI 决定。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        /// <summary>
        /// 原生凭据标志；本工具写入时保持为零。
        /// </summary>
        public uint Flags;
        /// <summary>
        /// 原生凭据类型；本工具使用通用凭据。
        /// </summary>
        public uint Type;
        /// <summary>
        /// 包含服务器地址的凭据标识，用于区分不同发布目标。
        /// </summary>
        public string TargetName;
        /// <summary>
        /// Windows 凭据的可选说明，本工具不写入。
        /// </summary>
        public string? Comment;
        /// <summary>
        /// Windows 返回的最后写入时间，使用 FILETIME 的原生布局。
        /// </summary>
        public long LastWritten;
        /// <summary>
        /// 令牌缓冲区的字节数，不是 UTF-16 字符数。
        /// </summary>
        public uint CredentialBlobSize;
        /// <summary>
        /// UTF-16 令牌缓冲区的原生指针；释放方式由读写操作分别管理。
        /// </summary>
        public IntPtr CredentialBlob;
        /// <summary>
        /// 凭据持久化范围；写入值 2 表示在本机保存到后续登录会话。
        /// </summary>
        public uint Persist;
        /// <summary>
        /// 原生扩展属性数量，本工具不设置扩展属性。
        /// </summary>
        public uint AttributeCount;
        /// <summary>
        /// 原生扩展属性数组的指针，本工具写入时为空。
        /// </summary>
        public IntPtr Attributes;
        /// <summary>
        /// Windows 凭据的可选目标别名，本工具不使用。
        /// </summary>
        public string? TargetAlias;
        /// <summary>
        /// 凭据关联的用户名标签；本工具固定使用 publisher。
        /// </summary>
        public string UserName;
    }

    /// <summary>
    /// 写入或覆盖指定服务器的发布令牌，并在调用完成后释放临时原生缓冲区。
    /// </summary>
    /// <param name="server">用于区分凭据的服务器绝对地址。</param>
    /// <param name="token">需要保存的发布令牌。</param>
    internal static void Save(string server, string token)
    {
        var bytes = System.Text.Encoding.Unicode.GetBytes(token);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential { Type = Generic, TargetName = Target(server), UserName = "publisher",
                CredentialBlobSize = (uint)bytes.Length, CredentialBlob = blob, Persist = 2 };
            if (!CredWrite(ref credential, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(blob); }
    }

    /// <summary>
    /// 读取指定服务器的令牌；只把凭据不存在视为未保存，其他原生错误继续抛出。
    /// </summary>
    /// <param name="server">用于区分凭据的服务器绝对地址。</param>
    /// <returns>已保存的令牌；凭据不存在时为 null。</returns>
    internal static string? Read(string server)
    {
        if (!CredRead(Target(server), Generic, 0, out var pointer))
        {
            var code = Marshal.GetLastWin32Error();
            if (code == 1168) return null;
            throw new Win32Exception(code);
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            return Marshal.PtrToStringUni(credential.CredentialBlob, checked((int)credential.CredentialBlobSize / 2));
        }
        finally { CredFree(pointer); }
    }

    /// <summary>
    /// 删除指定服务器的已保存令牌；凭据已不存在时正常返回。
    /// </summary>
    internal static void Delete(string server)
    {
        if (!CredDelete(Target(server), Generic, 0) && Marshal.GetLastWin32Error() != 1168)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    /// <summary>
    /// 规范化服务器绝对地址并添加工具前缀，生成 Windows 凭据标识。
    /// </summary>
    private static string Target(string server) => "Vernext.Publisher/" + new Uri(server).AbsoluteUri.TrimEnd('/');

    /// <summary>
    /// 调用 Windows 写入凭据；失败原因通过最后一个 Win32 错误读取。
    /// </summary>
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, uint flags);
    /// <summary>
    /// 调用 Windows 读取凭据；成功返回的内存必须使用 CredFree 释放。
    /// </summary>
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    /// <summary>
    /// 调用 Windows 删除指定目标和类型的凭据。
    /// </summary>
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);
    /// <summary>
    /// 释放 Windows 凭据 API 返回的内存，不用于释放本工具自行分配的缓冲区。
    /// </summary>
    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
