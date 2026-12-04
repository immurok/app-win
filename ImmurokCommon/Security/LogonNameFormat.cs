using System;

namespace ImmurokCommon.Security;

/// <summary>
/// 「密码登录 / 解锁」用的账户名怎么写，纯字符串逻辑（取值在客户端的 LogonName 里）。
///
/// <list type="bullet">
/// <item>本机账户 / 微软账户：裸用户名（Credential Provider 用计算机名当域）。</item>
/// <item>AD 域账户：<c>DOMAIN\user</c>。</item>
/// <item>Entra ID 账户：<c>AzureAD\user@contoso.com</c>——云账户按 UPN 登录。</item>
/// </list>
///
/// 是不是 Entra 账户看 SID（<c>S-1-12-1-…</c>），不看域名：混合身份（本地 AD 同步到 Entra、
/// 电脑只加入 Entra）的用户，Windows 报的域是本地 AD 的短域名（whoami 显示 <c>CORP\alice</c>），
/// 只认 <c>AzureAD</c> 这个域名会把他当成普通域账户，而机器并不在那个域里。
/// </summary>
public static class LogonNameFormat
{
    public const string EntraDomain = "AzureAD";
    private const string EntraUserSidPrefix = "S-1-12-1-";

    public static bool IsEntraAccount(string? sid, string? domain)
        => (sid is not null && sid.StartsWith(EntraUserSidPrefix, StringComparison.OrdinalIgnoreCase)) ||
           string.Equals(domain, EntraDomain, StringComparison.OrdinalIgnoreCase);

    /// <param name="user">短用户名（<c>Environment.UserName</c>）。</param>
    /// <param name="domain">Windows 报的域（<c>Environment.UserDomainName</c>）。</param>
    /// <param name="machine">计算机名。</param>
    /// <param name="sid">当前用户的 SID 字符串，取不到传 null。</param>
    /// <param name="upn">当前用户的 UPN，取不到传 null。</param>
    public static string Compose(string user, string? domain, string machine, string? sid, string? upn)
    {
        if (IsEntraAccount(sid, domain))
        {
            if (!string.IsNullOrEmpty(upn) && upn.Contains('@')) return $"{EntraDomain}\\{upn}";
            // 取不到 UPN：没有更好的写法，照 Windows 报的来。
            return string.IsNullOrEmpty(domain) ? user : $"{domain}\\{user}";
        }

        if (string.IsNullOrEmpty(domain) ||
            string.Equals(domain, machine, StringComparison.OrdinalIgnoreCase))
            return user;

        return $"{domain}\\{user}";
    }
}
