using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Meitou.Data.World;

namespace Meitou.Data.Save;

/// <summary>
/// Binary save persistence for <see cref="SubterraneanVolumes"/>, stored in <see cref="SaveFolder.SubterraneanVolumesName"/> beside the save's
/// original files. Little-endian: magic <c>MSBV</c>, format (int32, 1), count (int32), then per volume: id UTF-8 length + bytes, kind (byte),
/// Min (3x float32), Max (3x float32). Missing file reads as empty; corrupt or unknown format reads as null.
/// </summary>
public static class SaveSubterraneanVolumes
{
    static ReadOnlySpan<byte> Magic => "MSBV"u8;
    const int Format = 1;

    /// <summary>Maximum volumes a save file may hold.</summary>
    public const int MaxVolumes = 512;

    /// <summary>Serializes <paramref name="volumes"/>; returns null when empty so saves without volumes write no extra file.</summary>
    public static byte[]? Write(SubterraneanVolumes volumes)
    {
        if (volumes.IsEmpty) return null;

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(Format);
        writer.Write(volumes.Count);
        foreach (var v in volumes.All)
        {
            SavePatchParts.WriteText(writer, v.Id);
            writer.Write((byte)v.Kind);
            writer.Write(v.Min.X);
            writer.Write(v.Min.Y);
            writer.Write(v.Min.Z);
            writer.Write(v.Max.X);
            writer.Write(v.Max.Y);
            writer.Write(v.Max.Z);
        }

        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>Reads volumes from <paramref name="file"/>: empty when null, null when unreadable.</summary>
    public static SubterraneanVolumes? Read(byte[]? file)
    {
        if (file is null) return SubterraneanVolumes.Empty;
        try
        {
            return ReadFile(file);
        }
        catch (Exception e) when (e is EndOfStreamException or ArgumentException or InvalidDataException or DecoderFallbackException)
        {
            return null;
        }
    }

    static SubterraneanVolumes ReadFile(byte[] file)
    {
        if (file.Length < 12 || !file.AsSpan(0, 4).SequenceEqual(Magic))
            throw new InvalidDataException("not a subterranean volume file");
        if (BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(4)) != Format)
            throw new InvalidDataException("unsupported subterranean volume format");

        int count = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(8));
        if ((uint)count > MaxVolumes)
            throw new InvalidDataException("subterranean volume count out of range");

        using var stream = new MemoryStream(file, 12, file.Length - 12, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        var volumes = SubterraneanVolumes.Empty;
        for (int i = 0; i < count; i++)
        {
            string id = SavePatchParts.ReadText(reader, SubterraneanVolume.MaxIdBytes);
            var kind = (SubterraneanVolumeKind)reader.ReadByte();
            var min = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var max = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            volumes = volumes.With(new SubterraneanVolume(id, min, max, kind));
        }

        return volumes;
    }
}
