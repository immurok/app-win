using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace ImmurokService.Security;

/// <summary>
/// 登录密码（可选带用户名）存于 Windows Credential Manager（Generic Credential）。
/// 对应 macOS 的 Keychain <c>com.immurok.password</c>。解锁时由 Service 读取后经 CP 管道下发。
///
/// 每个 Windows 用户一条（目标名带 SID），读写的都是当前用户（<see cref="UserProfiles"/>）那一条：
/// 以前全机只有一条 <c>immurok/login</c>，同机第二个用户看到的是第一个用户的「已配置」。
/// </summary>
public sealed class CredentialStore
{
    /// <summary>旧版的全机目标名；现在的目标名是它加上 <c>/&lt;SID&gt;</c>。</summary>
    private const string LegacyTarget = "immurok/login";
    private readonly ILogger<CredentialStore> _log;
    private readonly UserProfiles _profiles;

    public CredentialStore(ILogger<CredentialStore> log, UserProfiles profiles)
    {
        _log = log;
        _profiles = profiles;
    }

    private static string TargetFor(System.Security.Principal.SecurityIdentifier sid) => $"{LegacyTarget}/{sid.Value}";

    /// <summary>当前用户的目标名；没有当前用户时为 null。</summary>
    private string? Target => _profiles.ActiveSid is { } sid ? TargetFor(sid) : null;

    public bool HasPassword() => TryRead(out _, out _);

    public bool Save(string username, string password)
    {
        if (Target is not { } target)
        {
            _log.LogError("没有当前用户（控制台上没人登录），登录密码无处可存");
            return false;
        }
        return Write(target, username, password);
    }

    private bool Write(string target, string username, string password)
    {
        byte[] blob = Encoding.Unicode.GetBytes(password);
        var handle = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var cred = new CREDENTIAL
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = target,
                UserName = username,
                CredentialBlob = handle.AddrOfPinnedObject(),
                CredentialBlobSize = (uint)blob.Length,
                Persist = CRED_PERSIST_LOCAL_MACHINE,
            };
            if (CredWrite(ref cred, 0)) return true;
            _log.LogError("CredWrite 失败: {Err}", Marshal.GetLastWin32Error());
            return false;
        }
        finally
        {
            handle.Free();
            Array.Clear(blob);
        }
    }

    /// <summary>读取用户名与密码。失败返回 false。</summary>
    public bool TryRead(out string username, out string password)
    {
        username = "";
        password = "";
        return Target is { } target && Read(target, out username, out password);
    }

    private static bool Read(string target, out string username, out string password)
    {
        username = "";
        password = "";
        if (!CredRead(target, CRED_TYPE_GENERIC, 0, out IntPtr credPtr))
            return false;
        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(credPtr);
            username = cred.UserName ?? "";
            if (cred.CredentialBlobSize > 0 && cred.CredentialBlob != IntPtr.Zero)
            {
                byte[] blob = new byte[cred.CredentialBlobSize];
                Marshal.Copy(cred.CredentialBlob, blob, 0, blob.Length);
                password = Encoding.Unicode.GetString(blob);
                Array.Clear(blob);
            }
            return true;
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    public void Clear()
    {
        if (Target is not { } target) return;
        if (!CredDelete(target, CRED_TYPE_GENERIC, 0))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != ERROR_NOT_FOUND)
                _log.LogWarning("CredDelete 失败: {Err}", err);
        }
    }

    /// <summary>旧版全机那一条里存的用户名（用来认出它是谁的）；没有旧条目返回 null。</summary>
    public string? LegacyUserName() => Read(LegacyTarget, out string user, out _) ? user : null;

    public bool HasLegacy => Read(LegacyTarget, out _, out _);

    /// <summary>把旧版全机那一条挪到 <paramref name="sid"/> 名下（他已有自己的就不覆盖），然后删掉旧条目。</summary>
    public void MigrateLegacy(System.Security.Principal.SecurityIdentifier sid)
    {
        if (!Read(LegacyTarget, out string user, out string pass)) return;
        string target = TargetFor(sid);
        if (!Read(target, out _, out _) && !Write(target, user, pass))
            return; // 没写成就留着旧条目，下次再试
        CredDelete(LegacyTarget, CRED_TYPE_GENERIC, 0);
        _log.LogInformation("旧版全机登录密码已迁移到用户名下");
    }

    /// <summary>
    /// 不依赖 DI 的删除入口，供卸载清理使用（<c>ImmurokService.exe --clear-credential</c>）。
    /// 凭据以 CRED_PERSIST_LOCAL_MACHINE 写在服务账户（LocalSystem）名下，只有同一身份能删；
    /// 调用方（Program.cs）负责保证当前进程是 SYSTEM，否则删的是别人的凭据集。
    /// 本就不存在也视为成功。
    /// </summary>
    public static bool DeleteStored()
    {
        bool ok = CredDelete(LegacyTarget, CRED_TYPE_GENERIC, 0) || Marshal.GetLastWin32Error() == ERROR_NOT_FOUND;

        // 各用户名下的条目：immurok/login/<SID>。
        if (!CredEnumerate(LegacyTarget + "/*", 0, out uint count, out IntPtr list))
            return ok && Marshal.GetLastWin32Error() == ERROR_NOT_FOUND;
        try
        {
            for (int i = 0; i < count; i++)
            {
                var cred = Marshal.PtrToStructure<CREDENTIAL>(Marshal.ReadIntPtr(list, i * IntPtr.Size));
                if (!CredDelete(cred.TargetName, CRED_TYPE_GENERIC, 0)) ok = false;
            }
        }
        finally { CredFree(list); }
        return ok;
    }

    // ---- P/Invoke ----
    private const uint CRED_TYPE_GENERIC = 1;
    private const uint CRED_PERSIST_LOCAL_MACHINE = 2;
    private const int ERROR_NOT_FOUND = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string UserName;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CredWriteW")]
    private static extern bool CredWrite(ref CREDENTIAL credential, uint flags);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CredReadW")]
    private static extern bool CredRead(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CredDeleteW")]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CredEnumerateW")]
    private static extern bool CredEnumerate(string? filter, uint flags, out uint count, out IntPtr credentials);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
