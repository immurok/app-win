using System.Security.Principal;

namespace ImmurokService.Security;

/// <summary>
/// 设备主人（owner）。2026-11-30 起不再是全机一份的持久记录，而是「当前用户」（<see cref="UserProfiles"/>）：
/// 每个 Windows 用户有自己的绑定和登录密码，谁坐在电脑前，服务就只认谁。
///
/// 保留这个类型是因为各处的校验语义没变——锁屏解锁、AUTH / APPROVE、读秘密、列密钥、改设置，
/// 只给 owner；变的只是 owner 从「第一个绑定的人」换成了「当前用户」。别的用户（切换用户后留在
/// 后台的会话、runas 起的进程）照旧被拒，拿不到当前用户的一次触摸。
/// </summary>
public sealed class OwnerStore
{
    private readonly UserProfiles _profiles;

    /// <summary>当前用户换了人（DataDirSecurity 据此换 logs 的读权限，SSH agent 据此换管道 ACL）。</summary>
    public event Action? Changed;

    public OwnerStore(UserProfiles profiles)
    {
        _profiles = profiles;
        _profiles.ActiveChanged += () => Changed?.Invoke();
    }

    /// <summary>服务启动后已经有人登录过控制台。</summary>
    public bool IsSet => Sid is not null;

    public SecurityIdentifier? Sid => _profiles.ActiveSid;

    /// <summary>当前用户的账户名（DOMAIN\user），供 PASS:SET 未带用户名、或凭据里没存用户名时回退。</summary>
    public string? Account => _profiles.ActiveAccount;

    /// <summary>
    /// 调用方是否为当前用户。对不上时先强制对一次控制台（刚登录的用户可能还没被轮询到）。
    /// 还没有当前用户时返回 null，调用方一律按拒绝处理。
    /// </summary>
    public bool? IsOwner(SecurityIdentifier sid)
    {
        if (_profiles.IsActive(sid)) return true;
        _profiles.Refresh(force: true);
        return _profiles.ActiveSid is null ? null : _profiles.IsActive(sid);
    }
}
