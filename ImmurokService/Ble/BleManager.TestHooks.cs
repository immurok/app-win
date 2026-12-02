#if IMMUROK_TEST_HOOKS
using Microsoft.Extensions.Logging;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace ImmurokService.Ble;

// 测试钩子：只编进 -p:TestHooks=true 的构建，正式包里没有（打包脚本拒绝带钩子的构建）。
public sealed partial class BleManager
{
    /// <summary>
    /// TEST:STALE_RESUME —— 把服务摆进「睡眠恢复时还握着一条失效会话，而系统没通知断开」的状态：
    ///
    /// <list type="number">
    /// <item>向设备写「取消通知订阅」。设备从此不再回包，本机的会话对象和事件处理都原样留着——
    ///   和链路在睡眠中断过又被 Windows 的 HID 拉回来（固件每次断连清订阅）之后一样：
    ///   系统报告已连接，服务以为订阅着，实际收不到任何东西。</item>
    /// <item>把「上次收到数据」和「上一拍巡检」的时间往回拨，让下一拍巡检判定为刚从睡眠恢复、
    ///   且醒来后没收到过数据。</item>
    /// </list>
    ///
    /// 预期日志：「检测到系统从睡眠/休眠恢复」→「系统报告链路仍在，探活确认会话」→ 约 4 s 后
    /// 「睡眠恢复后探活无回包，会话已失效…重建」→ 重新「已连接 immurok」。靠外部操作凑不出这个状态：
    /// 进程解冻后 Windows 通常会把积压的断开事件补发过来，走的是普通的断开路径。
    /// </summary>
    /// <returns>null = 已安排；否则是失败原因。</returns>
    public async Task<string?> TestStaleResumeAsync()
    {
        GattCharacteristic? rsp = _rspChar;
        if (!_connected || rsp is null) return "NOT_CONNECTED";

        GattCommunicationStatus st = await Bounded(rsp.WriteClientCharacteristicConfigurationDescriptorAsync(
            GattClientCharacteristicConfigurationDescriptorValue.None)).ConfigureAwait(false);
        if (st != GattCommunicationStatus.Success) return $"CCCD_WRITE_{st}";

        Volatile.Write(ref _lastRxTick, Environment.TickCount64 - 5 * 60_000);
        _lastTickUtc = DateTime.UtcNow - TimeSpan.FromMinutes(5);
        _log.LogWarning("[测试钩子] 已取消通知订阅并把巡检时间回拨 5 分钟：下一拍按「睡眠恢复 + 会话失效」处理");
        ArmReconnect(1);
        return null;
    }
}
#endif
