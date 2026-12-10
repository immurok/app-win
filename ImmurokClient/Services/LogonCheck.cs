using System;
using System.Runtime.InteropServices;

namespace ImmurokClient.Services;

/// <summary>
/// 保存登录密码之前，先问一次 LSA：「这个账户名 + 密码」锁屏解锁时会不会被接受。
///
/// 以前 PASS:SET 只存不验，输错密码也显示「已保存」，要到锁屏触摸才发现解不开。
/// 微软账户尤其容易中招（2026-11 实测）：本机验证密码只比对本地缓存，不联网——
/// 在网页上改过密码、或装机时用验证码登录从没输过密码的机器，正确的账户密码也会被拒，
/// 直到在锁屏用密码联网登录过一次。换成 <c>MicrosoftAccount\邮箱</c> 的写法结果一样。
///
/// 只有明确的「用户名或密码不正确」（1326）才算拒绝；其它失败（账户限制、锁定、
/// 找不到登录服务器等）不下结论，照旧保存，免得把本来能用的环境挡在外面。
/// Entra ID 账户同样验（2026-12-04 起）：纯云端账户实测 <c>AzureAD\UPN</c> + 正确密码被接受；
/// 之前不验，PIN 也能存进去，要到锁屏才发现解不开。混合身份（本地 AD 同步）没有实测过，
/// 但这里问的和锁屏时是同一个判断，这里被拒的组合锁屏时也过不了。
/// </summary>
public static class LogonCheck
{
    public enum Result { Accepted, Rejected, Inconclusive }

    private const int Logon32LogonUnlock = 7;       // 与 Credential Provider 提交的登录类型一致
    private const int Logon32ProviderDefault = 0;
    private const int ErrorLogonFailure = 1326;

    /// <summary>
    /// 本次运行里最近一次校验的结果，给「导出调试信息」用：密码框不写日志，
    /// 用户说「存不进去」时以前没有任何痕迹可查。只有结论和 Win32 错误码，不含账户名和密码。
    /// </summary>
    public static string? LastOutcome { get; private set; }

    /// <param name="logonName"><see cref="LogonName.Current"/> 的返回值：裸用户名或 <c>域\用户名</c>。</param>
    public static Result Verify(string logonName, string password)
    {
        int i = logonName.IndexOf('\\');
        // 裸用户名：CP 会套上计算机名，这里用同样的域，保证验的就是解锁时提交的那一组。
        string domain = i < 0 ? Environment.MachineName : logonName[..i];
        string user = i < 0 ? logonName : logonName[(i + 1)..];
        try
        {
            if (LogonUserW(user, domain, password, Logon32LogonUnlock, Logon32ProviderDefault, out IntPtr token))
            {
                CloseHandle(token);
                LastOutcome = "accepted";
                return Result.Accepted;
            }
            int err = Marshal.GetLastWin32Error();
            bool rejected = err == ErrorLogonFailure;
            LastOutcome = $"{(rejected ? "rejected" : "inconclusive")} (error {err})";
            return rejected ? Result.Rejected : Result.Inconclusive;
        }
        catch (Exception ex)
        {
            LastOutcome = $"inconclusive ({ex.GetType().Name})";
            return Result.Inconclusive;
        }
    }

    /// <summary>当前用户是不是关联了微软账户的本机账户（决定拒绝时给哪一段提示）。</summary>
    public static bool IsMicrosoftAccount() => ReadInternetIdentity(out _);

    /// <summary>
    /// 关联的微软账户邮箱，不是微软账户或取不到时返回 null。只给界面显示用：微软账户的本机短名是
    /// Windows 按邮箱前 5 个字符自动起的，用户平时用邮箱 + PIN 登录从没见过，会以为是别人的账户
    /// （2026-12 用户报告）。
    /// </summary>
    public static string? MicrosoftAccountEmail()
        => ReadInternetIdentity(out string? email) && !string.IsNullOrEmpty(email) ? email : null;

    private static bool ReadInternetIdentity(out string? principalName)
    {
        principalName = null;
        IntPtr buf = IntPtr.Zero;
        try
        {
            if (NetUserGetInfo(null, Environment.UserName, 24, out buf) != 0 || buf == IntPtr.Zero) return false;
            var info = Marshal.PtrToStructure<UserInfo24>(buf);
            if (!info.InternetIdentity) return false;
            principalName = info.InternetPrincipalName;
            return true;
        }
        catch (Exception) { return false; }
        finally { if (buf != IntPtr.Zero) NetApiBufferFree(buf); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo24
    {
        [MarshalAs(UnmanagedType.Bool)] public bool InternetIdentity;
        public uint Flags;
        public string? InternetProviderName;
        public string? InternetPrincipalName;
        public IntPtr UserSid;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUserW(string user, string domain, string password,
        int logonType, int logonProvider, out IntPtr token);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetInfo(string? server, string user, int level, out IntPtr buf);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buf);
}
