namespace ImmurokCommon.Ble;

/// <summary>
/// KEY_COUNT 的应答：某类密钥的条目数 + 固件维护的 4 字节校验和。响应 <c>[OK][count][checksum:4B LE]</c>。
/// 校验和随该类条目的增删改变化，主机拿它判断本地缓存还能不能用，免得每次重连都逐条重读
/// （每条命令设备亮一次黄灯，在 latency 20 的链路上一个来回约 1.3 s，三把钥匙要闪十来秒）。
/// 与 macOS <c>SSHKeyCache.sync</c> 同一套判定。
/// </summary>
public readonly record struct KeyDigest(int Count, uint Checksum)
{
    /// <summary>
    /// 解析 KEY_COUNT 应答。读不出来返回 null（调用方按「这次没读到」处理，不要当成 0 条）。
    /// 应答里不带命令码，迟到的别的应答可能被配过来：数量超过该类容量的一定是错位应答。
    /// 老固件只回 2 字节，校验和记 0（永远不算命中，照旧整批读）。
    /// </summary>
    public static KeyDigest? Parse(ReadOnlySpan<byte> rsp, int maxEntries)
    {
        if (rsp.Length < 2 || rsp[0] != (byte)ImmurokStatus.Ok) return null;
        int count = rsp[1];
        if (count > maxEntries) return null;
        uint checksum = rsp.Length >= 6
            ? (uint)(rsp[2] | rsp[3] << 8 | rsp[4] << 16 | rsp[5] << 24)
            : 0;
        return new KeyDigest(count, checksum);
    }

    /// <summary>
    /// 设备现在报的摘要（this）和缓存里记的一致、缓存可以直接用：两边都是空的；
    /// 或数量相同且校验和非零并相等。校验和为 0（老固件 / 没记过）不算命中。
    /// </summary>
    public bool Matches(KeyDigest cached)
        => (Count == 0 && cached.Count == 0)
           || (Count > 0 && Checksum != 0 && Count == cached.Count && Checksum == cached.Checksum);
}
