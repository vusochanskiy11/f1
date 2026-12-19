using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace F1Game.Core.Protocol;

[Flags]
public enum InputFlags : byte
{
    None = 0,
    Drs = 1 << 0,
    Boost = 1 << 1,
    ResetCar = 1 << 2,
    HornPing = 1 << 3
}

[Flags]
public enum CarFlags : ushort
{
    None = 0,
    IsBot = 1 << 0,
    /// <summary>Human disconnected or not loaded yet; a bot is holding the car.</summary>
    AiStandIn = 1 << 1,
    /// <summary>Passes through other cars: start, reset or heavy lag.</summary>
    Ghost = 1 << 2,
    InPitLane = 1 << 3,
    Finished = 1 << 4,
    Dnf = 1 << 5,
    OffTrack = 1 << 6,
    DrsActive = 1 << 7
}

public enum SnapshotKind : byte { Full = 0, Delta = 1 }

public enum RacePhase : byte { Lobby = 0, Loading = 1, Countdown = 2, Racing = 3, Finished = 4 }

/// <summary>Quantized controls a client sends every second physics tick. 14 bytes on the wire.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public readonly record struct ClientInputDto(
    uint InputSeq,
    uint LastServerTick,
    sbyte Steer,
    byte Throttle,
    byte Brake,
    InputFlags Flags,
    ushort ClientTimeMs)
{
    public const int Size = 14;

    public void Write(Span<byte> b)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(b, InputSeq);
        BinaryPrimitives.WriteUInt32LittleEndian(b[4..], LastServerTick);
        b[8] = (byte)Steer;
        b[9] = Throttle;
        b[10] = Brake;
        b[11] = (byte)Flags;
        BinaryPrimitives.WriteUInt16LittleEndian(b[12..], ClientTimeMs);
    }

    public static bool TryRead(ReadOnlySpan<byte> b, out ClientInputDto input)
    {
        input = default;
        if (b.Length != Size) return false;
        input = new(BinaryPrimitives.ReadUInt32LittleEndian(b), BinaryPrimitives.ReadUInt32LittleEndian(b[4..]),
            (sbyte)b[8], b[9], b[10], (InputFlags)b[11], BinaryPrimitives.ReadUInt16LittleEndian(b[12..]));
        return true;
    }
}

/// <summary>One car in a snapshot. 30 bytes on the wire.</summary>
/// <param name="LatVelCmS">Sideways slide in cm/s, so a client can replay its own car exactly.</param>
public readonly record struct CarStateDto(
    byte SlotIndex,
    uint AckInputSeq,
    int PosXCm,
    int PosZCm,
    short YawCentideg,
    short SpeedDmPerSec,
    short LateralOffsetCm,
    float SplineProgress,
    byte Lap,
    byte Sector,
    byte Rank,
    CarFlags Flags,
    short LatVelCmS)
{
    public const int Size = 30;

    public void Write(Span<byte> b)
    {
        b[0] = SlotIndex;
        BinaryPrimitives.WriteUInt32LittleEndian(b[1..], AckInputSeq);
        BinaryPrimitives.WriteInt32LittleEndian(b[5..], PosXCm);
        BinaryPrimitives.WriteInt32LittleEndian(b[9..], PosZCm);
        BinaryPrimitives.WriteInt16LittleEndian(b[13..], YawCentideg);
        BinaryPrimitives.WriteInt16LittleEndian(b[15..], SpeedDmPerSec);
        BinaryPrimitives.WriteInt16LittleEndian(b[17..], LateralOffsetCm);
        BinaryPrimitives.WriteSingleLittleEndian(b[19..], SplineProgress);
        b[23] = Lap;
        b[24] = Sector;
        b[25] = Rank;
        BinaryPrimitives.WriteUInt16LittleEndian(b[26..], (ushort)Flags);
        BinaryPrimitives.WriteInt16LittleEndian(b[28..], LatVelCmS);
    }

    public static CarStateDto Read(ReadOnlySpan<byte> b) => new(
        b[0], BinaryPrimitives.ReadUInt32LittleEndian(b[1..]), BinaryPrimitives.ReadInt32LittleEndian(b[5..]),
        BinaryPrimitives.ReadInt32LittleEndian(b[9..]), BinaryPrimitives.ReadInt16LittleEndian(b[13..]),
        BinaryPrimitives.ReadInt16LittleEndian(b[15..]), BinaryPrimitives.ReadInt16LittleEndian(b[17..]),
        BinaryPrimitives.ReadSingleLittleEndian(b[19..]), b[23], b[24], b[25],
        (CarFlags)BinaryPrimitives.ReadUInt16LittleEndian(b[26..]), BinaryPrimitives.ReadInt16LittleEndian(b[28..]));
}

/// <summary>
/// Server snapshot of every car. The race id is not repeated each tick: a 16-bit generation
/// (bumped on every rematch) lets clients drop snapshots of an earlier race.
/// </summary>
public sealed record RaceSnapshotDto(
    ushort Generation,
    uint ServerTick,
    long ServerUnixMs,
    SnapshotKind Kind,
    RacePhase Phase,
    byte ActiveCarCount,
    byte LeaderLap,
    uint DirtyMask,
    CarStateDto[] Cars)
{
    public const int HeaderSize = 23;

    /// <summary>Writes the header and the cars named in <see cref="DirtyMask"/>; returns bytes used.</summary>
    public int Write(Span<byte> b)
    {
        b[0] = (byte)Kind;
        BinaryPrimitives.WriteUInt16LittleEndian(b[1..], Generation);
        BinaryPrimitives.WriteUInt32LittleEndian(b[3..], ServerTick);
        BinaryPrimitives.WriteInt64LittleEndian(b[7..], ServerUnixMs);
        b[15] = (byte)Phase;
        b[16] = ActiveCarCount;
        b[17] = LeaderLap;
        BinaryPrimitives.WriteUInt32LittleEndian(b[18..], DirtyMask);
        b[22] = 0;
        var at = HeaderSize;
        foreach (var car in Cars)
        {
            if ((DirtyMask & (1u << car.SlotIndex)) == 0) continue;
            car.Write(b[at..]);
            at += CarStateDto.Size;
        }
        return at;
    }

    public static RaceSnapshotDto Read(ReadOnlySpan<byte> b)
    {
        var mask = BinaryPrimitives.ReadUInt32LittleEndian(b[18..]);
        var cars = new List<CarStateDto>();
        for (var at = HeaderSize; at + CarStateDto.Size <= b.Length; at += CarStateDto.Size)
            cars.Add(CarStateDto.Read(b[at..]));
        return new(BinaryPrimitives.ReadUInt16LittleEndian(b[1..]), BinaryPrimitives.ReadUInt32LittleEndian(b[3..]),
            BinaryPrimitives.ReadInt64LittleEndian(b[7..]), (SnapshotKind)b[0], (RacePhase)b[15], b[16], b[17], mask, [.. cars]);
    }

    public static int MaxSize => HeaderSize + 20 * CarStateDto.Size;
}

public static class Quantization
{
    public static sbyte ToSteer(double value) => (sbyte)Math.Clamp(Math.Round(value * 127), -127, 127);
    public static double FromSteer(sbyte value) => value / 127.0;
    public static byte ToUnitByte(double value) => (byte)Math.Clamp(Math.Round(value * 255), 0, 255);
    public static double FromUnitByte(byte value) => value / 255.0;

    public static short ToYawCentideg(double radians)
    {
        var deg = radians * (180 / Math.PI);
        deg = ((deg + 180) % 360 + 360) % 360 - 180;
        return (short)Math.Clamp(Math.Round(deg * 100), -18000, 18000);
    }

    public static double FromYawCentideg(short yaw) => yaw / 100.0 * (Math.PI / 180);
    public static int ToCm(double metres) => (int)Math.Round(metres * 100);
    public static short ToShortCm(double metres) => (short)Math.Clamp(Math.Round(metres * 100), short.MinValue, short.MaxValue);
    public static short ToDm(double metres) => (short)Math.Clamp(Math.Round(metres * 10), short.MinValue, short.MaxValue);
}
