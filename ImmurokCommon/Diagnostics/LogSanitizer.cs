using System.Text.RegularExpressions;

namespace ImmurokCommon.Diagnostics;

/// <summary>
/// 导出调试信息时逐行清洗日志。导出的包会被用户发给客服 / 贴进 issue，所以这里按「对方不该看到什么」来删：
/// <list type="bullet">
/// <item>秘密：旧版本服务写下的 BLE 整帧转储（KEY_WRITE 的载荷是 API key / TOTP 种子，KEY_READ 的回包是
/// API key）、imk agent 授权请求里的命令串。新版本写日志时已经不记，但日志最多保留 14 个文件，旧文件还在。</item>
/// <item>个人信息：用户名、计算机名、域名、邮箱、账户 SID、用户目录路径。</item>
/// <item>硬件标识：蓝牙地址（WinRT 设备 id 里带本机与设备两个地址）。</item>
/// </list>
/// 对旧版日志的每个帧独立处理，兼容截断、乱序和跨文件响应。
/// </summary>
public sealed class LogSanitizer
{
    private static readonly Regex AnyFrame = new(@"\[(?:[0-9A-Fa-f]{2})+(?:\.\. len=\d+)?\]", RegexOptions.Compiled);
    private static readonly Regex Device = new(@"(找到 immurok 设备|已连接 immurok|连接设备失败|放弃本次尝试|探测让位给新配对的设备，本轮跳过)[:：].*", RegexOptions.Compiled);
    private static readonly Regex Fingerprint = new(@"\b(pageId|slot|score|bitmap|fp_bitmap)=\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LegacyPair = new(@"(INIT_UNEXPECTED|INIT_SHORT|CONFIRM)_[0-9a-fA-F]+", RegexOptions.Compiled);
    private static readonly Regex AgentCommand = new(@"(imk agent 授权请求[：:]).*$", RegexOptions.Compiled);
    private static readonly Regex Mac = new(@"(?:[0-9A-Fa-f]{2}[:\-]){5}([0-9A-Fa-f]{2})(?![0-9A-Fa-f])", RegexOptions.Compiled);
    private static readonly Regex Sid = new(@"S-1-(?:5-21|12-1)(?:-\d+){3}(-\d+)?", RegexOptions.Compiled);
    private static readonly Regex Email = new(@"[\w.+\-]+@[\w\-]+(?:\.[\w\-]+)+", RegexOptions.Compiled);
    private static readonly Regex UserPath = new(@"(?i)([A-Z]:\\Users\\)[^\\\r\n""<>|:*?]+", RegexOptions.Compiled);

    /// <summary>太常见的名字不当个人信息替换：既认不出人，又会把正文里的普通单词抹掉。</summary>
    private static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "user", "admin", "administrator", "system", "immurok", "public", "default", "guest", "owner", "workgroup",
    };

    private readonly List<(Regex Pattern, string Replacement)> _personal = new();

    /// <param name="personal">
    /// 本机上能认出人的字符串及其替换成的占位符（用户名 → <c>&lt;user&gt;</c>、计算机名 → <c>&lt;computer&gt;</c> 等）。
    /// 不足 3 个字符或太常见的忽略。
    /// </param>
    public LogSanitizer(IEnumerable<(string Value, string Placeholder)>? personal = null)
    {
        if (personal is null) return;
        // 长的先换：「John Smith」要整体换掉，别先被「John」切开。
        foreach (var (value, placeholder) in personal
                     .Where(p => !string.IsNullOrWhiteSpace(p.Value))
                     .Select(p => (Value: p.Value.Trim(), p.Placeholder))
                     .Where(p => p.Value.Length >= 3 && !GenericNames.Contains(p.Value))
                     .DistinctBy(p => p.Value, StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(p => p.Value.Length))
        {
            // 两侧不能紧挨字母数字：用户名 "ann" 不该把 "channel" 里的 ann 换掉。
            _personal.Add((new Regex($@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(value)}(?![\p{{L}}\p{{N}}])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), placeholder));
        }
    }

    public string Line(string line)
    {
        if (line.Length == 0) return line;

        line = AgentCommand.Replace(line, "$1 <redacted>");

        line = Device.Replace(line, "$1: <device>");
        line = Fingerprint.Replace(line, "$1=<redacted>");
        line = LegacyPair.Replace(line, "$1_<redacted>");
        line = AnyFrame.Replace(line, "[<redacted>]");
        line = Mac.Replace(line, "<mac>");
        line = Sid.Replace(line, "<sid>");
        line = UserPath.Replace(line, "$1<user>");
        line = Email.Replace(line, "<email>");
        foreach (var (pattern, replacement) in _personal) line = pattern.Replace(line, replacement);
        return line;
    }
}
