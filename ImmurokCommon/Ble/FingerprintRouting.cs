using System.Buffers.Binary;
using System.Linq;
using System.Text;

namespace ImmurokCommon.Ble;

public enum RoutingAction : byte { Destination, Rename, Restore, AddHost, Unlink, DeleteFingerprint }

public readonly record struct RoutingStatus(ushort Revision, byte Hosts, byte Dormant, byte Fingers);
public readonly record struct FingerprintRoute(ushort Revision, byte Destination, string Name);

public static class FingerprintRouting
{
    public const byte StatusIndex = 0xff;
    public const byte SlotCount = 5;
    public const int MaxNameBytes = 24;
    public const byte UnlinkCommitted = 1;
    public const byte DeleteCommitted = 2;
    public const byte DeleteFailed = 3;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool IsLegacyStatusResponse(ReadOnlySpan<byte> data) =>
        data is [(byte)ImmurokStatus.ErrUnknown] or [(byte)ImmurokStatus.ErrInvalidParam]
            or [(byte)ImmurokStatus.ErrNoFpEnrolled];

    public static RoutingStatus? ParseStatus(ReadOnlySpan<byte> data)
    {
        if (data.Length != 6 || data[0] != 0 || (data[3] | data[4]) > 3)
            return null;
        return new RoutingStatus(BinaryPrimitives.ReadUInt16LittleEndian(data[1..]),
            data[3], data[4], (byte)(data[5] & 31));
    }

    public static FingerprintRoute? ParseRoute(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5 || data[0] != 0 || data[3] > 2 ||
            data[4] > MaxNameBytes || data.Length != 5 + data[4])
            return null;
        try
        {
            string name = StrictUtf8.GetString(data[5..]);
            return new FingerprintRoute(BinaryPrimitives.ReadUInt16LittleEndian(data[1..]),
                data[3], new string(name.Where(character => !char.IsControl(character)).ToArray()));
        }
        catch (DecoderFallbackException) { return null; }
    }

    public static byte[]? EncodeName(string name)
    {
        try
        {
            byte[] utf8 = StrictUtf8.GetBytes(name);
            return utf8.Length <= MaxNameBytes && !name.Any(char.IsControl) ? utf8 : null;
        }
        catch (EncoderFallbackException) { return null; }
    }

    public static byte[]? EncodeChange(ushort revision, RoutingAction action, byte index, ReadOnlySpan<byte> value)
    {
        bool valid = action switch
        {
            RoutingAction.Destination => index < SlotCount && value.Length == 1 && value[0] <= 2,
            RoutingAction.Rename => index < SlotCount && IsValidName(value),
            RoutingAction.DeleteFingerprint => index < SlotCount && value.IsEmpty,
            RoutingAction.Restore or RoutingAction.AddHost or RoutingAction.Unlink =>
                index is 1 or 2 && value.IsEmpty,
            _ => false,
        };
        if (!valid) return null;
        byte[] data = new byte[4 + value.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(data, revision);
        data[2] = (byte)action;
        data[3] = index;
        value.CopyTo(data.AsSpan(4));
        return data;
    }

    private static bool IsValidName(ReadOnlySpan<byte> data)
    {
        if (data.Length > MaxNameBytes) return false;
        try { return !StrictUtf8.GetString(data).Any(char.IsControl); }
        catch (DecoderFallbackException) { return false; }
    }
}
