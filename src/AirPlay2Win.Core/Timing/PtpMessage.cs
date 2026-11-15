using System.Buffers.Binary;

namespace AirPlay2Win.Core.Timing;

public enum PtpMessageType : byte
{
    Sync = 0x0,
    DelayReq = 0x1,
    PDelayReq = 0x2,
    PDelayResp = 0x3,
    FollowUp = 0x8,
    DelayResp = 0x9,
    PDelayRespFollowUp = 0xA,
    Announce = 0xB,
    Signaling = 0xC,
    Management = 0xD,
}

/// <summary>
/// Message PTP v2 (IEEE 1588-2008), uniquement les champs utiles ici.
/// En-tête commun de 34 octets, puis le corps propre à chaque type.
/// </summary>
public sealed record PtpMessage(
    PtpMessageType Type,
    int Version,
    int Domain,
    bool TwoStep,
    long CorrectionNs,
    ulong ClockIdentity,
    ushort PortNumber,
    ushort SequenceId,
    sbyte LogMessageInterval,
    long? TimestampNs,         // originTimestamp (Sync) ou preciseOriginTimestamp (Follow_Up)
    PtpAnnounce? Announce)
{
    public const int HeaderLength = 34;

    public static PtpMessage? Parse(ReadOnlySpan<byte> b)
    {
        if (b.Length < HeaderLength) return null;
        var type = (PtpMessageType)(b[0] & 0x0F);
        var version = b[1] & 0x0F;
        if (version != 2) return null;
        var length = BinaryPrimitives.ReadUInt16BigEndian(b[2..]);
        if (length > b.Length || length < HeaderLength) return null;

        var correction = BinaryPrimitives.ReadInt64BigEndian(b[8..]) >> 16; // ns × 2^16 → ns
        long? ts = null;
        PtpAnnounce? announce = null;

        if (type is PtpMessageType.Sync or PtpMessageType.FollowUp or PtpMessageType.DelayReq or PtpMessageType.Announce)
        {
            if (length < HeaderLength + 10) return null;
            ts = ReadTimestamp(b[34..]);
        }
        if (type == PtpMessageType.Announce)
        {
            if (length < 64) return null;
            announce = new PtpAnnounce(
                Priority1: b[47],
                ClockClass: b[48],
                ClockAccuracy: b[49],
                Variance: BinaryPrimitives.ReadUInt16BigEndian(b[50..]),
                Priority2: b[52],
                GrandmasterIdentity: BinaryPrimitives.ReadUInt64BigEndian(b[53..]),
                StepsRemoved: BinaryPrimitives.ReadUInt16BigEndian(b[61..]),
                TimeSource: b[63]);
        }

        return new PtpMessage(type, version, b[4], (b[6] & 0x02) != 0, correction,
            BinaryPrimitives.ReadUInt64BigEndian(b[20..]),
            BinaryPrimitives.ReadUInt16BigEndian(b[28..]),
            BinaryPrimitives.ReadUInt16BigEndian(b[30..]),
            (sbyte)b[33], ts, announce);
    }

    /// <summary>Horodatage PTP : 48 bits de secondes + 32 bits de nanosecondes → ns.</summary>
    public static long ReadTimestamp(ReadOnlySpan<byte> b)
    {
        ulong seconds = ((ulong)BinaryPrimitives.ReadUInt16BigEndian(b) << 32) | BinaryPrimitives.ReadUInt32BigEndian(b[2..]);
        uint nanos = BinaryPrimitives.ReadUInt32BigEndian(b[6..]);
        return (long)(seconds * 1_000_000_000UL + nanos);
    }

    public static void WriteTimestamp(Span<byte> b, long ns)
    {
        var seconds = (ulong)ns / 1_000_000_000UL;
        BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)(seconds >> 32));
        BinaryPrimitives.WriteUInt32BigEndian(b[2..], (uint)seconds);
        BinaryPrimitives.WriteUInt32BigEndian(b[6..], (uint)((ulong)ns % 1_000_000_000UL));
    }
}

public sealed record PtpAnnounce(byte Priority1, byte ClockClass, byte ClockAccuracy, ushort Variance, byte Priority2,
    ulong GrandmasterIdentity, ushort StepsRemoved, byte TimeSource);
