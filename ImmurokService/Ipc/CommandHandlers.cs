using System.Collections.Concurrent;
using System.Threading.Channels;
using ImmurokCommon.Ble;
using ImmurokCommon.Diagnostics;
using ImmurokCommon.Models;
using ImmurokCommon.Protocol;
using ImmurokService.Ble;
using ImmurokService.Ota;
using ImmurokService.Platform;
using ImmurokService.Security;
using ImmurokService.Ssh;
using Microsoft.Extensions.Logging;

namespace ImmurokService.Ipc;

/// <summary>
/// 处理 Client ↔ Service 文本协议请求（复用 macOS PAMSocketServer 协议）。
/// 每个请求返回一行响应字符串。
/// </summary>
public sealed class CommandHandlers
{
    private readonly ILogger<CommandHandlers> _log;
    private readonly BleManager _ble;
    private readonly ImmurokSecurity _security;
    private readonly CredentialStore _creds;
    private readonly SshAgentFeature _sshFeature;
    private readonly AppSettings _settings;
    private readonly FpInjectionSignal _injectionSignal;
    private readonly OwnerStore _owner;
    private readonly CallerPolicy _policy;
    private readonly ScreenUnlocker _unlocker;
    private readonly DataDirSecurity _dataDir;
    private readonly PairingStore _pairing;
    private readonly SecurityStatus _status;
    private readonly ImmurokService.Wsl.WslBridgeServer _wsl;
    private readonly ImmurokService.Ssh.SshAgentServer _sshAgent;
    private readonly KeyListCache _keyList;

    /// <summary>
    /// 「调用方不可信」日志限流：同一映像 + 同一命令 5 分钟只记一条，期间被压掉的条数附在下一条里。
    /// 未签名构建的客户端会被反复拒（长轮询、页面刷新），不限流时日志文件持续膨胀。
    /// </summary>
    private readonly ConcurrentDictionary<string, (DateTime Last, int Suppressed)> _denyLog = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan DenyLogInterval = TimeSpan.FromMinutes(5);

    public CommandHandlers(ILogger<CommandHandlers> log, BleManager ble, ImmurokSecurity security,
        CredentialStore creds, SshAgentFeature sshFeature, AppSettings settings, FpInjectionSignal injectionSignal,
        OwnerStore owner, CallerPolicy policy,
        ScreenUnlocker unlocker, DataDirSecurity dataDir, PairingStore pairing, SecurityStatus status,
        ImmurokService.Wsl.WslBridgeServer wsl, ImmurokService.Ssh.SshAgentServer sshAgent, KeyListCache keyList)
    {
        _keyList = keyList;
        _wsl = wsl;
        _sshAgent = sshAgent;
        _policy = policy;
        _unlocker = unlocker;
        _dataDir = dataDir;
        _pairing = pairing;
        _status = status;
        _log = log;
        _ble = ble;
        _security = security;
        _creds = creds;
        _sshFeature = sshFeature;
        _settings = settings;
        _injectionSignal = injectionSignal;
        _owner = owner;
    }

    // ---- 命令分级（设计稿 §3.3 第二层）。key = VERB 或 VERB:SUB。 ----

    /// <summary>只读、不泄密：任何本机进程都可以发。</summary>
    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.Ordinal)
    {
        "STATUS", "INFO", "CONNPARAMS", "SECURITY:STATUS", "FEATURE:GET", "PASS:STATUS", "PAIR:STATUS", "SLOT:STATUS",
        "FP:LIST", "FP:SLOTS", "FP:STATUS", "KEY:LIST", "KEY:LISTP", "KEY:SSHPUB", "OTA:INFO", "OTA:VERSION", "SSHAGENT:STATUS", "WSL:STATUS",
    };

    /// <summary>靠设备指纹门（+ GateBudget）而不靠身份：本来就是给 imk 用的。</summary>
    private static readonly HashSet<string> DeviceGatedForAll = new(StringComparer.Ordinal) { "KEY:OTP" };

    /// <summary>
    /// 固件自己不设门、又会产生持久写入的命令：Service 先发 AUTH_REQUEST 逼一次真实触摸。
    /// 固件已设门的（FP:ENROLL/DELETE、KEY:DELETE/ADD*/SSHGEN、SLOT:CLEAR、PAIR:START 的配对流程本身）
    /// 不重复要门，否则用户每个动作要摸两次。
    /// 只有 PASS:SET（写凭据管理器）要门。OTA:PUSH（刷固件）不要门（2026-11-20 用户决定：无需认证即可升级）：
    /// 固件包由设备自己验签并防降级，主机推不进伪造或旧版固件；客户端也没有为它弹触摸提示，
    /// 加门的结果是用户不知道要摸、30s 后升级以「超时」失败。功能开关（FEATURE:SET）和 SSHAGENT:ON
    /// 不要门（2026-09-06 用户决定）：开关本身不放行任何秘密——解锁推密码、SSH 签名、读 OTP 各自仍要触摸，
    /// 攻击者替用户打开开关什么也拿不到，加门只是每次开关多摸一次。关功能、清密码、解绑设备
    /// （PASS:CLEAR、FEATURE:SET:*:0、SSHAGENT:OFF、PAIR:RESET）同样不要门，只受 owner 校验（§3.5）。
    /// </summary>
    private static bool NeedsHostGate(string key) => key switch
    {
        "PASS:SET" => true,
        _ => false,
    };

    private void LogCallerDenied(string key, CallerIdentity? caller)
    {
        string image = caller?.ImagePath ?? "?";
        DateTime now = DateTime.UtcNow;
        int suppressed = 0;
        bool emit = false;
        _denyLog.AddOrUpdate($"{image}|{key}",
            _ => { emit = true; return (now, 0); },
            (_, e) =>
            {
                if (now - e.Last < DenyLogInterval) { emit = false; return (e.Last, e.Suppressed + 1); }
                emit = true; suppressed = e.Suppressed; return (now, 0);
            });
        if (!emit) return;
        if (suppressed > 0)
            _log.LogWarning("{Key}：调用方不可信，拒绝（{Caller} image={Image}；此前 {Interval} 分钟内另有 {Count} 次未记）",
                key, caller?.ToString() ?? "unknown", image, (int)DenyLogInterval.TotalMinutes, suppressed);
        else
            _log.LogWarning("{Key}：调用方不可信，拒绝（{Caller} image={Image}）", key, caller?.ToString() ?? "unknown", image);
    }

    private static string CommandKey(string[] parts)
    {
        string verb = parts[0];
        return parts.Length >= 2 && verb is "FEATURE" or "PASS" or "PAIR" or "SLOT" or "FP" or "KEY" or "OTA" or "SSHAGENT" or "WSL" or "INJECT" or "SECURITY"
            ? $"{verb}:{parts[1]}"
            : verb;
    }

    /// <summary>
    /// 授权检查，在分派（含流式命令）之前调用。返回 null = 放行；否则为拒绝应答。
    /// 第一层 <see cref="CallerPolicy"/> 是纵深防御（可被注入绕过），第二层的门才是边界。
    /// 拒绝一律回明确错误码、不断连（§9.9）。
    /// </summary>
    public async Task<string?> AuthorizeAsync(string request, CallerIdentity? caller, CancellationToken ct)
    {
        string[] parts = request.Split(IpcProtocol.Sep);
        string key = CommandKey(parts);

#if IMMUROK_TEST_HOOKS
        // 测试钩子：由开发机上的脚本直接发（不是安装目录里的可信客户端），所以不过调用方校验，只认当前用户。
        if (parts[0] == TestVerb) return DenyIfNotOwner(caller, "TEST", out string testDeny) ? testDeny : null;
#endif

        if (ReadOnlyCommands.Contains(key) || DeviceGatedForAll.Contains(key)) return null;

        if (_policy.Classify(caller) != CallerKind.TrustedClient)
        {
            LogCallerDenied(key, caller);
            return IpcProtocol.ErrCallerNotTrusted;
        }

        if (!NeedsHostGate(key)) return null;

        // 先认人再要门：别的用户的请求不该让设备亮灯等触摸（等来的还是当前用户的手指）。
        if (DenyIfNotOwner(caller, key, out string notOwner)) return notOwner;

        if (!_ble.IsConnected) return IpcProtocol.ErrNotConnected;
        _log.LogInformation("{Key}：要求设备指纹确认", key);
        var outcome = await _ble.ConfirmCredentialChangeAsync(ct).ConfigureAwait(false);
        switch (outcome)
        {
            case BleManager.GateOutcome.Ok:
                return null;
            case BleManager.GateOutcome.Timeout:
                _log.LogWarning("{Key}：指纹确认超时 / 取消，拒绝", key);
                return IpcProtocol.DenyGateTimeout;
            case BleManager.GateOutcome.NoFingerprint:
                _log.LogWarning("{Key}：设备上还没有指纹，拒绝", key);
                return IpcProtocol.DenyNoFingerprint;
            default:
                _log.LogWarning("{Key}：指纹确认未通过，拒绝", key);
                return IpcProtocol.DenyGateRejected;
        }
    }

    /// <param name="caller">对端进程身份；取不到为 null。只用于拒绝，不用于放行。</param>
    public async Task<string> HandleAsync(string request, CallerIdentity? caller, CancellationToken ct)
    {
        _log.LogDebug("IPC 请求: {Request}", request.Split(':')[0]);
        string[] parts = request.Split(IpcProtocol.Sep);
        string verb = parts[0];

        try
        {
            if (await ForeignUserResponseAsync(parts, caller, ct).ConfigureAwait(false) is { } foreign)
                return foreign;

            return verb switch
            {
                IpcProtocol.Status => HandleStatus(),
                IpcProtocol.Info   => await HandleInfoAsync(),
                IpcProtocol.ConnParams => await HandleConnParamsAsync(),
                IpcProtocol.Fp     => await HandleFpAsync(parts, caller, ct),
                IpcProtocol.Pair   => await HandlePairAsync(parts, caller, ct),
                IpcProtocol.Slot   => await HandleSlotAsync(parts),
                IpcProtocol.Key    => await HandleKeyAsync(parts, caller),
                IpcProtocol.SshAgent => await HandleSshAgentAsync(parts),
                IpcProtocol.Wsl => await HandleWslAsync(parts, caller),
                IpcProtocol.Pass   => HandlePass(parts, caller),
                IpcProtocol.Auth   => await HandleAuthAsync(parts, caller, ct),
#if IMMUROK_TEST_HOOKS
                TestVerb => await HandleTestAsync(parts),
#endif
                // 取消进行中的指纹门：不做连接检查，尽力而为（客户端认证弹窗点取消时用）。
                IpcProtocol.CancelGate => DenyIfNotOwner(caller, "CANCELGATE", out string cancelDeny) ? cancelDeny : await HandleCancelGateAsync(),
                // 功能开关：不要求设备在线（纯本地设置）。
                IpcProtocol.Feature => await HandleFeatureAsync(parts),
                // 指纹注入信号长轮询：挂起等信号或超时，客户端零空转。
                IpcProtocol.Inject => await HandleInjectAsync(parts, ct),
                IpcProtocol.Ota    => IpcProtocol.ErrOtaNotAvailable, // OTA 待阶段5实现
                // IPC 加固健康状态（只读，任何人可查；只放枚举值，不放路径）。
                IpcProtocol.Security => parts.Length >= 2 && parts[1] == IpcProtocol.SecurityStatus
                    ? HandleSecurityStatus() : IpcProtocol.ErrUnknownCommand,
                _ => IpcProtocol.ErrUnknownCommand,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 服务停止：INJECT:POLL 这类长轮询会被取消，是正常关停路径，不是异常。
            _log.LogDebug("请求因服务停止而取消: {Verb}", verb);
            return IpcProtocol.Error;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "处理请求异常: {Verb}", verb);
            return IpcProtocol.Error;
        }
    }

    /// <summary>设备页点固件版本那一行时读取，只读、不泄密，配对前也能用（固件不要求加密）。</summary>
    private async Task<string> HandleConnParamsAsync()
    {
        if (!_ble.IsConnected) return IpcProtocol.ErrNotConnected;
        var p = await _ble.GetConnParamsAsync();
        return p is { } v ? $"{IpcProtocol.Ok}:{v.Interval}:{v.Latency}:{v.Timeout}" : IpcProtocol.Error;
    }

    /// <summary>
    /// 功能开关读写。纯本地设置，不要求设备在线。
    /// ssh 需要连带启停 agent 进程，其余只落设置、由各功能入口自行判定。
    /// </summary>
    private async Task<string> HandleFeatureAsync(string[] parts)
    {
        if (parts.Length < 2) return IpcProtocol.ErrInvalidFormat;

        if (parts[1] == IpcProtocol.FeatureGet)
        {
            static string B(bool v) => v ? "1" : "0";
            return $"{IpcProtocol.Ok}:{B(_settings.UnlockEnabled)}:{B(_settings.LockEnabled)}:" +
                   $"{B(_settings.SshAgentEnabled)}:{B(_settings.ImkAgentEnabled)}:{B(_settings.OtpEnabled)}";
        }

        if (parts[1] == IpcProtocol.FeatureSet)
        {
            // FEATURE:SET:<name>:<0|1>
            if (parts.Length < 4) return IpcProtocol.ErrInvalidFormat;
            bool on = parts[3] == "1";
            switch (parts[2])
            {
                case IpcProtocol.FeatureUnlock: _settings.UnlockEnabled = on; break;
                case IpcProtocol.FeatureLock:   _settings.LockEnabled = on; break;
                case IpcProtocol.FeatureAgent:  _settings.ImkAgentEnabled = on; break;
                case IpcProtocol.FeatureOtp:    _settings.OtpEnabled = on; break;
                case IpcProtocol.FeatureSsh:
                    if (on) await _sshFeature.EnableAsync(); else await _sshFeature.DisableAsync();
                    break;
                default: return IpcProtocol.ErrInvalidFormat;
            }
            _log.LogInformation("功能开关 {Name} -> {On}", parts[2], on ? "ON" : "OFF");
            return IpcProtocol.Ok;
        }

        return IpcProtocol.ErrUnknownCommand;
    }

    /// <summary>
    /// owner 校验（设计稿 §3.5）。返回 true 表示要拒绝，<paramref name="response"/> 为拒绝应答。
    /// owner = 当前用户（控制台上登录的那位，见 <see cref="OwnerStore"/>）；控制台上还没人登录时一律拒绝。
    /// 调用方身份取不到时按「不是 owner」拒绝：身份只能用来拒绝，不能用来放行。
    /// </summary>
    private bool DenyIfNotOwner(CallerIdentity? caller, string what, out string response)
    {
        response = IpcProtocol.DenyNotOwner;
        if (caller is null)
        {
            _log.LogWarning("{What}：取不到调用方身份，拒绝", what);
            return true;
        }
        if (_owner.IsOwner(caller.Sid) == true) return false;
        _log.LogWarning("{What}：调用方不是 owner，拒绝（{Caller}）", what, caller);
        return true;
    }

    private static readonly System.Security.Principal.SecurityIdentifier LocalSystemSid =
        new(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);

    /// <summary>
    /// 别的用户（不是当前用户）发来的请求该回什么；null = 照常处理。
    ///
    /// 每个用户的绑定、设备、登录密码是分开的。切换用户后留在后台的客户端、runas 起的进程
    /// 问到的不该是当前用户的状态：状态类查询按「你自己还什么都没有」回答，其余一律
    /// <c>DENY:NOT_OWNER</c>（轮到他坐到电脑前时，他就是当前用户，一切照常）。
    /// 与用户无关的全机状态（加固健康、功能开关、SSH agent / WSL 开没开）照常回答。
    /// </summary>
    private async Task<string?> ForeignUserResponseAsync(string[] parts, CallerIdentity? caller, CancellationToken ct)
    {
        if (caller is null || caller.Sid.Equals(LocalSystemSid)) return null;
        if (_owner.IsOwner(caller.Sid) == true) return null;

        string key = CommandKey(parts);
        switch (key)
        {
            // 带上原因：不然远程桌面里的用户只会看到「等待蓝牙连接」，而系统蓝牙明明显示已连接。
            // 只说「你不是坐在这台电脑前的那位」，不透露当前用户的任何状态。
            case "STATUS":
                NoteForeignStatusQuery(caller);
                return $"{IpcProtocol.Status}:0::{IpcProtocol.StatusNotConsoleUser}";
            case "PAIR:STATUS": return $"{IpcProtocol.Ok}:UNPAIRED";
            case "PASS:STATUS": return $"{IpcProtocol.Ok}:NOTSET";
            case "SECURITY:STATUS" or "FEATURE:GET" or "SSHAGENT:STATUS" or "WSL:STATUS": return null;
            case "INJECT:POLL":
                // 长轮询照样挂满再回空：立刻回的话后台客户端会空转，而信号是当前用户的，不能给他。
                await Task.Delay(TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
                return IpcProtocol.Ok;
        }
        return ReadOnlyCommands.Contains(key) ? IpcProtocol.ErrNotConnected : IpcProtocol.DenyNotOwner;
    }

    /// <summary>
    /// SECURITY:STATUS（设计稿 §4）。各项是给人看的健康提示，不是安全判定的输入（§9.2）：
    ///   cp_pipe: ok / squatted / unknown（还没触发过解锁）
    ///   service_pipe: ok / contended（某条管道的首实例创建失败，名字被占）
    ///   caller_check: signed / path-only（Service 未签名）/ off（--allow-unsigned-clients）
    ///   data_acl: ok / loose（数据目录 DACL 里仍有 Users / Everyone）
    ///   pairing_scope: user / machine（未迁移）/ unreadable（服务账户被改过）/ none（未配对）
    ///   owner: set / unset
    /// </summary>
    private string HandleSecurityStatus()
    {
        _ = _security.IsPaired; // 刷新 KeyScope
        string cp = _unlocker.LastPeerCheck switch
        {
            ScreenUnlocker.PeerCheck.Ok => "ok",
            ScreenUnlocker.PeerCheck.Squatted => "squatted",
            _ => "unknown",
        };
        string pipe = _status.AnyPipeContended ? "contended" : "ok";
        string acl = _dataDir.IsLoose() ? "loose" : "ok";
        string scope = _pairing.KeyScope switch
        {
            PairingStore.Scope.User => "user",
            PairingStore.Scope.Machine => "machine",
            PairingStore.Scope.Unreadable => "unreadable",
            _ => "none",
        };
        return $"{IpcProtocol.Ok}:cp_pipe={cp};service_pipe={pipe};caller_check={_policy.Mode};" +
               $"data_acl={acl};pairing_scope={scope};owner={(_owner.IsSet ? "set" : "unset")}";
    }

    /// <summary>取消进行中的指纹门，让设备停止闪灯等待，等待中的操作立即以失败收尾。</summary>
    private async Task<string> HandleCancelGateAsync()
    {
        await _ble.CancelGateAsync();
        return IpcProtocol.Ok;
    }

    /// <summary>
    /// 指纹注入信号长轮询。INJECT:POLL -&gt; 挂起最多 25 秒，期间来了指纹信号立即以
    /// OK:&lt;pageId&gt;（并消费掉）返回，否则超时回 OK。客户端拿到响应后立刻发起下一发，
    /// 从而零空转、近乎推送级延迟。管道为多实例并发，挂起不影响其它 IPC。
    /// </summary>
    private async Task<string> HandleInjectAsync(string[] parts, CancellationToken ct)
    {
        if (parts.Length >= 2 && parts[1] == IpcProtocol.InjectPoll)
        {
            await _injectionSignal.WaitForSignalAsync(TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
            return _injectionSignal.Consume(out ushort pageId)
                ? $"{IpcProtocol.Ok}{IpcProtocol.Sep}{pageId}"
                : IpcProtocol.Ok;
        }
        return IpcProtocol.ErrInvalidFormat;
    }

    private string HandleStatus()
    {
        // STATUS → STATUS:1:deviceName | STATUS:0: | STATUS:0::<原因>
        if (_ble.IsConnected) return $"{IpcProtocol.Status}:1:{_ble.DeviceName}";
        return _ble.ClaimedByOtherUserSeen
            ? $"{IpcProtocol.Status}:0::{IpcProtocol.StatusClaimedByOther}"
            : $"{IpcProtocol.Status}:0:";
    }

#if IMMUROK_TEST_HOOKS
    /// <summary>测试钩子的命令字。只存在于 -p:TestHooks=true 的构建里。</summary>
    private const string TestVerb = "TEST";

    /// <summary>TEST:STALE_RESUME —— 见 <see cref="BleManager.TestStaleResumeAsync"/>。</summary>
    private async Task<string> HandleTestAsync(string[] parts)
    {
        if (parts.Length < 2) return IpcProtocol.ErrInvalidFormat;
        switch (parts[1])
        {
            case "STALE_RESUME":
                return await _ble.TestStaleResumeAsync().ConfigureAwait(false) is { } err
                    ? $"{IpcProtocol.Error}:{err}" : IpcProtocol.Ok;
            default:
                return IpcProtocol.ErrUnknownCommand;
        }
    }
#endif

    private long _foreignStatusLogTick = long.MinValue;

    /// <summary>
    /// 别的用户在问状态：十分钟记一条（客户端每秒问一次）。这条日志是排查「系统显示已连接、
    /// App 说没连」时分清「服务没去连」和「服务不认这位调用方」的唯一线索。
    /// </summary>
    private void NoteForeignStatusQuery(CallerIdentity caller)
    {
        long now = Environment.TickCount64;
        long last = Volatile.Read(ref _foreignStatusLogTick);
        if (last != long.MinValue && now - last < 10 * 60_000) return;
        Volatile.Write(ref _foreignStatusLogTick, now);
        _log.LogWarning(
            "状态查询来自非当前用户，按未连接回答（{Caller}；当前用户{Active}）。" +
            "远程桌面会话、切换用户后留在后台的客户端、以其他账户身份运行的客户端都属于这种情况",
            caller, _owner.IsSet ? "已认出" : "尚未认出");
    }

    /// <summary>INFO → OK:&lt;paired 0/1&gt;:&lt;battery 或 -1&gt;:&lt;fw 或 -&gt;:&lt;fpcount&gt;</summary>
    private async Task<string> HandleInfoAsync()
    {
        if (!_ble.IsConnected) return IpcProtocol.ErrNotConnected;
        var info = await _ble.GetDeviceInfoAsync();
        if (info is null) return IpcProtocol.Error;
        var (paired, battery, fw, fpCount) = info.Value;
        return $"{IpcProtocol.Ok}:{(paired ? 1 : 0)}:{battery ?? -1}:{fw ?? "-"}:{fpCount}";
    }

    private async Task<string> HandleFpAsync(string[] parts, CallerIdentity? caller, CancellationToken ct)
    {
        if (parts.Length < 2) return IpcProtocol.ErrInvalidFormat;
        if (!_ble.IsConnected) return IpcProtocol.ErrNotConnected;

        switch (parts[1])
        {
            case "ROUTING":
            {
                if (DenyIfNotOwner(caller, "FP:ROUTING", out string deny)) return deny;
                if (parts.Length != 3 || !byte.TryParse(parts[2], out byte index) ||
                    (index >= FingerprintRouting.SlotCount && index != FingerprintRouting.StatusIndex))
                    return IpcProtocol.ErrInvalidFormat;
                byte[]? frame = await _ble.ReadRoutingAsync(index, ct);
                if (index == FingerprintRouting.StatusIndex && FingerprintRouting.IsLegacyStatusResponse(frame))
                    return "ERROR:UNSUPPORTED";
                if (frame is null) return "ERROR:ROUTING_UNAVAILABLE";
                bool valid = index == FingerprintRouting.StatusIndex
                    ? FingerprintRouting.ParseStatus(frame) is not null
                    : FingerprintRouting.ParseRoute(frame) is not null;
                return valid ? $"OK:{Convert.ToBase64String(frame)}" : IpcProtocol.Error;
            }
            case "ROUTESET":
            {
                if (DenyIfNotOwner(caller, "FP:ROUTESET", out string deny)) return deny;
                if (parts.Length != 6 || !ushort.TryParse(parts[2], out ushort revision) ||
                    !byte.TryParse(parts[3], out byte op) || !byte.TryParse(parts[4], out byte index) ||
                    parts[5].Length > 32)
                    return IpcProtocol.ErrInvalidFormat;
                byte[] value;
                try { value = Convert.FromBase64String(parts[5]); }
                catch (FormatException) { return IpcProtocol.ErrInvalidFormat; }
                var action = (RoutingAction)op;
                byte[]? payload = FingerprintRouting.EncodeChange(revision, action, index, value);
                if (payload is null) return IpcProtocol.ErrInvalidFormat;
                byte? status = await _ble.ChangeRoutingAsync(payload, ct);
                return status switch
                {
                    0 => IpcProtocol.Ok,
                    0xf6 => "ERROR:STALE",
                    0xfd => "ERROR:BUSY",
                    0x06 or null => "ERROR:TIMEOUT",
                    _ => $"ERROR:ROUTING_{status:X2}",
                };
            }
            case IpcProtocol.FpList:
            {
                List<FingerprintSlot>? slots = await _ble.GetFingerprintListAsync();
                if (slots is null) return IpcProtocol.ErrNotConnected;
                int count = slots.Count(s => s.Enrolled);
                return $"{IpcProtocol.Ok}:{count}";
            }
            case IpcProtocol.FpSlots:
            {
                byte? bitmap = await _ble.GetFingerprintBitmapAsync();
                if (bitmap is null) return IpcProtocol.ErrNotConnected;
                return $"{IpcProtocol.Ok}:{bitmap.Value}";
            }
            case IpcProtocol.FpEnroll:
            {
                if (parts.Length < 3 || !byte.TryParse(parts[2], out byte slot))
                    return IpcProtocol.ErrInvalidSlot;
                bool ok = await _ble.StartEnrollmentAsync(slot);
                return ok ? $"{IpcProtocol.Ok}:ENROLL_STARTED" : IpcProtocol.ErrEnrollFailed;
            }
            case IpcProtocol.FpDelete:
            {
                if (parts.Length < 3 || !byte.TryParse(parts[2], out byte slot))
                    return IpcProtocol.ErrInvalidSlot;
                bool ok = await _ble.DeleteFingerprintAsync(slot, ct);
                return ok ? $"{IpcProtocol.Ok}:DELETED" : IpcProtocol.ErrDeleteFailed;
            }
            case IpcProtocol.FpStatus:
                return $"{IpcProtocol.Ok}:IDLE";
            default:
                return IpcProtocol.ErrUnknownCommand;
        }
    }

    private async Task<string> HandlePairAsync(string[] parts, CallerIdentity? caller, CancellationToken ct)
    {
        if (parts.Length < 2) return IpcProtocol.ErrInvalidFormat;

        switch (parts[1])
        {
            case IpcProtocol.PairStatus:
            {
                if (!_security.IsPaired) return $"{IpcProtocol.Ok}:UNPAIRED";
                // 本地有钥匙之外，再带上连接后挑战响应校验的结论（刚连上时最多等它 1.5 s）。
                // 后缀是追加的：老客户端只认 PAIRED / UNPAIRED，照旧当已配对。
                return await _ble.GetKeyCheckAsync(waitMs: 1500) switch
                {
                    BleManager.KeyCheck.Mismatch => $"{IpcProtocol.Ok}:PAIRED:{IpcProtocol.PairKeyMismatch}",
                    BleManager.KeyCheck.DeviceUnpaired => $"{IpcProtocol.Ok}:PAIRED:{IpcProtocol.PairKeyMissing}",
                    _ => $"{IpcProtocol.Ok}:PAIRED",
                };
            }

            case IpcProtocol.PairStart:
            {
                // 重新配对等于换设备 / 换主人：已有 owner 时只有 owner 能做；要换人先 PAIR:RESET。
                if (DenyIfNotOwner(caller, "PAIR:START", out string deny)) return deny;
                if (!_ble.IsConnected) return IpcProtocol.ErrNotConnected;
                PairFailureReason reason = await _ble.StartPairingAsync(ct: ct);
                return reason == PairFailureReason.None ? $"{IpcProtocol.Ok}:PAIRED" : PairFailureFrame(reason);
            }
            case IpcProtocol.PairReset:
            {
                if (DenyIfNotOwner(caller, "PAIR:RESET", out string deny)) return deny;
                _ble.ResetPairing();
                return $"{IpcProtocol.Ok}:RESET";
            }

            default:
                return IpcProtocol.ErrUnknownCommand;
        }
    }

    /// <summary><c>ERROR:&lt;REASON&gt;</c>；Generic 附上 BleManager 记下的具体阶段与设备回包，界面原样显示便于排查。</summary>
    private string PairFailureFrame(PairFailureReason reason)
    {
        string frame = $"{IpcProtocol.Error}:{reason.ToString().ToUpperInvariant()}";
        return reason == PairFailureReason.Generic && _ble.LastPairFailureDetail is { } d ? $"{frame}:{d}" : frame;
    }

    /// <summary>
    /// 流式配对：把设备的 0x34 阶段通知实时推给客户端，最后一帧为终态。
    /// 帧格式：<c>PROGRESS:&lt;PairStage&gt;</c>，指纹按错时附剩余次数
    /// <c>PROGRESS:FingerprintRejected:&lt;remaining&gt;</c>；终态 <c>OK:PAIRED</c> / <c>ERROR:*</c>
    /// （与非流式 <c>PAIR:START</c> 的终态一致，客户端解析逻辑不用分家）。
    /// </summary>
    public async Task HandlePairStartStreamAsync(CallerIdentity? caller, Func<string, Task> writeFrame, CancellationToken ct)
    {
        if (DenyIfNotOwner(caller, "PAIR:START", out string deny))
        {
            await writeFrame(deny);
            return;
        }
        if (!_ble.IsConnected)
        {
            await writeFrame(IpcProtocol.ErrNotConnected);
            return;
        }

        // 起始阶段要靠槽位状态判断：设备上已有另一台主机时固件先挂指纹门。
        // 读不到就按「只等按键」处理——旧固件本来就是单主机，只有这一步。
        bool fpGateFirst = false;
        var slots = await _ble.GetHostSlotStatusAsync();
        if (slots is { Supported: true, Bitmap: > 0 }) fpGateFirst = true;

        var channel = Channel.CreateUnbounded<string>();
        void OnProgress(BleManager.PairStage stage, int remaining)
            => channel.Writer.TryWrite(remaining >= 0
                ? $"PROGRESS:{stage}:{remaining}"
                : $"PROGRESS:{stage}");

        _ble.PairProgress += OnProgress;
        // 进度帧要边产生边发，所以另起一个泵；配对本身在当前流程里跑。
        // 两者不会同时写管道：先 Complete 关掉泵、await 它退出，再写终态帧。
        Task pump = Task.Run(async () =>
        {
            await foreach (string m in channel.Reader.ReadAllAsync(CancellationToken.None))
                await writeFrame(m);
        }, CancellationToken.None);

        string terminal;
        try
        {
            PairFailureReason reason = await _ble.StartPairingAsync(fpGateFirst, ct: ct);
            terminal = reason == PairFailureReason.None ? $"{IpcProtocol.Ok}:PAIRED" : PairFailureFrame(reason);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "流式配对异常");
            terminal = IpcProtocol.Error;
        }
        finally
        {
            _ble.PairProgress -= OnProgress;
            channel.Writer.TryComplete();
        }

        try { await pump; } catch (Exception ex) { _log.LogDebug(ex, "配对进度泵结束"); }
        await writeFrame(terminal);
    }

    /// <summary>续期间隔。设备侧 60 秒不续期自动退出诊断模式。</summary>
    private static readonly TimeSpan FpDiagRenew = TimeSpan.FromSeconds(20);
    /// <summary>还没开起来时（命令超时、设备正忙着别的门）的重试间隔。</summary>
    private static readonly TimeSpan FpDiagRetry = TimeSpan.FromSeconds(5);
    private int _fpDiagViewers;

    /// <summary>
    /// 指纹识别测试流（FP:DIAG）：连接保持期间让设备处于诊断模式，把每次触摸的结局转给客户端。
    /// 模式跟连接绑在一起而不是一对开 / 关请求：客户端崩了也会关掉。
    /// <paramref name="readFrame"/> 读客户端的下一帧；它一返回（对端关闭，或发来任何一帧）流就结束。
    /// </summary>
    public async Task HandleFpDiagStreamAsync(CallerIdentity? caller, Func<string, Task> writeFrame,
        Func<Task<string?>> readFrame, CancellationToken ct)
    {
        // 诊断期间触摸不解锁、长按不锁屏，只能由坐在电脑前的那位打开。
        if (DenyIfNotOwner(caller, "FP:DIAG", out string notOwner))
        {
            await writeFrame(notOwner);
            return;
        }

        var channel = Channel.CreateUnbounded<string>();
        void OnTouch(FpDiagEvent e) => channel.Writer.TryWrite(FpDiagFrame.Touch(e));
        void OnLongPress() => channel.Writer.TryWrite(FpDiagFrame.LongPress);

        _ble.FpDiagTouch += OnTouch;
        _ble.FpDiagLongPress += OnLongPress;
        Interlocked.Increment(ref _fpDiagViewers);
        _log.LogInformation("指纹识别测试：开始");
        try
        {
            Task<string?> gone = readFrame();
            Task<bool>? ready = null;
            FpDiagState? state = null;
            long lastTry = 0;
            bool tried = false;

            while (!ct.IsCancellationRequested)
            {
                FpDiagState? next = state;
                if (!_ble.IsConnected)
                {
                    tried = false; // 链路回来后立刻重新打开
                    next = FpDiagState.Disconnected;
                }
                else
                {
                    TimeSpan pace = state == FpDiagState.Running ? FpDiagRenew : FpDiagRetry;
                    if (!tried || Environment.TickCount64 - lastTry >= (long)pace.TotalMilliseconds)
                    {
                        tried = true;
                        lastTry = Environment.TickCount64;
                        if (await _ble.SetFpDiagAsync(true).ConfigureAwait(false))
                            next = FpDiagState.Running;
                        else if (!_ble.IsConnected)
                            next = FpDiagState.Disconnected;
                        // 已经跑起来之后的一次续期失败多半是命令超时，不当成「固件不支持」。
                        else if (state != FpDiagState.Running)
                            next = FpDiagState.Unsupported;
                    }
                }
                if (next != state && next is { } s)
                {
                    state = next;
                    await writeFrame(FpDiagFrame.State(s));
                }

                ready ??= channel.Reader.WaitToReadAsync(ct).AsTask();
                Task done = await Task.WhenAny(gone, ready, Task.Delay(1000, ct)).ConfigureAwait(false);
                if (done == gone) break;
                if (ready.IsCompleted)
                {
                    ready = null;
                    while (channel.Reader.TryRead(out string? frame)) await writeFrame(frame);
                }
            }
        }
        catch (OperationCanceledException) { /* 服务停止 */ }
        catch (Exception ex)
        {
            // 对端关闭时写帧会抛，属正常收场。
            _log.LogDebug(ex, "指纹识别测试流结束");
        }
        finally
        {
            _ble.FpDiagTouch -= OnTouch;
            _ble.FpDiagLongPress -= OnLongPress;
            // 最后一个窗口关掉才退出诊断模式。
            if (Interlocked.Decrement(ref _fpDiagViewers) == 0)
            {
                try { await _ble.SetFpDiagAsync(false).ConfigureAwait(false); }
                catch (Exception ex) { _log.LogDebug(ex, "关闭指纹诊断模式失败（设备 60 秒内自行退出）"); }
            }
            _log.LogInformation("指纹识别测试：结束");
        }
    }

    /// <summary>
    /// 流式指纹录入：一路把设备的 0x11 进度事件推给客户端，最后一帧为终态。
    /// 帧格式：<c>PROGRESS:&lt;Event&gt;:&lt;current&gt;:&lt;total&gt;</c>；终态 <c>OK:COMPLETE</c> / <c>ERROR:*</c>。
    /// 设备要求先过指纹门时，最先推一帧 <c>PROGRESS:Verify:0:0</c>（服务端合成，设备此时不发帧），
    /// 客户端据此显示「先用已登记的手指验证」，而不是直接摆出采集引导。
    /// </summary>
    public async Task HandleEnrollStreamAsync(string request, Func<string, Task> writeFrame, CancellationToken ct)
    {
        string[] parts = request.Split(IpcProtocol.Sep);
        if (parts.Length < 3 || !byte.TryParse(parts[2], out byte slot))
        {
            await writeFrame(IpcProtocol.ErrInvalidSlot);
            return;
        }
        if (!_ble.IsConnected)
        {
            await writeFrame(IpcProtocol.ErrNotConnected);
            return;
        }

        var channel = Channel.CreateUnbounded<string>();
        void OnProgress(FpEnrollEvent ev, int cur, int total)
        {
            channel.Writer.TryWrite($"PROGRESS:{ev}:{cur}:{total}");
            if (ev == FpEnrollEvent.Complete)
            {
                channel.Writer.TryWrite($"{IpcProtocol.Ok}:COMPLETE");
                channel.Writer.TryComplete();
            }
            else if (ev == FpEnrollEvent.Failed)
            {
                channel.Writer.TryWrite(cur == FpEnrollFailReason.Duplicate
                    ? IpcProtocol.ErrEnrollDuplicate : IpcProtocol.ErrEnrollFailed);
                channel.Writer.TryComplete();
            }
        }

        _ble.EnrollProgress += OnProgress;
        try
        {
            (bool started, bool waitFp) = await _ble.StartEnrollmentGatedAsync(slot);
            if (!started)
            {
                await writeFrame(IpcProtocol.ErrEnrollFailed);
                return;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (waitFp)
            {
                // 门期间设备不发任何帧：固件 25s 后自己放弃（FP_GATE_TIMEOUT_MS），这里等 30s 没见到
                // 第一帧就按超时收场，不让窗口在「请验证」上挂满 90s。第一帧到了再换成整段录入的 90s。
                await writeFrame("PROGRESS:Verify:0:0");
                timeoutCts.CancelAfter(30000);
            }
            else timeoutCts.CancelAfter(90000);
            try
            {
                bool first = true;
                await foreach (string msg in channel.Reader.ReadAllAsync(timeoutCts.Token))
                {
                    if (first && waitFp) timeoutCts.CancelAfter(90000);
                    first = false;
                    await writeFrame(msg);
                }
            }
            catch (OperationCanceledException)
            {
                await _ble.CancelEnrollmentAsync();
                await writeFrame(IpcProtocol.Timeout);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "流式录入异常");
            await writeFrame(IpcProtocol.Error);
        }
        finally
        {
            _ble.EnrollProgress -= OnProgress;
        }
    }

    /// <summary>
    /// 流式 OTA 推送。请求 <c>OTA:PUSH:&lt;base64 整个 .imfw&gt;</c>；
    /// 推送中回 <c>PROGRESS:&lt;百分比整数&gt;</c>，终态 <c>OK:DONE</c> / <c>ERROR:&lt;原因&gt;</c>。
    /// </summary>
    public async Task HandleOtaPushStreamAsync(string request, Func<string, Task> writeFrame, CancellationToken ct)
    {
        // OTA:PUSH:<base64>
        int idx = request.IndexOf(":PUSH:", StringComparison.Ordinal);
        if (idx < 0) { await writeFrame(IpcProtocol.ErrInvalidFormat); return; }
        string b64 = request[(idx + 6)..];
        byte[] imfw;
        try { imfw = Convert.FromBase64String(b64); }
        catch { await writeFrame(IpcProtocol.ErrInvalidFormat); return; }

        if (!_ble.OtaAvailable) { await writeFrame(IpcProtocol.ErrOtaNotAvailable); return; }

        var engine = new OtaEngine(_ble, _log);
        int lastPct = -1;
        var progressQueue = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void OnProgress(double f)
        {
            int pct = (int)(f * 100);
            if (pct != lastPct) { lastPct = pct; progressQueue.Enqueue($"PROGRESS:{pct}"); }
        }

        // 边推送边把进度刷给客户端。
        var pushTask = engine.PushAsync(imfw, OnProgress, ct);
        while (!pushTask.IsCompleted)
        {
            while (progressQueue.TryDequeue(out string? msg)) await writeFrame(msg);
            await Task.WhenAny(pushTask, Task.Delay(200, CancellationToken.None));
        }
        while (progressQueue.TryDequeue(out string? msg)) await writeFrame(msg);

        try
        {
            var result = await pushTask;
            await writeFrame(result.Ok ? $"{IpcProtocol.Ok}:DONE" : $"{IpcProtocol.Error}:{result.Message}");
        }
        catch (OperationCanceledException) { await writeFrame(IpcProtocol.Timeout); }
        catch (Exception ex)
        {
            _log.LogError(ex, "OTA 推送异常");
            await writeFrame($"{IpcProtocol.Error}:{ex.Message}");
        }
    }

    /// <summary>KEY:LIST 的回包：OK:&lt;idx,b64name,b64extra&gt;;…；读不到设备回 ERROR（不冒充「没有条目」）。</summary>
    private static string FormatKeyList(IReadOnlyList<KeyListEntry>? entries)
        => entries is null
            ? IpcProtocol.Error
            : $"{IpcProtocol.Ok}:{string.Join(";", entries.Select(e => $"{e.Index},{B64(e.Name)},{(e.Extra.Length > 0 ? B64(e.Extra) : "")}"))}";

    /// <summary>
    /// 带进度的列表（流式，托盘 Keys 页用）：KEY:LISTP:&lt;cat&gt; → 若干 PROGRESS:&lt;已读&gt;:&lt;总数&gt;，
    /// 末帧与 KEY:LIST 相同。命中缓存时没有进度帧，直接末帧。
    /// </summary>
    public async Task HandleKeyListStreamAsync(string request, CallerIdentity? caller, Func<string, Task> writeFrame,
        CancellationToken ct)
    {
        string[] parts = request.Split(IpcProtocol.Sep);
        if (parts.Length < 3 || !byte.TryParse(parts[2], out byte cat) || cat > BleManager.CatApi)
        {
            await writeFrame(IpcProtocol.ErrInvalidFormat);
            return;
        }
        if (DenyIfNotOwner(caller, "KEY:LISTP", out string deny)) { await writeFrame(deny); return; }
        if (!_ble.IsConnected) { await writeFrame(IpcProtocol.ErrNotConnected); return; }

        // 进度回调在读设备的循环里同步触发；帧经 channel 交给这边按序写，读设备不等管道。
        var channel = System.Threading.Channels.Channel.CreateUnbounded<string>(
            new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true });
        var read = Task.Run(async () =>
        {
            try
            {
                var entries = await _keyList.GetAsync(cat,
                    (done, total) => channel.Writer.TryWrite($"PROGRESS:{done}:{total}"), ct);
                channel.Writer.TryWrite(FormatKeyList(entries));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "读取密钥列表失败");
                channel.Writer.TryWrite(IpcProtocol.Error);
            }
            finally { channel.Writer.TryComplete(); }
        }, CancellationToken.None);
        await foreach (string frame in channel.Reader.ReadAllAsync(ct)) await writeFrame(frame);
        await read;
    }

    /// <summary>密钥库：SSH / OTP / API 列表、TOTP 取码、删除、SSH 公钥导出。</summary>
    private async Task<string> HandleKeyAsync(string[] parts, CallerIdentity? caller)
    {
        if (parts.Length < 2) return IpcProtocol.ErrInvalidFormat;
        if (!_ble.IsConnected) return IpcProtocol.ErrNotConnected;

        switch (parts[1])
        {
            case IpcProtocol.KeyList:
            {
                if (parts.Length < 3 || !byte.TryParse(parts[2], out byte cat) || cat > BleManager.CatApi)
                    return IpcProtocol.ErrInvalidFormat;
                // 列表也只给 owner（2026-09-06 用户决定）：值拿不到，名字也没必要给另一个账号看。
                if (DenyIfNotOwner(caller, "KEY:LIST", out string deny)) return deny;
                return FormatKeyList(await _keyList.GetAsync(cat));
            }
            case IpcProtocol.KeyOtp:
            {
                // 读秘密只给 owner（2026-09-06 多用户测试后补上）：切换用户后另一账号的进程还活着，
                // 而指纹门预算是服务级的——owner 为别的事触摸一次，对方 60s 内不用触摸就能读走。
                // 与 SSH agent 管道（ACL 只给 owner）、AUTH / APPROVE 的 owner 校验对齐。
                if (DenyIfNotOwner(caller, "KEY:OTP", out string deny)) return deny;
                if (!_settings.OtpEnabled) return IpcProtocol.Deny; // 功能开关：OTP 已关闭
                if (parts.Length < 3 || !byte.TryParse(parts[2], out byte idx))
                    return IpcProtocol.ErrInvalidFormat;
                string? code = await _ble.GetOtpCodeAsync(idx);
                return code is null ? IpcProtocol.Deny : $"{IpcProtocol.Ok}:{code}";
            }
            case IpcProtocol.KeyApi:
            {
                // 读 API 值：与 imk 管道的 GET:api 同一条路径（固件 KEY_READ 指纹门 + GateBudget），
                // 同样只给 owner。不进 DeviceGatedForAll——这条只给托盘客户端用，imk 走自己的管道。
                if (DenyIfNotOwner(caller, "KEY:API", out string deny)) return deny;
                if (parts.Length < 3 || !byte.TryParse(parts[2], out byte idx))
                    return IpcProtocol.ErrInvalidFormat;
                byte[]? entry = await _ble.ReadKeyEntryAsync(BleManager.CatApi, idx);
                if (entry is null || entry.Length <= 32) return IpcProtocol.Deny;
                // api_entry: name[32] + key[128]。取 key 区，截到首个 NUL。
                int end = 32;
                while (end < entry.Length && entry[end] != 0) end++;
                return $"{IpcProtocol.Ok}:{B64(System.Text.Encoding.UTF8.GetString(entry, 32, end - 32))}";
            }
            case IpcProtocol.KeyDelete:
            {
                if (parts.Length < 4 || !byte.TryParse(parts[2], out byte cat) || !byte.TryParse(parts[3], out byte idx))
                    return IpcProtocol.ErrInvalidFormat;
                bool fresh = await _keyList.IsFreshAsync(cat);
                bool ok = await _ble.DeleteKeyAsync(cat, idx);
                if (ok) await _keyList.ApplyAsync(cat, fresh, new KeyListChange.Deleted(idx));
                if (ok && cat == BleManager.CatSsh) _sshAgent.InvalidateIdentities();
                return ok ? IpcProtocol.Ok : IpcProtocol.Deny;
            }
            case IpcProtocol.KeySshPub:
            {
                if (parts.Length < 3 || !byte.TryParse(parts[2], out byte idx))
                    return IpcProtocol.ErrInvalidFormat;
                byte[]? pub = await _ble.SshGetPubAsync(idx);
                if (pub is null) return IpcProtocol.Error;
                string name = await _ble.ReadKeyNameAsync(BleManager.CatSsh, idx) ?? "immurok";
                return $"{IpcProtocol.Ok}:{B64(BleManager.SshAuthorizedKey(pub, name))}:{B64(BleManager.SshFingerprint(pub))}";
            }
            case IpcProtocol.KeyAddOtp:
            {
                // KEY:ADDOTP:<b64name>:<b64service>:<b64secretBase32>
                if (parts.Length < 5) return IpcProtocol.ErrInvalidFormat;
                string name = FromB64(parts[2]);
                string service = FromB64(parts[3]);
                byte[]? secret = Base32Decode(FromB64(parts[4]));
                if (secret is null || secret.Length == 0) return IpcProtocol.ErrInvalidFormat;
                byte[] secretField = new byte[32];
                Array.Copy(secret, 0, secretField, 0, Math.Min(32, secret.Length));
                byte[] blob = Concat(BleManager.BuildField(name, 30), BleManager.BuildField(service, 30), secretField);
                bool fresh = await _keyList.IsFreshAsync(BleManager.CatOtp);
                bool ok = await _ble.WriteKeyEntryAsync(BleManager.CatOtp, 0xFF, blob);
                if (ok)
                    await _keyList.ApplyAsync(BleManager.CatOtp, fresh, new KeyListChange.Added(
                        BleManager.FieldText(name, 30), BleManager.FieldText(service, 30)));
                return ok ? IpcProtocol.Ok : IpcProtocol.Deny;
            }
            case IpcProtocol.KeyAddApi:
            {
                // KEY:ADDAPI:<b64name>:<b64value>
                if (parts.Length < 4) return IpcProtocol.ErrInvalidFormat;
                string name = FromB64(parts[2]);
                string value = FromB64(parts[3]);
                byte[] blob = Concat(BleManager.BuildField(name, 32), BleManager.BuildField(value, 128));
                bool fresh = await _keyList.IsFreshAsync(BleManager.CatApi);
                bool ok = await _ble.WriteKeyEntryAsync(BleManager.CatApi, 0xFF, blob);
                if (ok)
                    await _keyList.ApplyAsync(BleManager.CatApi, fresh, new KeyListChange.Added(BleManager.FieldText(name, 32), ""));
                return ok ? IpcProtocol.Ok : IpcProtocol.Deny;
            }
            case IpcProtocol.KeySshGen:
            {
                // KEY:SSHGEN:<b64name>
                if (parts.Length < 3) return IpcProtocol.ErrInvalidFormat;
                string name = FromB64(parts[2]);
                bool fresh = await _keyList.IsFreshAsync(BleManager.CatSsh);
                var res = await _ble.SshGenerateAsync(name);
                if (res is null) return IpcProtocol.Deny;
                await _keyList.ApplyAsync(BleManager.CatSsh, fresh, new KeyListChange.Added(
                    BleManager.FieldText(name, 16), BleManager.SshFingerprint(res.Value.PubBe), res.Value.Idx));
                // 新钥匙要进 ssh-agent 的身份列表，否则 ssh 不会拿它去认证（缓存非空时不会自己刷新）。
                _sshAgent.InvalidateIdentities();
                return $"{IpcProtocol.Ok}:{B64(BleManager.SshAuthorizedKey(res.Value.PubBe, name))}:{B64(BleManager.SshFingerprint(res.Value.PubBe))}";
            }
            case IpcProtocol.KeyUpdate:
            {
                // KEY:UPDATE:<cat>:<idx>:<b64name>:<b64service> —— 仅改 name(+OTP service)，
                // 只写 name 字段；密文区靠固件 staging(1.2.8+) 从 flash 预载保留。
                if (parts.Length < 5 || !byte.TryParse(parts[2], out byte cat) || !byte.TryParse(parts[3], out byte idx))
                    return IpcProtocol.ErrInvalidFormat;
                string name = FromB64(parts[2 + 2]);      // parts[4]
                string service = parts.Length > 5 ? FromB64(parts[5]) : "";
                byte[] payload = cat switch
                {
                    BleManager.CatSsh => BleManager.BuildField(name, 16),
                    BleManager.CatOtp => Concat(BleManager.BuildField(name, 30), BleManager.BuildField(service, 30)),
                    _                 => BleManager.BuildField(name, 32), // API
                };
                bool fresh = await _keyList.IsFreshAsync(cat);
                bool ok = await _ble.WriteKeyEntryAsync(cat, idx, payload);
                if (ok)
                {
                    int len = BleManager.NameFieldLen(cat);
                    await _keyList.ApplyAsync(cat, fresh, new KeyListChange.Renamed(idx, BleManager.FieldText(name, len),
                        cat == BleManager.CatOtp ? BleManager.FieldText(service, 30) : null));
                }
                if (ok && cat == BleManager.CatSsh) _sshAgent.InvalidateIdentities(); // agent 列出的名称跟着变
                return ok ? IpcProtocol.Ok : IpcProtocol.Deny;
            }
            default:
                return IpcProtocol.ErrUnknownCommand;
        }
    }

    private static string FromB64(string s)
    {
        try { return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch { return ""; }
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int total = 0;
        foreach (var p in parts) total += p.Length;
        byte[] r = new byte[total];
        int off = 0;
        foreach (var p in parts) { Array.Copy(p, 0, r, off, p.Length); off += p.Length; }
        return r;
    }

    /// <summary>RFC 4648 Base32 解码（忽略空格/连字符/大小写/填充）。失败返回 null。</summary>
    private static byte[]? Base32Decode(string input)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var cleaned = new System.Text.StringBuilder();
        foreach (char ch in input.Trim())
        {
            if (ch == '=' || ch == ' ' || ch == '-') continue;
            char up = char.ToUpperInvariant(ch);
            if (alphabet.IndexOf(up) < 0) return null;
            cleaned.Append(up);
        }
        string s = cleaned.ToString();
        if (s.Length == 0) return null;

        var output = new List<byte>(s.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (char ch in s)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(ch);
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                output.Add((byte)((buffer >> bits) & 0xFF));
            }
        }
        return output.ToArray();
    }

    private static string B64(string s) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(s));

    /// <summary>SSH agent 开关。</summary>
    private async Task<string> HandleSshAgentAsync(string[] parts)
    {
        if (parts.Length < 2) return IpcProtocol.ErrInvalidFormat;
        switch (parts[1])
        {
            case "STATUS":
                return $"{IpcProtocol.Ok}:{(_settings.SshAgentEnabled ? "ON" : "OFF")}";
            case "ON":
                // OK:TAKEN | ABSENT | TAKEOVER_FAILED | CONTENDED（见 SshAgentFeature）
                return $"{IpcProtocol.Ok}:{await _sshFeature.EnableAsync()}";
            case "OFF":
                // OK:RESTORED | NONE | RESTORE_FAILED
                return $"{IpcProtocol.Ok}:{await _sshFeature.DisableAsync()}";
            default:
                return IpcProtocol.ErrUnknownCommand;
        }
    }

    /// <summary>
    /// WSL2 支持开关。ON / OFF 只给 owner：ON 的回包里带 token，谁拿到谁就能让自己的 WSL 走指纹门。
    /// 不要主机侧门（与 SSHAGENT:ON 同理）：开关本身不放行秘密，WSL 里的 sudo / 签名 / 读秘密各自仍要触摸。
    /// </summary>
    private async Task<string> HandleWslAsync(string[] parts, CallerIdentity? caller)
    {
        if (parts.Length < 2) return IpcProtocol.ErrInvalidFormat;
        switch (parts[1])
        {
            case "STATUS":
                return $"{IpcProtocol.Ok}:{(_settings.WslEnabled ? "ON" : "OFF")}";
            case "ON":
                if (DenyIfNotOwner(caller, "WSL:ON", out string denyOn)) return denyOn;
                _log.LogInformation("WSL 支持 -> ON");
                return $"{IpcProtocol.Ok}:{_wsl.Enable()}";
            case "OFF":
                if (DenyIfNotOwner(caller, "WSL:OFF", out string denyOff)) return denyOff;
                await _wsl.DisableAsync();
                _log.LogInformation("WSL 支持 -> OFF");
                return IpcProtocol.Ok;
            default:
                return IpcProtocol.ErrUnknownCommand;
        }
    }

    /// <summary>
    /// 双主机槽位管理。
    /// 注意：连接检查按子命令分别做——CLEAROWN 在设备不在线时也必须可用（只清本地绑定），
    /// 否则本机会被旧绑定卡死、无法改配新设备。
    /// </summary>
    private async Task<string> HandleSlotAsync(string[] parts)
    {
        if (parts.Length < 2) return IpcProtocol.ErrInvalidFormat;

        switch (parts[1])
        {
            case IpcProtocol.SlotStatus:
            {
                if (!_ble.IsConnected) return IpcProtocol.ErrNotConnected;
                var s = await _ble.GetHostSlotStatusAsync();
                if (s is null) return IpcProtocol.Error;
                var (supported, bitmap, active) = s.Value;
                return $"{IpcProtocol.Ok}:{(supported ? 1 : 0)}:{bitmap}:{active}";
            }
            case IpcProtocol.SlotClearOwn:
            {
                // 不要求已连接：设备在线则通知设备清槽，不在线则只清本地绑定。
                var res = await _ble.ClearOwnSlotAsync();
                return res switch
                {
                    BleManager.ClearOwnResult.ClearedOnDevice => $"{IpcProtocol.Ok}:DEVICE",
                    BleManager.ClearOwnResult.ClearedLocalOnly => $"{IpcProtocol.Ok}:LOCAL",
                    BleManager.ClearOwnResult.Unconfirmed => "ERROR:SLOT_CLEAR_UNCONFIRMED",
                    _ => IpcProtocol.Reject,
                };
            }
            case IpcProtocol.SlotClear:
            {
                // 解绑「另一台」需要设备在线并过指纹门。
                if (!_ble.IsConnected) return IpcProtocol.ErrNotConnected;
                if (parts.Length < 3 || !byte.TryParse(parts[2], out byte slot))
                    return IpcProtocol.ErrInvalidFormat;
                bool ok = await _ble.ClearOtherSlotAsync(slot);
                return ok ? IpcProtocol.Ok : IpcProtocol.Deny;
            }
            default:
                return IpcProtocol.ErrUnknownCommand;
        }
    }

    /// <summary>登录密码配置（存 Windows 凭据管理器，供 CP 解锁时读取）。</summary>
    private string HandlePass(string[] parts, CallerIdentity? caller)
    {
        if (parts.Length < 2) return IpcProtocol.ErrInvalidFormat;
        switch (parts[1])
        {
            case IpcProtocol.PassStatus:
                return _creds.HasPassword() ? $"{IpcProtocol.Ok}:CONFIGURED" : $"{IpcProtocol.Ok}:NOTSET";

            case IpcProtocol.PassSet:
            {
                // PASS:SET:<b64user>:<b64pass>
                if (DenyIfNotOwner(caller, "PASS:SET", out string deny)) return deny;
                if (parts.Length < 4) return IpcProtocol.ErrInvalidFormat;
                string user, pass;
                try
                {
                    user = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(parts[2]));
                    pass = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(parts[3]));
                }
                catch { return IpcProtocol.ErrInvalidFormat; }
                if (string.IsNullOrEmpty(pass)) return IpcProtocol.ErrInvalidFormat;
                // 未带用户名时用调用方账户（DOMAIN\user）。不能用 Environment.UserName：
                // Service 跑在 SYSTEM 下，那会存成 "SYSTEM"。
                if (string.IsNullOrEmpty(user)) user = caller?.Account ?? _owner.Account ?? "";
                if (string.IsNullOrEmpty(user))
                {
                    _log.LogWarning("PASS:SET 未带用户名且取不到调用方账户，拒绝");
                    return IpcProtocol.ErrInvalidFormat;
                }
                if (!_creds.Save(user, pass)) return IpcProtocol.Error;
                _log.LogInformation("登录密码已保存");
                return IpcProtocol.Ok;
            }

            case IpcProtocol.PassClear:
            {
                if (DenyIfNotOwner(caller, "PASS:CLEAR", out string deny)) return deny;
                _creds.Clear();
                return IpcProtocol.Ok;
            }

            default:
                return IpcProtocol.ErrUnknownCommand;
        }
    }

    /// <summary>
    /// AUTH:username:service —— 等待一次签名指纹匹配（30s 超时），用于未来的权限授权场景。
    /// 屏幕解锁走独立的 CP 管道，不经此路径。
    /// </summary>
    private async Task<string> HandleAuthAsync(string[] parts, CallerIdentity? caller, CancellationToken ct)
    {
        // 触摸只授权给 owner 的请求：否则同机另一个账号发 AUTH，机主的一次触摸就把授权给了他。
        if (DenyIfNotOwner(caller, "AUTH", out string deny)) return deny;
        if (!_ble.IsConnected) return IpcProtocol.ErrNotConnected;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnMatch(ushort _) => tcs.TrySetResult(true);
        _ble.SignedFingerprintMatched += OnMatch;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(30000);
            await tcs.Task.WaitAsync(cts.Token);
            return IpcProtocol.Ok;
        }
        catch (OperationCanceledException)
        {
            return IpcProtocol.Timeout;
        }
        finally
        {
            _ble.SignedFingerprintMatched -= OnMatch;
        }
    }
}
