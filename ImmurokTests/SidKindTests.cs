using System.Security.Principal;
using ImmurokService.Security;
using Xunit;

namespace ImmurokTests;

/// <summary>
/// 「当前用户」只认人的账户。0.7.6 用 IsAccountSid 判断，把 Entra ID 账户（S-1-12-1-…）也排除了，
/// 这类用户的服务永远不连设备。
/// </summary>
public class SidKindTests
{
    [Theory]
    [InlineData("S-1-5-21-1111111111-2222222222-3333333333-1001")]              // 本机 / 域 / 微软账户
    [InlineData("S-1-12-1-1234567890-1234567890-1234567890-1234567890")]        // Entra ID 账户
    public void User_accounts_are_accepted(string sid)
        => Assert.True(new SecurityIdentifier(sid).IsUserSid());

    [Theory]
    [InlineData("S-1-5-18")]        // SYSTEM
    [InlineData("S-1-5-19")]        // LOCAL SERVICE
    [InlineData("S-1-5-90-0-1")]    // 窗口管理器（DWM-1）：登录界面会话的属主之一
    [InlineData("S-1-5-96-0-1")]    // 字体驱动宿主（UMFD-1）
    [InlineData("S-1-5-32-544")]    // BUILTIN\Administrators
    public void System_principals_are_rejected(string sid)
        => Assert.False(new SecurityIdentifier(sid).IsUserSid());
}
