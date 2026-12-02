using System.Security.Principal;
using ImmurokService.Platform;
using Microsoft.Extensions.Logging;

namespace ImmurokService.Security;

/// <summary>
/// 按 Windows 用户分档（2026-11-30）。Service 全机一个，但设备、绑定密钥、登录密码是每个用户自己的：
/// 以前全机只有一份，A 绑定之后 B 打开客户端看到的是 A 的绑定，想绑自己的设备只会得到
/// <c>DENY:NOT_OWNER</c>。
///
/// <para>「当前用户」= 活动控制台会话的登录用户（锁屏时仍是他）。他的数据放在
/// <c>%ProgramData%\immurok\users\&lt;SID&gt;\</c>：<c>pairing.dat</c>（绑定密钥，<see cref="PairingStore"/>）、
/// <c>device</c>（认领的蓝牙设备 id）。登录密码在凭据管理器里按 SID 分目标名（<see cref="CredentialStore"/>）。
/// 目录继承 <c>%ProgramData%\immurok</c> 的 ACL（只有 SYSTEM / Administrators）。</para>
///
/// <para>控制台上没有登录用户时（开机登录界面、切换用户的选人界面）保留上一个用户，不清空：
/// 那段时间本来就没有可解锁的会话，清空只会让设备白白断开重连。</para>
///
/// <para>设备认领：一台蓝牙设备被某个用户绑定后记在他名下，别的用户当前时服务不去连它——
/// 否则两个用户各有一把设备时，服务会抱着先探测到的那把不放。没被任何人认领的设备谁都可以连
/// （新设备要先连上才能绑定）。</para>
/// </summary>
public sealed class UserProfiles
{
    private const string DeviceFile = "device";

    private readonly ILogger<UserProfiles> _log;
    private readonly SessionMonitor _session;
    private readonly string _root;
    private readonly string _usersDir;
    private readonly object _lock = new();

    private SecurityIdentifier? _active;
    private string? _account;
    private long _lastQueryTick = long.MinValue;
    /// <summary>各用户认领的设备 id（key = SID 字符串）。首次用到时从磁盘读入。</summary>
    private Dictionary<string, string>? _claims;

    /// <summary>当前用户换了人。在线程池上触发，不占调用方的线程。</summary>
    public event Action? ActiveChanged;

    public UserProfiles(ILogger<UserProfiles> log, SessionMonitor session)
    {
        _log = log;
        _session = session;
        _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "immurok");
        _usersDir = Path.Combine(_root, "users");
    }

    /// <summary>数据根目录（<c>%ProgramData%\immurok</c>），旧版的全机数据就在这一层。</summary>
    public string RootDir => _root;

    /// <summary>当前用户的 SID；服务启动后还没有任何人登录过控制台时为 null。</summary>
    public SecurityIdentifier? ActiveSid
    {
        get { lock (_lock) return _active; }
    }

    /// <summary>当前用户的账户名（DOMAIN\user）。</summary>
    public string? ActiveAccount
    {
        get { lock (_lock) return _account; }
    }

    /// <summary>当前用户的数据目录（按需创建）；没有当前用户时为 null。</summary>
    public string? ActiveDir
    {
        get
        {
            SecurityIdentifier? sid = ActiveSid;
            return sid is null ? null : EnsureDir(sid);
        }
    }

    public bool IsActive(SecurityIdentifier sid) => ActiveSid is { } a && a.Equals(sid);

    /// <summary>
    /// 对一下控制台上现在是谁。Worker 每 2 s 调一次；IPC 遇到「调用方不是当前用户」时也会强制对一次，
    /// 免得刚登录的用户在这 2 s 里被当成外人。<paramref name="force"/> 为 false 时 1 s 内不重复查。
    /// </summary>
    public void Refresh(bool force = false)
    {
        bool changed = false;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            if (!force && _lastQueryTick != long.MinValue && now - _lastQueryTick < 1000) return;
            _lastQueryTick = now;

            SecurityIdentifier? sid = _session.GetActiveConsoleUserSid();
            // 只认普通账户：登录界面的会话属主是 SYSTEM / 窗口管理器之类，不是「用户」。
            if (sid is null || !sid.IsUserSid() || (_active is not null && sid.Equals(_active))) return;

            _active = sid;
            _account = _session.GetActiveConsoleUser();
            changed = true;
        }
        if (!changed) return;

        _log.LogInformation("当前用户已切换，改用该用户的绑定与登录密码");
        Action? handlers = ActiveChanged;
        if (handlers is not null) Task.Run(handlers);
    }

    // ---- 设备认领 ----

    /// <summary>当前用户认领的蓝牙设备 id。赋 null 取消认领。</summary>
    public string? ActiveDeviceId
    {
        get
        {
            SecurityIdentifier? sid = ActiveSid;
            if (sid is null) return null;
            lock (_lock) return Claims().GetValueOrDefault(sid.Value);
        }
        set
        {
            SecurityIdentifier? sid = ActiveSid;
            if (sid is null) return;
            lock (_lock)
            {
                var claims = Claims();
                if (claims.GetValueOrDefault(sid.Value) == value) return;
                string path = Path.Combine(EnsureDir(sid), DeviceFile);
                try
                {
                    if (value is null) { claims.Remove(sid.Value); if (File.Exists(path)) File.Delete(path); }
                    else { claims[sid.Value] = value; File.WriteAllText(path, value); }
                }
                catch (Exception ex) { _log.LogWarning(ex, "写设备认领失败: {Path}", path); }
            }
        }
    }

    /// <summary>
    /// 服务现在能不能去连这台设备：要有当前用户，且设备没被别的用户认领。
    /// </summary>
    public bool MayConnect(string deviceId) => CheckConnect(deviceId) == ConnectVerdict.Allowed;

    /// <summary><see cref="CheckConnect"/> 的结论。</summary>
    public enum ConnectVerdict
    {
        Allowed,
        /// <summary>服务启动后控制台上还没有人登录过。</summary>
        NoActiveUser,
        /// <summary>这台设备记在本机另一个 Windows 账户名下。</summary>
        ClaimedByOther,
    }

    /// <summary>同 <see cref="MayConnect"/>，但说出不能连的原因（供日志和界面提示）。</summary>
    public ConnectVerdict CheckConnect(string deviceId)
    {
        SecurityIdentifier? sid = ActiveSid;
        if (sid is null) return ConnectVerdict.NoActiveUser;
        lock (_lock)
        {
            foreach (var (owner, id) in Claims())
                if (owner != sid.Value && string.Equals(id, deviceId, StringComparison.OrdinalIgnoreCase))
                    return ConnectVerdict.ClaimedByOther;
        }
        return ConnectVerdict.Allowed;
    }

    private Dictionary<string, string> Claims()
    {
        if (_claims is not null) return _claims;
        var claims = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Directory.Exists(_usersDir))
            {
                foreach (string dir in Directory.GetDirectories(_usersDir))
                {
                    string path = Path.Combine(dir, DeviceFile);
                    if (!File.Exists(path)) continue;
                    string id = File.ReadAllText(path).Trim();
                    if (id.Length > 0) claims[Path.GetFileName(dir)] = id;
                }
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "读设备认领失败: {Dir}", _usersDir); }
        return _claims = claims;
    }

    private string EnsureDir(SecurityIdentifier sid)
    {
        string dir = Path.Combine(_usersDir, sid.Value);
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---- 旧版全机数据的迁移 ----

    /// <summary>旧版 <c>owner</c> 文件里记的 SID；没有或读不出返回 null。</summary>
    public SecurityIdentifier? ReadLegacyOwner()
    {
        string path = Path.Combine(_root, "owner");
        try
        {
            if (!File.Exists(path)) return null;

            // 文件属主必须是 SYSTEM / Administrators / 本进程用户（控制台调试）。老版本的数据目录
            // 对 Users 可写，任何人都能预先放一个 owner 文件把自己写进去——信了它，
            // 机主的绑定密钥和登录密码就会被迁到他名下。
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var fileOwner = new FileInfo(path).GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            var self = WindowsIdentity.GetCurrent().User;
            if (fileOwner is null || !(fileOwner.Equals(system) || fileOwner.Equals(admins) || (self is not null && fileOwner.Equals(self))))
            {
                _log.LogWarning("旧 owner 文件属主可疑（{Owner}），忽略该文件: {Path}", fileOwner?.Value ?? "?", path);
                return null;
            }

            string[] lines = File.ReadAllLines(path);
            return lines.Length >= 1 && !string.IsNullOrWhiteSpace(lines[0]) ? new SecurityIdentifier(lines[0].Trim()) : null;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "读旧 owner 文件失败: {Path}", path);
            return null;
        }
    }

    /// <summary>根目录下是否还有旧版的全机绑定数据。</summary>
    public bool HasLegacyFiles => File.Exists(Path.Combine(_root, "pairing.dat")) || File.Exists(Path.Combine(_root, "owner"));

    /// <summary>
    /// 把根目录下的旧绑定数据挪到 <paramref name="sid"/> 名下（他已有自己的就不覆盖），并删掉旧 owner 文件。
    /// 文件是用服务账户的 DPAPI 密钥加密的，换目录不影响解密。
    /// </summary>
    public void AdoptLegacyFiles(SecurityIdentifier sid)
    {
        try
        {
            string dir = EnsureDir(sid);
            foreach (string name in new[] { "pairing.dat", "pairing.dat.machine", "verified.dat", "verified.dat.machine" })
            {
                string src = Path.Combine(_root, name);
                if (!File.Exists(src)) continue;
                string dst = Path.Combine(dir, name);
                if (File.Exists(dst)) File.Delete(src);
                else File.Move(src, dst);
            }
            string owner = Path.Combine(_root, "owner");
            if (File.Exists(owner)) File.Delete(owner);
            _log.LogInformation("旧版全机绑定数据已迁移到用户目录");
        }
        catch (Exception ex) { _log.LogError(ex, "迁移旧版绑定数据失败"); }
    }
}
