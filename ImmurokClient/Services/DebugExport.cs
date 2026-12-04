using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using ImmurokClient.Localization;
using ImmurokCommon.Diagnostics;
using ImmurokCommon.Protocol;
using Microsoft.Win32;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Enumeration.Pnp;
using Windows.Devices.Radios;

namespace ImmurokClient.Services;

/// <summary>
/// 「关于 › 导出调试信息」：打一个 zip，里面两个文本文件——
/// <c>immurok.log</c>（服务日志 + 客户端崩溃日志，逐行经 <see cref="LogSanitizer"/> 清洗）和
/// <c>system-info.txt</c>（系统版本、账户类型、蓝牙硬件、设备状态）。
///
/// 这个包是给用户发给客服 / 贴进 issue 的，隐私口径：不出现用户名、计算机名、域 / 租户名、邮箱、
/// 账户 SID、蓝牙地址、设备实例路径（USB 序列号常常就是蓝牙地址）；账户只报「类型」。
/// 全程在用户会话里做，不经服务、不提权：日志目录的 ACL 只给 owner 读，别的用户导出时日志一节会注明读不到。
/// </summary>
public static class DebugExport
{
    public const string LogEntryName = "immurok.log";
    public const string InfoEntryName = "system-info.txt";

    /// <summary>日志原文的总预算：超过就只留最新的部分（压缩后大约十分之一）。</summary>
    private const long LogBudgetBytes = 12 * 1024 * 1024;
    private const long ClientLogBudgetBytes = 256 * 1024;

    public static string DefaultFileName => $"immurok-debug-{DateTime.Now:yyyyMMdd-HHmmss}.zip";

    public static async Task ExportAsync(string zipPath)
    {
        string info = await BuildSystemInfoAsync().ConfigureAwait(false);
        var personal = PersonalTokens();

        await Task.Run(() =>
        {
            // 先写到临时文件再改名：中途失败不留半个 zip，也不会把用户选的同名旧文件截成空的。
            string tmp = zipPath + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    using (var w = OpenEntry(zip, LogEntryName)) WriteLogs(w, personal);
                    using (var w = OpenEntry(zip, InfoEntryName)) w.Write(info);
                }
                File.Move(tmp, zipPath, overwrite: true);
            }
            catch
            {
                try { File.Delete(tmp); } catch { /* 留着也只是个临时文件 */ }
                throw;
            }
        }).ConfigureAwait(false);
    }

    private static StreamWriter OpenEntry(ZipArchive zip, string name)
        // 带 BOM：记事本和浏览器里的上传预览都按 UTF-8 认，中文日志不乱码。
        => new(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true))
        {
            NewLine = "\r\n",
        };

    // ============ 日志 ============

    /// <summary>本机上能认出人的字符串，交给 <see cref="LogSanitizer"/> 从日志里换掉。</summary>
    private static List<(string, string)> PersonalTokens()
    {
        var list = new List<(string, string)>();
        void Add(Func<string?> get, string placeholder)
        {
            try { if (get() is { Length: > 0 } v) list.Add((v, placeholder)); }
            catch { /* 取不到就少换一项，正则那几条仍然兜着 */ }
        }

        Add(() => Environment.UserName, "<user>");
        Add(() => Path.GetFileName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), "<user>");
        Add(() => Environment.MachineName, "<computer>");
        Add(() => Environment.UserDomainName, "<domain>");
        Add(() => System.Net.Dns.GetHostName(), "<computer>");
        Add(() => UserNameEx(NameDisplay), "<user>");
        Add(() => UserNameEx(NameUserPrincipal), "<email>");
        return list;
    }

    private static void WriteLogs(StreamWriter w, List<(string, string)> personal)
    {
        string logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "immurok", "logs");

        w.WriteLine("# immurok service log (sanitized on export: secrets, user / computer names, e-mail addresses,");
        w.WriteLine("# account SIDs and Bluetooth addresses are replaced with placeholders)");
        w.WriteLine();

        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(logDir).GetFiles("immurok-service-*.log")
                .OrderByDescending(f => f.Name, StringComparer.Ordinal).ToList();
        }
        catch (Exception ex)
        {
            // 目录只给 SYSTEM / 管理员 / owner 读：非 owner 用户（或服务从没跑过）走到这里。
            w.WriteLine($"# service log directory not readable: {ex.GetType().Name}");
            files = new List<FileInfo>();
        }
        if (files.Count == 0) w.WriteLine("# no service log files found");

        // 从最新的文件往回装，装满预算为止；写的时候再按时间正序。
        var picked = new List<(FileInfo File, long Skip)>();
        long budget = LogBudgetBytes;
        foreach (FileInfo f in files)
        {
            if (budget <= 0) break;
            long len = f.Length;
            picked.Add((f, Math.Max(0, len - budget)));
            budget -= Math.Min(len, budget);
        }
        if (picked.Count < files.Count)
            w.WriteLine($"# {files.Count - picked.Count} older log file(s) omitted (size limit)");

        picked.Reverse();
        foreach (var (file, skip) in picked)
        {
            w.WriteLine();
            w.WriteLine($"===== {file.Name} =====");
            if (skip > 0) w.WriteLine($"# first {skip / 1024} KB omitted (size limit)");
            CopySanitized(file.FullName, skip, w, personal);
        }

        string clientLog = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "immurok", "client-error.log");
        if (File.Exists(clientLog))
        {
            w.WriteLine();
            w.WriteLine("===== client-error.log =====");
            long len = new FileInfo(clientLog).Length;
            CopySanitized(clientLog, Math.Max(0, len - ClientLogBudgetBytes), w, personal);
        }
    }

    private static void CopySanitized(string path, long skip, StreamWriter w, List<(string, string)> personal)
    {
        try
        {
            // 服务正开着这个文件在写（Serilog shared 模式），读的一方不能要求独占。
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (skip > 0) fs.Seek(skip, SeekOrigin.Begin);
            using var r = new StreamReader(fs, Encoding.UTF8);
            if (skip > 0) r.ReadLine(); // 从中间切进来的半行（可能连 UTF-8 字符都是断的）丢掉

            var sanitizer = new LogSanitizer(personal);
            while (r.ReadLine() is { } line) w.WriteLine(sanitizer.Line(line));
        }
        catch (Exception ex)
        {
            w.WriteLine($"# read failed: {ex.GetType().Name}");
        }
    }

    // ============ 系统信息 ============

    private static async Task<string> BuildSystemInfoAsync()
    {
        var sb = new StringBuilder();
        void Row(string key, string? value) => sb.Append(key).Append(": ").AppendLine(string.IsNullOrWhiteSpace(value) ? "unknown" : value);
        void Section(string name) => sb.AppendLine().Append('[').Append(name).AppendLine("]");

        sb.AppendLine("immurok debug info");
        Row("Generated", DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
        sb.AppendLine("Privacy: this file contains no user name, computer name, domain / tenant name, e-mail address,");
        sb.AppendLine("         account SID or Bluetooth address. The account is described by type only.");

        Section("App");
        Row("Client version", Views.AboutPage.AppVersion);
        Row("Client signed", Try(() => AppUpdate.CanSelfUpdate ? "yes" : "no (development build)"));
        Row("Client language", Loc.Instance.CurrentLanguage);
        Row("Credential Provider registered", Try(() => YesNo(SystemComponents.IsCredentialProviderRegistered())));
        await AppendServiceAsync(Row).ConfigureAwait(false);

        Section("System");
        Row("OS", Try(OsDescription));
        Row("OS architecture", RuntimeInformation.OSArchitecture.ToString());
        Row("Process architecture", RuntimeInformation.ProcessArchitecture.ToString());
        Row(".NET runtime", Environment.Version.ToString());
        Row("System UI language", CultureInfo.InstalledUICulture.Name);
        Row("User UI language", CultureInfo.CurrentUICulture.Name);
        Row("Computer model", Try(ComputerModel));
        Row("Session", Try(() => GetSystemMetrics(SmRemoteSession) != 0 ? "Remote Desktop" : "Console"));

        Section("Account");
        Row("Account type", Try(AccountType));
        Row("Sign-in name form", Try(LogonNameForm));
        Row("Last password check (this run)", LogonCheck.LastOutcome ?? "none");
        Row("Privileges", Try(Privileges));
        Row("Computer joined to", Try(JoinState));
        Row("Windows Hello-only sign-in", Try(PasswordlessOnly));

        Section("Bluetooth");
        await AppendBluetoothAsync(Row).ConfigureAwait(false);

        return sb.ToString();
    }

    private static string YesNo(bool b) => b ? "yes" : "no";

    private static string? Try(Func<string?> f)
    {
        try { return f(); }
        catch (Exception ex) { return $"unknown ({ex.GetType().Name})"; }
    }

    private static async Task AppendServiceAsync(Action<string, string?> row)
    {
        try
        {
            string? status = await AppServices.Pipe.StatusAsync().ConfigureAwait(false);
            if (status is null)
            {
                row("Service", "not reachable");
                return;
            }
            row("Service", "running");
            // STATUS:1:<设备名> | STATUS:0:。设备名是蓝牙广播名（immurok IK-1），不是用户起的名字。
            // 未连接时可能带原因：STATUS:0::<NOT_CONSOLE_USER | CLAIMED>。
            string[] st = status.Split(IpcProtocol.Sep, 3);
            bool connected = st.Length >= 2 && st[1] == "1";
            row("Device connected", YesNo(connected));
            if (!connected && st.Length >= 3 && st[2].TrimStart(IpcProtocol.Sep).Length > 0)
                row("Not connected because", st[2].TrimStart(IpcProtocol.Sep));
            if (connected && st.Length >= 3) row("Device name", st[2]);

            string? info = await AppServices.Pipe.InfoAsync().ConfigureAwait(false);
            // INFO -> OK:<paired>:<battery 或 -1>:<fw 或 ->:<fpcount>
            if (info is not null && info.StartsWith(IpcProtocol.Ok))
            {
                string[] p = info.Split(IpcProtocol.Sep);
                if (p.Length >= 5)
                {
                    row("Device paired with this PC", p[1] == "1" ? "yes" : "no");
                    row("Device battery", p[2] == "-1" ? "unknown" : p[2] + "%");
                    row("Device firmware", p[3] == "-" ? "unknown" : p[3]);
                    row("Enrolled fingerprints", p[4]);
                }
            }

            string? link = await AppServices.Pipe.ConnParamsAsync().ConfigureAwait(false);
            // OK:<interval ×1.25ms>:<latency>:<timeout ×10ms>
            if (link is not null && link.StartsWith(IpcProtocol.Ok))
            {
                string[] p = link.Split(IpcProtocol.Sep);
                if (p.Length >= 4 && double.TryParse(p[1], out double iv) && int.TryParse(p[3], out int to))
                    row("BLE link", string.Create(CultureInfo.InvariantCulture,
                        $"interval {iv * 1.25:0.##} ms, latency {p[2]}, supervision timeout {to * 10} ms"));
            }

            // 解锁要「开关开着 + 存了密码」两样都有；少哪样以前从导出里看不出来。
            string? feat = await AppServices.Pipe.FeatureGetAsync().ConfigureAwait(false);
            if (feat is not null && feat.StartsWith(IpcProtocol.Ok + IpcProtocol.Sep))
            {
                string[] p = feat.Split(IpcProtocol.Sep);
                if (p.Length >= 2) row("Fingerprint unlock", p[1] == "1" ? "on" : "off");
            }
            string? pass = await AppServices.Pipe.PassStatusAsync().ConfigureAwait(false);
            if (pass is not null && pass.StartsWith(IpcProtocol.Ok))
                row("Sign-in password saved", pass.Contains("CONFIGURED") ? "yes" : "no");

            string? sec = await AppServices.Pipe.SecurityStatusAsync().ConfigureAwait(false);
            // OK:cp_pipe=..;service_pipe=..;caller_check=..;data_acl=..;pairing_scope=..;owner=set|unset
            if (sec is not null && sec.StartsWith(IpcProtocol.Ok + IpcProtocol.Sep))
                row("Security status", sec[(IpcProtocol.Ok.Length + 1)..].Replace(";", ", "));
        }
        catch (Exception ex)
        {
            row("Service", $"query failed ({ex.GetType().Name})");
        }
    }

    // ---- 系统 ----

    private static string OsDescription()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        string? edition = key?.GetValue("EditionID") as string;
        string? display = key?.GetValue("DisplayVersion") as string;
        object? ubr = key?.GetValue("UBR");
        Version v = Environment.OSVersion.Version;
        // 注册表里的 ProductName 在 Windows 11 上仍写着 "Windows 10"，按内部版本号自己判断。
        string name = v.Build >= 22000 ? "Windows 11" : "Windows 10";
        return $"{name} {edition} {display} (build {v.Build}{(ubr is null ? "" : "." + ubr)})";
    }

    /// <summary>整机厂商 + 型号。用来认虚拟机（Parallels / VMware / Hyper-V 的蓝牙行为不一样）；不含序列号。</summary>
    private static string? ComputerModel()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hklm.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        string? maker = key?.GetValue("SystemManufacturer") as string;
        string? model = key?.GetValue("SystemProductName") as string;
        return string.Join(" ", new[] { maker, model }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    // ---- 账户 ----

    /// <summary>只报类型：本机 / 微软账户 / 工作或学校（Entra ID）/ AD 域。域名、租户、账户名一概不出。</summary>
    private static string AccountType()
    {
        string domain = Environment.UserDomainName;
        // 看 SID：混合身份的域名是本地 AD 的短域名，按域名会被报成普通域账户。
        if (LogonName.IsEntraAccount())
            return string.Equals(domain, "AzureAD", StringComparison.OrdinalIgnoreCase)
                ? "Work or school account (Microsoft Entra ID)"
                : "Work or school account (Microsoft Entra ID, synced from on-premises AD)";
        if (!string.IsNullOrEmpty(domain) &&
            !string.Equals(domain, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            return "Domain account (Active Directory)";
        return LogonCheck.IsMicrosoftAccount()
            ? "Microsoft account (personal, online)"
            : "Local account";
    }

    /// <summary>解锁时提交的账户名是哪种写法。只报形式，不出名字。</summary>
    private static string LogonNameForm()
    {
        string name = LogonName.Current();
        int i = name.IndexOf('\\');
        if (i < 0) return "user (computer name as domain)";
        bool upn = name[(i + 1)..].Contains('@');
        return name[..i].Equals("AzureAD", StringComparison.OrdinalIgnoreCase)
            ? (upn ? @"AzureAD\UPN" : @"AzureAD\user (no UPN available)")
            : (upn ? @"DOMAIN\UPN" : @"DOMAIN\user");
    }

    private static string Privileges()
    {
        using WindowsIdentity id = WindowsIdentity.GetCurrent();
        if (!GetTokenInformation(id.Token, TokenElevationTypeClass, out int type, sizeof(int), out _))
            return "unknown";
        return type switch
        {
            3 => "Administrator (running with standard rights, UAC on)", // TokenElevationTypeLimited
            2 => "Administrator (elevated)",                             // TokenElevationTypeFull
            // Default：没有拆分令牌——标准用户，或关了 UAC / 内置 Administrator。
            _ => new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator)
                ? "Administrator (UAC off or built-in Administrator)"
                : "Standard user",
        };
    }

    private static string JoinState()
    {
        var parts = new List<string>();

        if (NetGetJoinInformation(null, out IntPtr name, out int status) == 0)
        {
            if (name != IntPtr.Zero) NetApiBufferFree(name);
            parts.Add(status == 3 ? "Active Directory domain" : "workgroup (no domain)"); // NetSetupDomainName
        }

        // DSREG_JOIN_INFO 的第一个字段是 joinType：1 = 设备加入 Entra ID，2 = 只注册了工作账户（Workplace Join）。
        int hr = NetGetAadJoinInformation(null, out IntPtr info);
        // 没加入 / 没注册时实测返回 S_FALSE（1）而不是文档写的「S_OK + 空指针」，两种都按「没有」。
        if (hr == 1) parts.Add("Entra ID: no");
        else if (hr != 0) parts.Add($"Entra ID: unknown (0x{hr:X8})");
        else
        {
            if (info == IntPtr.Zero) parts.Add("Entra ID: no");
            else
            {
                int joinType = Marshal.ReadInt32(info);
                NetFreeAadJoinInformation(info);
                parts.Add(joinType switch
                {
                    1 => "Entra ID: joined",
                    2 => "Entra ID: work account registered",
                    _ => "Entra ID: unknown",
                });
            }
        }
        return parts.Count == 0 ? "unknown" : string.Join("; ", parts);
    }

    /// <summary>
    /// 设置 › 账户 › 登录选项里的「仅允许 Windows Hello 登录」。打开时锁屏不给密码框，
    /// 走密码凭据的解锁方式（immurok 在内）会受影响，排查「触摸了但解不开」先看这一项。
    /// </summary>
    private static string PasswordlessOnly()
        => SignInPolicy.HelloOnly() switch { true => "on", false => "off", null => "not available" };

    // ---- 蓝牙 ----

    // 驱动属性没有 System.* 规范名，按 DEVPKEY 的「{fmtid} pid」写法取。
    private const string KeyDriverDate = "{a8b865dd-2e3d-4094-ad97-e593a70c75d6} 2";
    private const string KeyDriverVersion = "{a8b865dd-2e3d-4094-ad97-e593a70c75d6} 3";
    private const string KeyDriverProvider = "{a8b865dd-2e3d-4094-ad97-e593a70c75d6} 9";
    private const string KeyName = "System.ItemNameDisplay";
    private const string KeyManufacturer = "{a45c254e-df1c-4efd-8020-67d146a850e0} 13"; // DEVPKEY_Device_Manufacturer
    private const string KeyHardwareIds = "System.Devices.HardwareIds";
    private const string KeyInstanceId = "System.Devices.DeviceInstanceId";
    // DEVPKEY_Bluetooth_RadioLmpVersion（同一 fmtid 的 pid 1 是蓝牙地址，故意不取）。
    private const string KeyLmpVersion = "{a92f26ca-eda7-4b1d-9db2-27b68aa5a2eb} 4";

    private static async Task AppendBluetoothAsync(Action<string, string?> row)
    {
        try
        {
            BluetoothAdapter? adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter is null)
            {
                row("Adapter", "none found");
                return;
            }

            await AppendAdapterHardwareAsync(adapter.DeviceId, row).ConfigureAwait(false);

            try
            {
                Radio? radio = await adapter.GetRadioAsync();
                row("Radio state", radio?.State.ToString());
            }
            catch (Exception ex) { row("Radio state", $"unknown ({ex.GetType().Name})"); }

            row("Low Energy supported", YesNo(adapter.IsLowEnergySupported));
            row("LE central role", YesNo(adapter.IsCentralRoleSupported));
            row("LE peripheral role", YesNo(adapter.IsPeripheralRoleSupported));
            row("LE Secure Connections", Try(() => YesNo(adapter.AreLowEnergySecureConnectionsSupported)));
            row("Extended advertising", Try(() => YesNo(adapter.IsExtendedAdvertisingSupported)));
        }
        catch (Exception ex)
        {
            row("Adapter", $"query failed ({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// 适配器的名称、厂商、驱动、硬件 ID。<paramref name="interfaceId"/> 是设备接口路径（里面带蓝牙地址），
    /// 只用来找到设备节点，本身不写进输出；设备实例路径同理（USB 适配器的实例路径末段常是序列号 / 地址）。
    /// </summary>
    private static async Task AppendAdapterHardwareAsync(string interfaceId, Action<string, string?> row)
    {
        try
        {
            DeviceInformation iface = await DeviceInformation.CreateFromIdAsync(interfaceId, new[] { KeyInstanceId });
            if (!iface.Properties.TryGetValue(KeyInstanceId, out object? inst) || inst is not string instanceId)
            {
                row("Adapter", "present (hardware details unavailable)");
                return;
            }

            PnpObject dev = await PnpObject.CreateFromIdAsync(PnpObjectType.Device, instanceId, new[]
            {
                KeyName, KeyManufacturer, KeyHardwareIds, KeyDriverProvider, KeyDriverVersion, KeyDriverDate, KeyLmpVersion,
            });
            string? Str(string k) => dev.Properties.TryGetValue(k, out object? v) ? v as string : null;

            row("Adapter", Str(KeyName));
            row("Manufacturer", Str(KeyManufacturer));
            // 硬件 ID 只有厂商 / 产品 / 修订号（USB\VID_8087&PID_0033&REV_0000），认芯片型号用。
            if (dev.Properties.TryGetValue(KeyHardwareIds, out object? ids) && ids is string[] { Length: > 0 } hw)
                row("Hardware ID", string.Join(", ", hw.Take(2)));
            row("Bus", instanceId.Split('\\')[0]);
            row("Driver provider", Str(KeyDriverProvider));
            row("Driver version", Str(KeyDriverVersion));
            if (dev.Properties.TryGetValue(KeyDriverDate, out object? date) && date is DateTimeOffset d)
                row("Driver date", d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (dev.Properties.TryGetValue(KeyLmpVersion, out object? lmp) && lmp is not null)
                row("LMP version", LmpName(Convert.ToInt32(lmp, CultureInfo.InvariantCulture)));
        }
        catch (Exception ex)
        {
            row("Adapter", $"present (hardware details unavailable: {ex.GetType().Name})");
        }
    }

    /// <summary>LMP 版本号 → 蓝牙核心规范版本（Bluetooth Assigned Numbers）。</summary>
    private static string LmpName(int lmp)
    {
        string? core = lmp switch
        {
            6 => "4.0", 7 => "4.1", 8 => "4.2", 9 => "5.0", 10 => "5.1",
            11 => "5.2", 12 => "5.3", 13 => "5.4", 14 => "6.0",
            _ => null,
        };
        return core is null ? lmp.ToString(CultureInfo.InvariantCulture) : $"{lmp} (Bluetooth {core})";
    }

    // ---- P/Invoke ----

    private const int NameDisplay = 3;
    private const int NameUserPrincipal = 8;
    private const int SmRemoteSession = 0x1000;
    private const int TokenElevationTypeClass = 18;

    private static string? UserNameEx(int format)
    {
        var sb = new StringBuilder(512);
        uint size = (uint)sb.Capacity;
        return GetUserNameExW(format, sb, ref size) ? sb.ToString() : null;
    }

    [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool GetUserNameExW(int nameFormat, StringBuilder lpNameBuffer, ref uint nSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returned);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetJoinInformation(string? server, out IntPtr nameBuffer, out int bufferType);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buf);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetAadJoinInformation(string? tenantId, out IntPtr joinInfo);

    [DllImport("netapi32.dll")]
    private static extern void NetFreeAadJoinInformation(IntPtr joinInfo);
}
