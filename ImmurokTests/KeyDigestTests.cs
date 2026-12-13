using ImmurokCommon.Ble;
using Xunit;

namespace ImmurokTests;

/// <summary>
/// KEY_COUNT 应答的解析和「缓存还能不能用」的判定。重连后 SSH 身份缓存靠它决定要不要整批重读
/// （重读时设备每条命令亮一次黄灯，用户报告重连后黄灯自己闪十来秒）。
/// </summary>
public class KeyDigestTests
{
    [Fact]
    public void Parses_count_and_little_endian_checksum()
    {
        KeyDigest? d = KeyDigest.Parse(new byte[] { 0x00, 3, 0x78, 0x56, 0x34, 0x12 }, maxEntries: 32);
        Assert.Equal(new KeyDigest(3, 0x12345678u), d);
    }

    [Fact]
    public void Old_firmware_without_checksum_parses_with_zero()
        => Assert.Equal(new KeyDigest(2, 0), KeyDigest.Parse(new byte[] { 0x00, 2 }, 32));

    [Theory]
    [InlineData(new byte[] { })]                              // 空
    [InlineData(new byte[] { 0x00 })]                         // 太短
    [InlineData(new byte[] { 0x06, 3, 1, 2, 3, 4 })]          // 状态不是 OK
    [InlineData(new byte[] { 0x00, 0xD4, 0x0E, 0, 0, 0 })]    // 迟到的电量应答被配过来：212 条，超过容量
    public void Unusable_responses_are_null_not_zero_keys(byte[] rsp)
        => Assert.Null(KeyDigest.Parse(rsp, 32));

    [Fact]
    public void Same_count_and_checksum_is_a_hit()
        => Assert.True(new KeyDigest(3, 0xAABBCCDD).Matches(new KeyDigest(3, 0xAABBCCDD)));

    [Fact]
    public void Both_empty_is_a_hit_even_without_checksum()
        => Assert.True(new KeyDigest(0, 0).Matches(default));

    [Theory]
    [InlineData(3, 0xAABBCCDDu, 3, 0x11111111u)]   // 换了一把钥匙：数量一样，校验和变了
    [InlineData(3, 0xAABBCCDDu, 2, 0xAABBCCDDu)]   // 数量变了
    [InlineData(3, 0u, 3, 0u)]                     // 老固件没有校验和：永远整批读
    [InlineData(3, 0xAABBCCDDu, 0, 0u)]            // 缓存刚被作废
    [InlineData(0, 0u, 3, 0xAABBCCDDu)]            // 设备清空了，缓存里还有
    public void Anything_else_is_a_miss(int count, uint checksum, int cachedCount, uint cachedChecksum)
        => Assert.False(new KeyDigest(count, checksum).Matches(new KeyDigest(cachedCount, cachedChecksum)));
}
