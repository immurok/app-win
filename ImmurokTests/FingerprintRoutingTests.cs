using ImmurokCommon.Ble;
using Xunit;

namespace ImmurokTests;

public class FingerprintRoutingTests
{
    [Fact]
    public void MissingCapabilityReplyDoesNotSelectLegacyUnlink()
    {
        Assert.False(FingerprintRouting.IsLegacyStatusResponse([]));
        Assert.False(FingerprintRouting.IsLegacyStatusResponse([0xfd]));
        Assert.False(FingerprintRouting.IsLegacyStatusResponse([0, 1, 0, 1, 0, 1]));
        Assert.True(FingerprintRouting.IsLegacyStatusResponse([0xff]));
        Assert.True(FingerprintRouting.IsLegacyStatusResponse([0xf3]));
    }

    [Fact]
    public void ReadsRevisionAndDormantHostFromStatus()
    {
        var status = FingerprintRouting.ParseStatus([0, 0x34, 0x12, 3, 2, 0x25]);
        Assert.Equal(new RoutingStatus(0x1234, 3, 2, 5), status);
        Assert.Null(FingerprintRouting.ParseStatus([0xff]));
        Assert.Null(FingerprintRouting.ParseStatus([0, 0, 0, 4, 0, 0]));
    }

    [Fact]
    public void ReadsUtf8LabelsAndRejectsMalformedRows()
    {
        Assert.Equal(new FingerprintRoute(2, 1, "é"),
            FingerprintRouting.ParseRoute([0, 2, 0, 1, 2, 0xc3, 0xa9]));
        Assert.Null(FingerprintRouting.ParseRoute([0, 2, 0, 1, 1, 0xc3]));
        Assert.Null(FingerprintRouting.ParseRoute([0, 2, 0, 1, 2, 0x41]));
        Assert.Null(FingerprintRouting.ParseRoute([0, 2, 0, 3, 0]));
    }

    [Fact]
    public void EncodesOneTimeRestoreAndRevisionedRouteEdit()
    {
        Assert.Equal(new byte[] { 0x34, 0x12, 2, 2 },
            FingerprintRouting.EncodeChange(0x1234, RoutingAction.Restore, 2, []));
        Assert.Equal(new byte[] { 0x34, 0x12, 0, 4, 0 },
            FingerprintRouting.EncodeChange(0x1234, RoutingAction.Destination, 4, [0]));
        Assert.Null(FingerprintRouting.EncodeChange(1, RoutingAction.Destination, 5, [2]));
        Assert.Null(FingerprintRouting.EncodeChange(1, RoutingAction.Restore, 0, []));
        Assert.Equal(new byte[] { 0x34, 0x12, 5, 4 },
            FingerprintRouting.EncodeChange(0x1234, RoutingAction.DeleteFingerprint, 4, []));
        Assert.Null(FingerprintRouting.EncodeChange(1, RoutingAction.DeleteFingerprint, 5, []));
    }

    [Fact]
    public void LimitsNamesByUtf8Bytes()
    {
        Assert.NotNull(FingerprintRouting.EncodeName(new string('é', 12)));
        Assert.Null(FingerprintRouting.EncodeName(new string('é', 13)));
        Assert.Null(FingerprintRouting.EncodeName("line\nbreak"));
        Assert.Null(FingerprintRouting.EncodeName("line\u0085break"));
        Assert.Null(FingerprintRouting.EncodeChange(1, RoutingAction.Rename, 4, [0xc2, 0x85]));
        Assert.Equal(new FingerprintRoute(2, 1, "A"),
            FingerprintRouting.ParseRoute([0, 2, 0, 1, 3, 0x41, 0xc2, 0x85]));
        Assert.Equal(new byte[] { 1, 0, 1, 4 },
            FingerprintRouting.EncodeChange(1, RoutingAction.Rename, 4, []));
    }
}
