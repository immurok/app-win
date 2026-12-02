using ImmurokCommon.Diagnostics;
using Xunit;

namespace ImmurokTests;

/// <summary>导出调试信息时的日志清洗：秘密、个人信息、蓝牙地址不能出现在导出的包里。</summary>
public class LogSanitizerTests
{
    private static LogSanitizer New() => new(new[]
    {
        ("alice", "<user>"), ("Alice Example", "<user>"), ("DESKTOP-AB12CD", "<computer>"), ("CONTOSO", "<domain>"),
    });

    [Fact]
    public void Key_write_payload_is_collapsed()
    {
        // 旧版本服务写下的整帧转储：KEY_WRITE 的载荷是 API key 原文
        string line = "    TX cmd=0x62 [623E0200FF00736B2D6C6976652D414243444546]";
        Assert.Equal("    TX cmd=0x62 [62.. len=20]", New().Line(line));
    }

    [Fact]
    public void Response_after_secret_command_is_collapsed_but_status_bytes_stay()
    {
        var s = New();
        s.Line("    TX cmd=0x61 [6103020000]");
        Assert.Equal("    RX [00.. len=8]", s.Line("    RX [00A000736B2D6C69]"));
        Assert.Equal("    RX [11]", s.Line("    RX [11]"));
    }

    [Fact]
    public void Response_after_plain_command_is_kept()
    {
        var s = New();
        s.Line("    TX cmd=0x61 [6103020000]");
        s.Line("    RX [00A000736B2D6C69]");
        Assert.Equal("    TX cmd=0x01 [0100]", s.Line("    TX cmd=0x01 [0100]"));
        Assert.Equal("    RX [0001550109010203]", s.Line("    RX [0001550109010203]"));
    }

    [Fact]
    public void Long_frame_is_collapsed_regardless_of_context()
    {
        string hex = string.Concat(Enumerable.Repeat("AB", 34));
        Assert.Equal("    收到未识别的设备通知（无在途命令）: [AB.. len=34]",
            New().Line($"    收到未识别的设备通知（无在途命令）: [{hex}]"));
    }

    [Fact]
    public void Already_redacted_frame_is_left_alone()
    {
        string line = "    TX cmd=0x62 [62.. len=20]";
        Assert.Equal(line, New().Line(line));
    }

    [Fact]
    public void Agent_command_string_is_dropped()
    {
        string line = "    imk agent 授权请求：curl -H \"Authorization: Bearer sk-live-abc\" https://example.com";
        Assert.Equal("    imk agent 授权请求： <redacted>", New().Line(line));
    }

    [Fact]
    public void Bluetooth_addresses_in_device_id_are_masked()
    {
        string line = "    找到 immurok 设备: immurok IK-1 (BluetoothLE#BluetoothLE6c:2f:80:1d:4a:9f-e4:b0:63:7c:cf:1b)";
        string got = New().Line(line);
        Assert.Equal("    找到 immurok 设备: immurok IK-1 (BluetoothLE#BluetoothLEXX:XX:XX:XX:XX:9f-XX:XX:XX:XX:XX:1b)", got);
    }

    [Fact]
    public void Timestamps_are_not_mistaken_for_addresses()
    {
        string line = "2026-12-02 10:08:49.590 [INF] ImmurokService.Worker";
        Assert.Equal(line, New().Line(line));
    }

    [Fact]
    public void Sid_keeps_only_the_rid()
    {
        Assert.Equal(@"    写设备认领失败: C:\ProgramData\immurok\users\S-1-<sid>-1001\device",
            New().Line(@"    写设备认领失败: C:\ProgramData\immurok\users\S-1-5-21-1111111111-2222222222-3333333333-1001\device"));
    }

    [Fact]
    public void User_names_paths_and_emails_are_replaced()
    {
        var s = New();
        Assert.Equal(@"   at Foo() in C:\Users\<user>\src\App.cs:line 3", s.Line(@"   at Foo() in C:\Users\bob\src\App.cs:line 3"));
        Assert.Equal(@"    调用方签名校验未通过: C:\Users\<user>\Downloads\x.exe", s.Line(@"    调用方签名校验未通过: C:\Users\Alice\Downloads\x.exe"));
        Assert.Equal("    owner <domain>\\<user> on <computer>", s.Line(@"    owner CONTOSO\alice on desktop-ab12cd"));
        Assert.Equal("    login <email>", s.Line("    login alice.example@contoso.com"));
        Assert.Equal("    name <user>", s.Line("    name Alice Example"));
    }

    [Fact]
    public void User_name_inside_another_word_is_not_replaced()
    {
        var s = new LogSanitizer(new[] { ("ann", "<user>") });
        Assert.Equal("    channel scanner", s.Line("    channel scanner"));
    }

    [Fact]
    public void Generic_or_short_names_are_ignored()
    {
        var s = new LogSanitizer(new[] { ("admin", "<user>"), ("ab", "<user>") });
        Assert.Equal("    admin tab", s.Line("    admin tab"));
    }
}
