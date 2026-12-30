using System.Numerics;
using System.Text;

namespace Meitou.Data.World;

/// <summary>
/// Flags describing which engine behaviors a <see cref="SubterraneanVolume"/> applies inside its bounds.
/// </summary>
[Flags]
public enum SubterraneanVolumeKind : byte
{
    /// <summary>No behavior.</summary>
    None = 0,

    /// <summary>Suppresses terrain rendering and ground-snap at cave mouths so players walk into an interior mesh.</summary>
    TerrainCutout = 1 << 0,

    /// <summary>Suppresses the global water plane (<c>Y = 100</c>) so deep subterranean floors stay dry and walkable.</summary>
    DryVolume = 1 << 1,

    /// <summary>Hints that the volume is underground so camera raycasts and exterior weather/sunlight stay outside.</summary>
    UndergroundVolume = 1 << 2,

    /// <summary>All subterranean behaviors combined.</summary>
    All = TerrainCutout | DryVolume | UndergroundVolume,
}

/// <summary>
/// An axis-aligned world-space volume registered by a code mod to support subterranean caves, vaults, and multi-level interiors
/// (<see cref="SubterraneanVolumeKind"/>). Immutable; bounds are normalized so <see cref="Min"/> &lt;= <see cref="Max"/> on every axis.
/// </summary>
public sealed class SubterraneanVolume
{
    /// <summary>
    /// The most UTF-8 bytes a volume id may take.
    /// </summary>
    public const int MaxIdBytes = GridPatch.MaxIdBytes;

    /// <summary>
    /// Creates a volume <paramref name="id"/> spanning <paramref name="min"/>..<paramref name="max"/> (world units, decimetres) with
    /// <paramref name="kind"/>.
    /// </summary>
    public SubterraneanVolume(string id, Vector3 min, Vector3 max, SubterraneanVolumeKind kind)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (Encoding.UTF8.GetByteCount(id) > MaxIdBytes)
            throw new ArgumentException($"id exceeds {MaxIdBytes} UTF-8 bytes", nameof(id));
        if (kind == SubterraneanVolumeKind.None)
            throw new ArgumentException("kind must specify at least one flag", nameof(kind));
        if (!IsFinite(min) || !IsFinite(max))
            throw new ArgumentException("bounds must be finite");

        Id = id;
        Min = Vector3.Min(min, max);
        Max = Vector3.Max(min, max);
        Kind = kind;
    }

    /// <summary>Unique volume id (mod-prefixed when queued via <c>ModTerrain</c>).</summary>
    public string Id { get; }

    /// <summary>Minimum world-space corner (decimetres).</summary>
    public Vector3 Min { get; }

    /// <summary>Maximum world-space corner (decimetres).</summary>
    public Vector3 Max { get; }

    /// <summary>Active engine behaviors inside this volume.</summary>
    public SubterraneanVolumeKind Kind { get; }

    /// <summary>Whether <paramref name="point"/> lies inside this 3D volume.</summary>
    public bool Contains(Vector3 point) =>
        point.X >= Min.X && point.X <= Max.X &&
        point.Y >= Min.Y && point.Y <= Max.Y &&
        point.Z >= Min.Z && point.Z <= Max.Z;

    /// <summary>Whether world (<paramref name="x"/>, <paramref name="z"/>) lies within this volume's horizontal footprint.</summary>
    public bool ContainsXZ(float x, float z) => x >= Min.X && x <= Max.X && z >= Min.Z && z <= Max.Z;

    /// <summary>Whether this volume's horizontal footprint overlaps the rectangle [<paramref name="minX"/>..<paramref name="maxX"/>] x [<paramref name="minZ"/>..<paramref name="maxZ"/>].</summary>
    public bool IntersectsXZ(float minX, float minZ, float maxX, float maxZ) =>
        Max.X >= minX && Min.X <= maxX && Max.Z >= minZ && Min.Z <= maxZ;

    /// <summary>Returns an identical volume under <paramref name="id"/>.</summary>
    public SubterraneanVolume WithId(string id) => new(id, Min, Max, Kind);

    /// <summary>Mixes this volume deterministically into an FNV-1a 64-bit hash.</summary>
    internal ulong MixInto(ulong hash)
    {
        foreach (byte b in Encoding.UTF8.GetBytes(Id)) hash = (hash ^ b) * 1099511628211UL;
        hash = Mix(hash, (byte)Kind);
        hash = Mix(hash, BitConverter.SingleToUInt32Bits(Min.X));
        hash = Mix(hash, BitConverter.SingleToUInt32Bits(Min.Y));
        hash = Mix(hash, BitConverter.SingleToUInt32Bits(Min.Z));
        hash = Mix(hash, BitConverter.SingleToUInt32Bits(Max.X));
        hash = Mix(hash, BitConverter.SingleToUInt32Bits(Max.Y));
        hash = Mix(hash, BitConverter.SingleToUInt32Bits(Max.Z));
        return hash;
    }

    static ulong Mix(ulong hash, uint value) => (hash ^ value) * 1099511628211UL;
    static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

/// <summary>
/// Immutable ordered collection of <see cref="SubterraneanVolume"/> entries in force in a world, hashed for deterministic sync and change detection.
/// </summary>
public sealed class SubterraneanVolumes
{
    /// <summary>An empty volume set.</summary>
    public static SubterraneanVolumes Empty { get; } = new([]);

    readonly SubterraneanVolume[] _all;

    SubterraneanVolumes(SubterraneanVolume[] all)
    {
        _all = all;
        ulong hash = 14695981039346656037UL;
        foreach (var v in all) hash = v.MixInto(hash);
        Hash = hash;
    }

    /// <summary>All volumes in force, oldest first.</summary>
    public IReadOnlyList<SubterraneanVolume> All => _all;

    /// <summary>Number of volumes in force.</summary>
    public int Count => _all.Length;

    /// <summary>Whether no volumes are in force.</summary>
    public bool IsEmpty => _all.Length == 0;

    /// <summary>Deterministic 64-bit hash of the volume list.</summary>
    public ulong Hash { get; }

    /// <summary>Finds a volume by exact <paramref name="id"/>, or null.</summary>
    public SubterraneanVolume? Find(string id)
    {
        foreach (var v in _all)
            if (v.Id == id) return v;
        return null;
    }

    /// <summary>Returns a new set with <paramref name="volume"/> replacing any existing entry with the same id, else appended.</summary>
    public SubterraneanVolumes With(SubterraneanVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        var next = new SubterraneanVolume[_all.Length + 1];
        int k = 0;
        foreach (var v in _all)
        {
            if (v.Id == volume.Id) continue;
            next[k++] = v;
        }
        next[k++] = volume;
        return new(k == next.Length ? next : next[..k]);
    }

    /// <summary>Returns a new set without <paramref name="id"/> (or <c>this</c> if absent).</summary>
    public SubterraneanVolumes Without(string id)
    {
        int idx = -1;
        for (int i = 0; i < _all.Length; i++)
        {
            if (_all[i].Id == id) { idx = i; break; }
        }
        if (idx < 0) return this;
        if (_all.Length == 1) return Empty;
        var next = new SubterraneanVolume[_all.Length - 1];
        Array.Copy(_all, 0, next, 0, idx);
        Array.Copy(_all, idx + 1, next, idx, _all.Length - idx - 1);
        return new(next);
    }

    /// <summary>Whether world (<paramref name="x"/>, <paramref name="z"/>) is covered by a <see cref="SubterraneanVolumeKind.TerrainCutout"/>.</summary>
    public bool IsCutout(float x, float z)
    {
        foreach (var v in _all)
            if ((v.Kind & SubterraneanVolumeKind.TerrainCutout) != 0 && v.ContainsXZ(x, z)) return true;
        return false;
    }

    /// <summary>Whether <paramref name="point"/> is inside a <see cref="SubterraneanVolumeKind.DryVolume"/>.</summary>
    public bool IsDry(Vector3 point)
    {
        foreach (var v in _all)
            if ((v.Kind & SubterraneanVolumeKind.DryVolume) != 0 && v.Contains(point)) return true;
        return false;
    }

    /// <summary>Whether <paramref name="point"/> is inside an <see cref="SubterraneanVolumeKind.UndergroundVolume"/>.</summary>
    public bool IsUnderground(Vector3 point)
    {
        foreach (var v in _all)
            if ((v.Kind & SubterraneanVolumeKind.UndergroundVolume) != 0 && v.Contains(point)) return true;
        return false;
    }

    /// <summary>
    /// When (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>) lies inside an <see cref="SubterraneanVolumeKind.UndergroundVolume"/>,
    /// outputs the lowest <see cref="SubterraneanVolume.Min"/> Y across matching volumes so the camera can descend below the overworld terrain.
    /// </summary>
    public bool TryGetUndergroundFloor(float x, float y, float z, out float floorY)
    {
        floorY = float.MaxValue;
        bool hit = false;
        foreach (var v in _all)
        {
            if ((v.Kind & SubterraneanVolumeKind.UndergroundVolume) == 0) continue;
            if (x < v.Min.X || x > v.Max.X || y < v.Min.Y || y > v.Max.Y || z < v.Min.Z || z > v.Max.Z) continue;
            if (v.Min.Y < floorY) floorY = v.Min.Y;
            hit = true;
        }
        return hit;
    }

    /// <summary>
    /// The zones whose terrain or water geometry changed between <paramref name="before"/> and this set (every zone touched by a volume that was
    /// added, removed, or had its bounds or kind changed, padded by <paramref name="margin"/> world units for tile borders).
    /// </summary>
    public HashSet<ZoneCoordinate> ChangedZones(SubterraneanVolumes before, float margin = 64f)
    {
        var zones = new HashSet<ZoneCoordinate>();
        if (ReferenceEquals(this, before) || (Count == before.Count && Hash == before.Hash)) return zones;

        foreach (var v in _all)
        {
            var prev = before.Find(v.Id);
            if (prev is null) AddZones(zones, v, margin);
            else if (prev.Min != v.Min || prev.Max != v.Max || prev.Kind != v.Kind)
            {
                AddZones(zones, prev, margin);
                AddZones(zones, v, margin);
            }
        }

        foreach (var prev in before._all)
        {
            if (Find(prev.Id) is null) AddZones(zones, prev, margin);
        }

        return zones;
    }

    static void AddZones(HashSet<ZoneCoordinate> zones, SubterraneanVolume v, float margin)
    {
        var z0 = WorldLayout.ZoneOf(v.Min.X - margin, v.Min.Z - margin);
        var z1 = WorldLayout.ZoneOf(v.Max.X + margin, v.Max.Z + margin);
        int x0 = Math.Clamp(Math.Min(z0.X, z1.X), 0, WorldLayout.ZoneCount - 1);
        int x1 = Math.Clamp(Math.Max(z0.X, z1.X), 0, WorldLayout.ZoneCount - 1);
        int y0 = Math.Clamp(Math.Min(z0.Y, z1.Y), 0, WorldLayout.ZoneCount - 1);
        int y1 = Math.Clamp(Math.Max(z0.Y, z1.Y), 0, WorldLayout.ZoneCount - 1);
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++) zones.Add(new ZoneCoordinate(x, y));
    }
}
