using System;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using ImmurokCommon.Security;

namespace ImmurokClient.Services;

/// <summary>
/// 当前用户用于「密码登录 / 解锁」的账户名，随 PASS:SET 交给 Service，最终由 Credential Provider
/// 拆成域 + 用户名提交给 LSA。写法规则在 <see cref="LogonNameFormat"/>（有单元测试），这里只取值。
///
/// 以前一律传 <see cref="Environment.UserName"/>，CP 再套上计算机名，域账户于是被当成
/// 同名本机账户去验密码，必然「密码不正确」（GitHub app-win #2）。之后按域名认 Entra 账户，
/// 又漏了混合身份：Windows 报的域是本地 AD 的短域名，不是 AzureAD（2026-12 用户报告）。
/// </summary>
public static class LogonName
{
    private const int NameUserPrincipal = 8;

    public static string Current()
        => LogonNameFormat.Compose(Environment.UserName, Environment.UserDomainName,
            Environment.MachineName, CurrentSid(), UserPrincipalName());

    /// <summary>
    /// 界面上显示的账户：短名后面带上用户认得的那个名字。微软账户的短名是 Windows 按邮箱前
    /// 5 个字符自动起的，Entra 账户的短名也不是登录时输的 UPN，用户都会以为是别人的账户
    /// （2026-12 用户报告）。只给人看，不参与登录。
    /// </summary>
    public static string Display()
    {
        string user = Environment.UserName;
        string? alias = IsEntraAccount() ? UserPrincipalName() : LogonCheck.MicrosoftAccountEmail();
        return string.IsNullOrEmpty(alias) || string.Equals(alias, user, StringComparison.OrdinalIgnoreCase)
            ? user
            : $"{user} ({alias})";
    }

    /// <summary>当前用户是不是 Entra ID 账户（含混合身份）。看 SID，不看域名。</summary>
    public static bool IsEntraAccount()
        => LogonNameFormat.IsEntraAccount(CurrentSid(), Environment.UserDomainName);

    private static string? CurrentSid()
    {
        try
        {
            using WindowsIdentity id = WindowsIdentity.GetCurrent();
            return id.User?.Value;
        }
        catch (Exception) { return null; }
    }

    private static string? UserPrincipalName()
    {
        try
        {
            var sb = new StringBuilder(512);
            uint size = (uint)sb.Capacity;
            return GetUserNameExW(NameUserPrincipal, sb, ref size) && sb.ToString().Contains('@')
                ? sb.ToString()
                : null;
        }
        catch (Exception) { return null; }
    }

    [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool GetUserNameExW(int nameFormat, StringBuilder lpNameBuffer, ref uint nSize);
}
