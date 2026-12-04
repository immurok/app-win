using ImmurokCommon.Security;
using Xunit;

namespace ImmurokTests;

/// <summary>
/// 解锁时交给 LSA 的账户名写法。混合身份（本地 AD 同步到 Entra、电脑只加入 Entra）的用户，
/// Windows 报的域是本地 AD 的短域名而不是 AzureAD，0.7.7-beta.1 因此把他当普通域账户，
/// 保存密码时拿「短域名\短名」去验，机器不在那个域里，密码存不进去（2026-12 用户报告）。
/// </summary>
public class LogonNameFormatTests
{
    private const string LocalSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";
    private const string EntraSid = "S-1-12-1-1234567890-1234567890-1234567890-1234567890";

    [Fact]
    public void Local_account_is_bare_user_name()
        => Assert.Equal("alice", LogonNameFormat.Compose("alice", "DESKTOP-1", "DESKTOP-1", LocalSid, null));

    [Fact]
    public void Machine_name_comparison_ignores_case()
        => Assert.Equal("alice", LogonNameFormat.Compose("alice", "desktop-1", "DESKTOP-1", LocalSid, null));

    [Fact]
    public void Ad_domain_account_keeps_its_domain()
        => Assert.Equal(@"CORP\alice", LogonNameFormat.Compose("alice", "CORP", "PC-7", LocalSid, "alice@corp.example"));

    [Fact]
    public void Cloud_only_entra_account_uses_upn()
        => Assert.Equal(@"AzureAD\alice@contoso.com",
            LogonNameFormat.Compose("alice", "AzureAD", "PC-7", EntraSid, "alice@contoso.com"));

    [Fact]
    public void Hybrid_entra_account_uses_upn_not_the_on_prem_domain()
        => Assert.Equal(@"AzureAD\alice@contoso.com",
            LogonNameFormat.Compose("alice", "CORP", "PC-7", EntraSid, "alice@contoso.com"));

    [Fact]
    public void Entra_account_without_upn_falls_back_to_what_windows_reports()
    {
        Assert.Equal(@"AzureAD\alice", LogonNameFormat.Compose("alice", "AzureAD", "PC-7", EntraSid, null));
        Assert.Equal(@"CORP\alice", LogonNameFormat.Compose("alice", "CORP", "PC-7", EntraSid, ""));
    }

    [Fact]
    public void Upn_without_at_sign_is_not_trusted()
        => Assert.Equal(@"AzureAD\alice", LogonNameFormat.Compose("alice", "AzureAD", "PC-7", EntraSid, "alice"));

    [Theory]
    [InlineData(EntraSid, "CORP", true)]      // 混合身份：只有 SID 看得出来
    [InlineData(EntraSid, "AzureAD", true)]
    [InlineData(null, "azuread", true)]         // 取不到 SID 时退回看域名
    [InlineData(LocalSid, "CORP", false)]
    [InlineData(LocalSid, "DESKTOP-1", false)]
    [InlineData(null, "", false)]
    public void Entra_accounts_are_recognised_by_sid_first(string? sid, string domain, bool expected)
        => Assert.Equal(expected, LogonNameFormat.IsEntraAccount(sid, domain));
}
