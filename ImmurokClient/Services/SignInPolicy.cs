using Microsoft.Win32;

namespace ImmurokClient.Services;

/// <summary>
/// 设置 › 账户 › 登录选项里的「仅允许 Windows Hello 登录」（企业策略也会打开它）。
///
/// 只用于调试导出。它只隐藏登录界面的密码选项，不拦 Credential Provider 提交密码：
/// 开着时有密码的账户照样能解锁（2026-12-04 实测，本机账户），微软账户的新电脑上还默认打开。
/// 所以界面提示不看它，改看是不是 Entra 账户（见 LogonName.IsEntraAccount）。
/// </summary>
public static class SignInPolicy
{
    /// <summary>true = 打开；false = 关闭；null = 这台机器没有这一项（或读不到）。</summary>
    public static bool? HelloOnly()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device");
            return key?.GetValue("DevicePasswordLessBuildVersion") is int v ? v == 2 : null;
        }
        catch (System.Exception) { return null; }
    }
}
