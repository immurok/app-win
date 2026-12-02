using System.Globalization;
using System.Text.RegularExpressions;

namespace ImmurokCommon.Diagnostics;

/// <summary>
/// 导出调试信息时逐行清洗日志。导出的包会被用户发给客服 / 贴进 issue，所以这里按「对方不该看到什么」来删：
/// <list type="bullet">
/// <item>秘密：旧版本服务写下的 BLE 整帧转储（KEY_WRITE 的载荷是 API key / TOTP 种子，KEY_READ 的回包是
/// API key）、imk agent 授权请求里的命令串。新版本写日志时已经不记，但日志保留 14 天，旧文件还在。</item>
/// <item>个人信息：用户名、计算机名、域名、邮箱、账户 SID、用户目录路径。</item>
/// <item>硬件标识：蓝牙地址（WinRT 设备 id 里带本机与设备两个地址）。</item>
/// </list>
/// 有状态（记着上一条 TX 的命令码，用来判断紧跟的 RX 是不是秘密回包）：一个日志文件用一个实例，按原顺序喂行。
/// </summary>
public sealed class LogSanitizer
{
    /// <summary>载荷或回包可能带秘密 / 密钥材料的命令码，与 Service 的 BleManager.IsSecretBearing 一致。</summary>
    private static readonly HashSet<byte> SecretCommands = new()
    {
        0x61, 0x62, 0x69, 0x68, 0x65, 0x66, 0x67, // KEY_READ / WRITE / OTP_GET / RESULT / SIGN / GETPUB / GENERATE
        0x30, 0x31, 0x38,                         // PAIR_INIT / PAIR_CONFIRM / CHALLENGE
    };

    /// <summary>不超过这么多字节的帧装不下秘密（状态码、计数），原样保留。</summary>
    private const int PlainFrameBytes = 2;

    /// <summary>不管上下文，超过这么多字节的十六进制转储一律收起（公钥、迟到的回包、未识别的长帧）。</summary>
    private const int MaxFrameBytes = 16;

    private static readonly Regex TxFrame = new(@"TX cmd=0x([0-9A-Fa-f]{2}) \[([0-9A-Fa-f]*)\]", RegexOptions.Compiled);
    private static readonly Regex RxFrame = new(@"RX \[([0-9A-Fa-f]*)\]", RegexOptions.Compiled);
    private static readonly Regex AnyFrame = new(@"\[((?:[0-9A-Fa-f]{2})+)\]", RegexOptions.Compiled);
    private static readonly Regex AgentCommand = new(@"(imk agent 授权请求[：:]).*$", RegexOptions.Compiled);
    private static readonly Regex Mac = new(@"(?:[0-9A-Fa-f]{2}[:\-]){5}([0-9A-Fa-f]{2})(?![0-9A-Fa-f])", RegexOptions.Compiled);
    private static readonly Regex Sid = new(@"S-1-(?:5-21|12-1)(?:-\d+){3}(-\d+)?", RegexOptions.Compiled);
    private static readonly Regex Email = new(@"[\w.+\-]+@[\w\-]+(?:\.[\w\-]+)+", RegexOptions.Compiled);
    private static readonly Regex UserPath = new(@"([A-Za-z]:\\Users\\)[^\\\s""'<>|:*?]+", RegexOptions.Compiled);

    /// <summary>太常见的名字不当个人信息替换：既认不出人，又会把正文里的普通单词抹掉。</summary>
    private static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "user", "admin", "administrator", "system", "immurok", "public", "default", "guest", "owner", "workgroup",
    };

    private readonly List<(Regex Pattern, string Replacement)> _personal = new();
    private bool _afterSecretTx;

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

        Match tx = TxFrame.Match(line);
        if (tx.Success)
        {
            byte cmd = byte.Parse(tx.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            _afterSecretTx = SecretCommands.Contains(cmd);
            if (_afterSecretTx)
                line = TxFrame.Replace(line, m => $"TX cmd=0x{m.Groups[1].Value} [{Collapse(m.Groups[2].Value)}]");
        }
        else if (_afterSecretTx)
        {
            line = RxFrame.Replace(line, m =>
                m.Groups[1].Value.Length > PlainFrameBytes * 2 ? $"RX [{Collapse(m.Groups[1].Value)}]" : m.Value);
        }

        line = AnyFrame.Replace(line, m =>
            m.Groups[1].Value.Length > MaxFrameBytes * 2 ? $"[{Collapse(m.Groups[1].Value)}]" : m.Value);

        line = Mac.Replace(line, "XX:XX:XX:XX:XX:$1");
        line = Sid.Replace(line, m => m.Groups[1].Success ? $"S-1-<sid>{m.Groups[1].Value}" : "S-1-<sid>");
        line = Email.Replace(line, "<email>");
        foreach (var (pattern, replacement) in _personal) line = pattern.Replace(line, replacement);
        line = UserPath.Replace(line, "$1<user>");
        return line;
    }

    /// <summary>只留首字节（命令码 / 状态码）与长度，写法与 Service 的 RedactFrame 一致。</summary>
    private static string Collapse(string hex)
        => hex.Length < 2 ? "len=0" : $"{hex[..2].ToUpperInvariant()}.. len={hex.Length / 2}";
}
