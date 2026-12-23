using ImmurokService.Ble;
using ImmurokService.Ipc;
using ImmurokService.Security;
using ImmurokService.Platform;
using ImmurokService.Ssh;
using System.Security.Principal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ImmurokService;

/// <summary>
/// 后台工作宿主：编排 BLE、管道服务端、锁屏解锁触发（对应 macOS AppDelegate 的初始化与业务分派）。
///
/// 核心闭环：收到并验签通过的签名指纹匹配（0x21）→ 若当前锁屏 → 取用户名+密码 →
/// 经 CP 管道推送触发解锁。
/// </summary>
public sealed class Worker : BackgroundService
{
    private readonly ILogger<Worker> _log;
    private readonly BleManager _ble;
    private readonly PipeServer _pipe;
    private readonly SessionMonitor _session;
    private readonly ScreenUnlocker _unlocker;
    private readonly ScreenLocker _locker;
    private readonly CredentialStore _creds;
    private readonly SshAgentServer _sshAgent;
    private readonly SshAgentFeature _sshFeature;
    private readonly CliServer _cli;
    private readonly ImmurokService.Wsl.WslBridgeServer _wsl;
    private readonly AppSettings _settings;
    private readonly FpInjectionSignal _injectionSignal;
    private readonly OwnerStore _owner;
    private readonly DataDirSecurity _dataDir;
    private readonly UserProfiles _profiles;
    /// <summary>旧版全机数据还没找到归属（当时控制台上没人）：之后每拍再试，直到有人登录。</summary>
    private bool _legacyPending;

    // 预授权：指纹先到、CP 还没就绪时置位，短时间内 CP 一上线即可解锁。
    private DateTime _preAuthUntil = DateTime.MinValue;
    private static readonly TimeSpan PreAuthWindow = TimeSpan.FromSeconds(10);

    // 最近一次指纹驱动的真实认证流（解锁成功等）。用于抑制 0x23 长按锁屏：
    // 固件在每次触摸上升沿之后固定 1.6s 就发 0x23，与指纹是否匹配无关，
    // 所以一次成功解锁后用户手指多停一会儿，会立刻收到锁屏请求把刚解开的屏幕又锁上。
    private DateTime _lastAuthFlow = DateTime.MinValue;
    private static readonly TimeSpan LockSuppressWindow = TimeSpan.FromSeconds(3);

    public Worker(
        ILogger<Worker> log,
        BleManager ble,
        PipeServer pipe,
        SessionMonitor session,
        ScreenUnlocker unlocker,
        ScreenLocker locker,
        CredentialStore creds,
        SshAgentServer sshAgent,
        SshAgentFeature sshFeature,
        CliServer cli,
        AppSettings settings,
        FpInjectionSignal injectionSignal,
        OwnerStore owner,
        DataDirSecurity dataDir,
        UserProfiles profiles,
        ImmurokService.Wsl.WslBridgeServer wsl)
    {
        _wsl = wsl;
        _profiles = profiles;
        _log = log;
        _ble = ble;
        _pipe = pipe;
        _session = session;
        _unlocker = unlocker;
        _locker = locker;
        _creds = creds;
        _sshAgent = sshAgent;
        _sshFeature = sshFeature;
        _cli = cli;
        _settings = settings;
        _injectionSignal = injectionSignal;
        _owner = owner;
        _dataDir = dataDir;
    }

    // 初始化放 StartAsync 而不是 ExecuteAsync 开头：.NET 10 起 ExecuteAsync 整段都丢到线程池跑，
    // 服务会先向 SCM 报「运行中」、管道后建好，CP / 客户端在启动瞬间连管道会失败。
    // StartAsync 跑完宿主才报运行中，等价于 .NET 8 下「首个 await 之前同步执行」的旧时序。
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _log.LogInformation("ImmurokService 启动");
#if IMMUROK_TEST_HOOKS
        // 这个字符串同时是打包脚本认「带钩子的构建」的标记（build-installer.ps1 在程序集里找它），别改。
        _log.LogWarning("测试钩子构建（TEST:* 命令可用），不得发布 [IMMUROK_TEST_HOOKS_BUILD]");
#endif
        // 先认出控制台上是谁、把旧版全机数据归到人名下，再让 BLE 和管道开工——
        // 它们一上来就要按当前用户选设备、读绑定。
        _profiles.Refresh(force: true);
        MigrateLegacyData();
        _dataDir.Apply();   // 数据目录 ACL 对账（安装包也设，谁先到都行）

        _ble.SignedFingerprintMatched += OnSignedFingerprintMatched;
        _ble.SignedScreenUnlockMatched += OnSignedScreenUnlockMatched;
        _ble.ConnectionChanged += OnConnectionChanged;
        _ble.LockRequested += OnLockRequested;
        _pipe.Start();
        _ble.StartScan();

        // SSH agent：若已启用则随服务启动（含重新接管系统 ssh-agent）。
        _sshFeature.StartIfEnabled();

        // imk CLI 服务：随服务常驻启动。
        _cli.Start();

        // WSL2 支持：开关为开则随服务启动，在 Hyper-V socket 上给 WSL 虚拟机监听。
        _wsl.StartIfEnabled();

        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // 每 2 秒轮询：锁屏解锁主要由 0x21 事件驱动，但这里兜底处理
            //「先触摸指纹、随后才锁屏」的预授权窗口。
            int tick = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                // 控制台上换了人就换档（UserProfiles 会通知 BLE 重新选设备）。
                _profiles.Refresh();
                if (_legacyPending) MigrateLegacyData();
                bool locked = _session.IsLocked();

                if (locked && DateTime.UtcNow < _preAuthUntil)
                {
                    _log.LogInformation("预授权窗口内检测到锁屏，触发解锁");
                    _preAuthUntil = DateTime.MinValue;
                    TryUnlock();
                }

                if (++tick % 15 == 0) // ~30s 打一次心跳
                    _log.LogDebug("心跳: connected={Connected} locked={Locked}", _ble.IsConnected, locked);
            }
        }
        catch (OperationCanceledException) { /* 正常停止 */ }
        finally
        {
            _ble.SignedFingerprintMatched -= OnSignedFingerprintMatched;
            _ble.SignedScreenUnlockMatched -= OnSignedScreenUnlockMatched;
            _ble.ConnectionChanged -= OnConnectionChanged;
            _ble.LockRequested -= OnLockRequested;
        }
    }

    private void OnConnectionChanged(bool connected)
    {
        // 连接后刷新 SSH 身份缓存（若 agent 管道或 WSL 桥在跑）。
        if (connected && (_sshAgent.IsRunning || _wsl.IsRunning))
            _ = _sshAgent.RefreshIdentitiesAsync();
    }

    private void OnSignedScreenUnlockMatched()
    {
        try
        {
            if (_session.IsLocked())
                TryUnlock();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Screen-only fingerprint unlock failed");
        }
    }

    private void OnSignedFingerprintMatched(ushort pageId)
    {
        try
        {
            if (_session.IsLocked())
            {
                TryUnlock();
            }
            else
            {
                // 未锁屏：置预授权窗口，供未来的 AUTH/权限场景或刚进入锁屏时使用。
                _preAuthUntil = DateTime.UtcNow + PreAuthWindow;
                // 同时置注入信号：客户端（用户会话）轮询 INJECT:POLL 拿到后，
                // 对当前前台应用做密码注入。是否真的注入由客户端按前台应用是否命中注入项决定。
                _injectionSignal.Signal(pageId);
                _log.LogDebug("非锁屏态收到指纹匹配，置预授权窗口 + 注入信号");
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "处理指纹匹配失败");
        }
    }

    /// <summary>
    /// 处理设备的 0x23 长按锁屏请求。以下情况跳过（对齐 macOS/Linux 的判定）：
    ///   · 功能未开启（默认关）
    ///   · 屏幕已经是锁的
    ///   · 距上一次真实认证流不足 3s —— 固件每次触摸按住 1.6s 都会发 0x23，
    ///     不加这道闸，成功解锁后手指多停一会儿就会把屏幕立刻锁回去
    /// </summary>
    private void OnLockRequested()
    {
        try
        {
            if (!_settings.LockEnabled)
            {
                _log.LogInformation("锁屏请求忽略：功能未开启（功能页里打开「屏幕锁定」）");
                return;
            }
            if (_session.IsLocked())
            {
                _log.LogInformation("锁屏请求忽略：SessionMonitor 判定屏幕已锁");
                return;
            }
            if (DateTime.UtcNow - _lastAuthFlow < LockSuppressWindow)
            {
                _log.LogInformation("锁屏请求忽略：距上次认证仅 {Ms}ms（抑制窗口 {Win}ms）",
                    (int)(DateTime.UtcNow - _lastAuthFlow).TotalMilliseconds, (int)LockSuppressWindow.TotalMilliseconds);
                return;
            }

            // 锁屏会让此前那次 0x21 建立的预授权失效——不清掉的话，
            // 轮询循环下一拍就会拿它把刚锁上的屏幕解开。
            _preAuthUntil = DateTime.MinValue;
            _log.LogInformation("锁屏请求通过判定，开始锁屏");
            _locker.Lock();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "处理锁屏请求失败");
        }
    }

    /// <summary>
    /// 升级过渡：旧版全机只有一份绑定（根目录的 pairing.dat）和一条登录密码（immurok/login）。
    /// 把它们归到一个用户名下，按这个顺序认人：旧 owner 文件 → 旧密码条目里存的用户名 →
    /// 此刻控制台上的用户。都认不出（开机后还没人登录）就留着，之后每拍再试。
    /// </summary>
    private void MigrateLegacyData()
    {
        try
        {
            if (!_profiles.HasLegacyFiles && !_creds.HasLegacy)
            {
                _legacyPending = false;
                return;
            }

            SecurityIdentifier? sid = _profiles.ReadLegacyOwner() ?? SidFromLegacyCredential() ?? _profiles.ActiveSid;
            if (sid is null || !sid.IsUserSid())
            {
                if (!_legacyPending) _log.LogInformation("旧版全机数据暂时认不出归属，等有人登录后再迁移");
                _legacyPending = true;
                return;
            }

            _profiles.AdoptLegacyFiles(sid);
            _creds.MigrateLegacy(sid);
            _legacyPending = false;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "迁移旧版全机数据失败");
        }
    }

    /// <summary>旧密码条目里存的用户名 → SID；解析不出或不是普通账户（老 bug 存过 "SYSTEM"）返回 null。</summary>
    private SecurityIdentifier? SidFromLegacyCredential()
    {
        try
        {
            string? username = _creds.LegacyUserName();
            if (string.IsNullOrEmpty(username)) return null;
            // Entra 账户存的是 AzureAD\upn，NTAccount 认；裸用户名按本机账户解析。
            var sid = (SecurityIdentifier)new NTAccount(username).Translate(typeof(SecurityIdentifier));
            return sid.IsUserSid() ? sid : null;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "旧密码条目里的用户名解析不出 SID");
            return null;
        }
    }

    private void TryUnlock()
    {
        // 功能开关：在这里统一拦，事件驱动与预授权窗口两条路径都覆盖到。
        if (!_settings.UnlockEnabled)
        {
            _log.LogDebug("指纹解锁已关闭，跳过");
            return;
        }

        if (!_creds.TryRead(out string username, out string password) || string.IsNullOrEmpty(password))
        {
            _log.LogWarning("未配置登录密码，无法解锁");
            return;
        }
        // 会话属主校验（设计稿 §3.5）：刚读到的是「当前用户」的密码，而当前用户是轮询来的，
        // 可能落后控制台一两秒。这里现查一次，对不上就不推——否则会拿上一个用户的密码
        // 去解刚切过来的另一个用户的会话。
        var target = _session.GetActiveConsoleUserSid();
        if (_owner.Sid is not { } ownerSid || target is null || !ownerSid.Equals(target))
        {
            _log.LogWarning("活动会话的属主不是当前用户，不推送凭据");
            return;
        }

        // 若凭据里没存用户名，回退到活动会话用户，再退到 owner 账户。
        // 不用 Environment.UserName：Service 跑在 SYSTEM 下，那是 "SYSTEM"。
        if (string.IsNullOrEmpty(username))
            username = _session.GetActiveConsoleUser() ?? _owner.Account ?? "";
        if (string.IsNullOrEmpty(username))
        {
            _log.LogWarning("凭据未存用户名且取不到会话用户，无法解锁");
            return;
        }

        bool ok = _unlocker.Unlock(username, password);
        if (ok) _lastAuthFlow = DateTime.UtcNow; // 抑制紧随其后的 0x23 长按锁屏
        _log.LogInformation("解锁触发结果: {Ok}", ok);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _log.LogInformation("ImmurokService 停止中");
        await _wsl.StopAsync();
        await _cli.StopAsync();
        await _sshAgent.StopAsync();
        await _pipe.DisposeAsync();
        await _ble.DisposeAsync();
        await base.StopAsync(cancellationToken);
    }
}
