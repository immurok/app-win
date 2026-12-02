using System.Security.Principal;

namespace ImmurokService.Security;

public static class SidKind
{
    /// <summary>Entra ID（Azure AD）用户 SID 的前缀：<c>S-1-12-1-&lt;对象 id 的四段&gt;</c>。</summary>
    private const string EntraUserPrefix = "S-1-12-1-";

    /// <summary>
    /// 是不是一个「人」的账户 SID：本机 / 域 / 微软账户（<c>S-1-5-21-…</c>），或 Entra ID 账户
    /// （<c>S-1-12-1-…</c>）。用来把登录界面的会话属主（SYSTEM、窗口管理器之类）排除在外。
    ///
    /// <para>不能只用 <see cref="SecurityIdentifier.IsAccountSid"/>：它只认 <c>S-1-5-21</c>，
    /// Entra 加入的机器上用户永远过不了这一关——0.7.6 因此认不出当前用户，设备不连、
    /// 客户端一直显示「等待蓝牙连接」（2026-12 用户报告，退回 0.7.5 恢复）。</para>
    /// </summary>
    public static bool IsUserSid(this SecurityIdentifier sid)
        => sid.IsAccountSid() || sid.Value.StartsWith(EntraUserPrefix, StringComparison.OrdinalIgnoreCase);
}
