using System.Numerics;

namespace Meitou.Data.World;

/// <summary>
/// A rectangular per-texel water surface elevation patch (16-bit normalised heights over <see cref="BaseHeight"/>) with optional
/// 2D horizontal flow velocity. Sample value 0 means "no water override here" (falls back to sea level).
/// </summary>
public sealed class WaterLevelPatch
{
    readonly ushort[] _levels;
    readonly Vector2[]? _flow;

    /// <summary>
    /// Creates a water-level patch covering [<paramref name="minX"/>, <paramref name="maxX"/>] x [<paramref name="minZ"/>, <paramref name="maxZ"/>]
    /// in world units with a <paramref name="width"/> x <paramref name="height"/> grid of 16-bit elevation samples.
    /// </summary>
    public WaterLevelPatch(string id, float minX, float minZ, float maxX, float maxZ, int width, int height,
        float baseHeight, float heightSpan, ReadOnlySpan<ushort> levels, ReadOnlySpan<Vector2> flow = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (width < 2 || height < 2) throw new ArgumentOutOfRangeException(nameof(width), "Patch dimensions must be at least 2x2.");
        if (maxX <= minX || maxZ <= minZ) throw new ArgumentOutOfRangeException(nameof(maxX), "Patch bounds must have positive area.");
        if (heightSpan <= 0 || !float.IsFinite(heightSpan) || !float.IsFinite(baseHeight))
            throw new ArgumentOutOfRangeException(nameof(heightSpan), "Height span must be finite and positive.");
        int count = width * height;
        if (levels.Length != count)
            throw new ArgumentException($"Expected {count} elevation samples for {width}x{height} patch, got {levels.Length}.", nameof(levels));
        if (!flow.IsEmpty && flow.Length != count)
            throw new ArgumentException($"Expected {count} flow samples for {width}x{height} patch, got {flow.Length}.", nameof(flow));

        Id = id;
        MinX = minX;
        MinZ = minZ;
        MaxX = maxX;
        MaxZ = maxZ;
        Width = width;
        Height = height;
        BaseHeight = baseHeight;
        HeightSpan = heightSpan;
        _levels = levels.ToArray();
        _flow = flow.IsEmpty ? null : flow.ToArray();
        Hash = ComputeHash();
    }

    /// <summary>
    /// Unique identifier for this patch.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// World-space bounds (world units; 10 units = 1 metre).
    /// </summary>
    public float MinX { get; }
    /// <summary>See <see cref="MinX"/>.</summary>
    public float MinZ { get; }
    /// <summary>See <see cref="MinX"/>.</summary>
    public float MaxX { get; }
    /// <summary>See <see cref="MinX"/>.</summary>
    public float MaxZ { get; }

    /// <summary>Grid width in samples.</summary>
    public int Width { get; }
    /// <summary>Grid height in samples.</summary>
    public int Height { get; }

    /// <summary>Elevation (world units) corresponding to raw sample 1..65535 base offset.</summary>
    public float BaseHeight { get; }
    /// <summary>Elevation range (world units) spanning 0..65535.</summary>
    public float HeightSpan { get; }

    /// <summary>Content hash for change detection.</summary>
    public ulong Hash { get; }

    /// <summary>Whether this patch carries horizontal flow vectors.</summary>
    public bool HasFlow => _flow is not null;

    /// <summary>Raw 16-bit elevation samples (row-major, Z outermost).</summary>
    public ReadOnlySpan<ushort> Levels => _levels;

    /// <summary>
    /// Returns the interpolated water surface elevation (world units) at (<paramref name="worldX"/>, <paramref name="worldZ"/>),
    /// or null if outside the patch or over dry (0) samples.
    /// </summary>
    public float? SampleLevel(float worldX, float worldZ)
    {
        if (worldX < MinX || worldX > MaxX || worldZ < MinZ || worldZ > MaxZ) return null;

        float u = (worldX - MinX) / (MaxX - MinX) * (Width - 1);
        float v = (worldZ - MinZ) / (MaxZ - MinZ) * (Height - 1);
        int x0 = Math.Clamp((int)u, 0, Width - 2);
        int z0 = Math.Clamp((int)v, 0, Height - 2);
        float fx = Math.Clamp(u - x0, 0f, 1f);
        float fz = Math.Clamp(v - z0, 0f, 1f);

        int i00 = z0 * Width + x0;
        ushort s00 = _levels[i00], s10 = _levels[i00 + 1], s01 = _levels[i00 + Width], s11 = _levels[i00 + Width + 1];
        if ((s00 | s10 | s01 | s11) == 0) return null;

        // Weighted average over non-zero (wet) corners so river banks do not dip toward 0.
        float w00 = s00 > 0 ? (1f - fx) * (1f - fz) : 0f;
        float w10 = s10 > 0 ? fx * (1f - fz) : 0f;
        float w01 = s01 > 0 ? (1f - fx) * fz : 0f;
        float w11 = s11 > 0 ? fx * fz : 0f;
        float wSum = w00 + w10 + w01 + w11;
        if (wSum <= 0.25f) return null;

        float norm = (w00 * s00 + w10 * s10 + w01 * s01 + w11 * s11) / (wSum * 65535f);
        return BaseHeight + norm * HeightSpan;
    }

    /// <summary>
    /// Returns the bilinearly interpolated horizontal flow velocity (world units/s) at (<paramref name="worldX"/>, <paramref name="worldZ"/>),
    /// or <see cref="Vector2.Zero"/> outside the patch or when the patch carries no flow.
    /// </summary>
    public Vector2 SampleFlow(float worldX, float worldZ)
    {
        if (_flow is null || worldX < MinX || worldX > MaxX || worldZ < MinZ || worldZ > MaxZ) return Vector2.Zero;

        float u = (worldX - MinX) / (MaxX - MinX) * (Width - 1);
        float v = (worldZ - MinZ) / (MaxZ - MinZ) * (Height - 1);
        int x0 = Math.Clamp((int)u, 0, Width - 2);
        int z0 = Math.Clamp((int)v, 0, Height - 2);
        float fx = Math.Clamp(u - x0, 0f, 1f);
        float fz = Math.Clamp(v - z0, 0f, 1f);

        int i00 = z0 * Width + x0;
        var a = Vector2.Lerp(_flow[i00], _flow[i00 + 1], fx);
        var b = Vector2.Lerp(_flow[i00 + Width], _flow[i00 + Width + 1], fx);
        return Vector2.Lerp(a, b, fz);
    }

    ulong ComputeHash()
    {
        ulong h = 14695981039346656037ul;
        void Mix(ulong v) { h ^= v; h *= 1099511628211ul; }
        Mix((ulong)Width);
        Mix((ulong)Height);
        Mix((ulong)BitConverter.SingleToUInt32Bits(MinX));
        Mix((ulong)BitConverter.SingleToUInt32Bits(MinZ));
        Mix((ulong)BitConverter.SingleToUInt32Bits(MaxX));
        Mix((ulong)BitConverter.SingleToUInt32Bits(MaxZ));
        Mix((ulong)BitConverter.SingleToUInt32Bits(BaseHeight));
        Mix((ulong)BitConverter.SingleToUInt32Bits(HeightSpan));
        int step = Math.Max(1, _levels.Length / 4096);
        for (int i = 0; i < _levels.Length; i += step) Mix(_levels[i]);
        return h;
    }
}

/// <summary>
/// An immutable set of <see cref="WaterLevelPatch"/>es in force (<see cref="WaterLevelLayer"/>).
/// </summary>
public sealed class WaterLevelPatches
{
    /// <summary>
    /// No water-level overrides (flat sea only).
    /// </summary>
    public static WaterLevelPatches Empty { get; } = new([]);

    readonly WaterLevelPatch[] _patches;

    /// <summary>
    /// Creates an immutable patch set.
    /// </summary>
    public WaterLevelPatches(IReadOnlyList<WaterLevelPatch> patches)
    {
        ArgumentNullException.ThrowIfNull(patches);
        _patches = [.. patches];
        ulong h = 14695981039346656037ul;
        foreach (var p in _patches) { h ^= p.Hash; h *= 1099511628211ul; }
        Hash = h;
    }

    /// <summary>Number of patches in the set.</summary>
    public int Count => _patches.Length;

    /// <summary>Whether the set is empty (vanilla flat sea).</summary>
    public bool IsEmpty => _patches.Length == 0;

    /// <summary>Combined content hash.</summary>
    public ulong Hash { get; }

    /// <summary>The patches in order.</summary>
    public IReadOnlyList<WaterLevelPatch> All => _patches;

    /// <summary>
    /// Highest water surface elevation at (<paramref name="worldX"/>, <paramref name="worldZ"/>): the maximum of
    /// <paramref name="seaLevel"/> and every overlapping patch.
    /// </summary>
    public float LevelAt(float seaLevel, float worldX, float worldZ)
    {
        float best = seaLevel;
        for (int i = 0; i < _patches.Length; i++)
        {
            if (_patches[i].SampleLevel(worldX, worldZ) is { } h && h > best) best = h;
        }

        return best;
    }

    /// <summary>
    /// Horizontal flow velocity from the highest overlapping patch at (<paramref name="worldX"/>, <paramref name="worldZ"/>).
    /// </summary>
    public Vector2 FlowAt(float worldX, float worldZ)
    {
        float best = float.NegativeInfinity;
        var flow = Vector2.Zero;
        for (int i = 0; i < _patches.Length; i++)
        {
            var p = _patches[i];
            if (p.SampleLevel(worldX, worldZ) is { } h && h > best)
            {
                best = h;
                flow = p.SampleFlow(worldX, worldZ);
            }
        }

        return flow;
    }
}

/// <summary>
/// The active sea level and per-texel water-level patches in force (modeled on <see cref="TerrainEditLayer"/>): simulation,
/// walkability, audio, and rendering read <see cref="Shared"/> so raised seas, sloped rivers, valley floods, and dam reservoirs
/// work natively without IL patching. Vanilla games leave <see cref="SeaLevel"/> at <see cref="WorldWater.Height"/> and
/// <see cref="Current"/> empty, hitting a single-branch fast path.
/// </summary>
public sealed class WaterLevelLayer
{
    /// <summary>
    /// The water-level layer of the game in play.
    /// </summary>
    public static WaterLevelLayer Shared { get; } = new();

    volatile WaterLevelPatches _current = WaterLevelPatches.Empty;
    float _seaLevel = WorldWater.Height;
    long _version;

    /// <summary>
    /// Global flat sea elevation in world units (defaults to <see cref="WorldWater.Height"/> = 100).
    /// </summary>
    public float SeaLevel => Volatile.Read(ref _seaLevel);

    /// <summary>
    /// Active per-texel water-level patches (empty in vanilla).
    /// </summary>
    public WaterLevelPatches Current => _current;

    /// <summary>
    /// Monotonic version bumped whenever <see cref="SeaLevel"/> or <see cref="Current"/> changes.
    /// </summary>
    public long Version => Volatile.Read(ref _version);

    /// <summary>
    /// Whether either the global sea level or any per-texel patch differs from vanilla.
    /// </summary>
    public bool IsCustom => Volatile.Read(ref _seaLevel) != WorldWater.Height || !_current.IsEmpty;

    /// <summary>
    /// Water surface elevation (world units) at (<paramref name="worldX"/>, <paramref name="worldZ"/>).
    /// </summary>
    public float LevelAt(float worldX, float worldZ)
    {
        float sea = Volatile.Read(ref _seaLevel);
        var patches = _current;
        return patches.IsEmpty ? sea : patches.LevelAt(sea, worldX, worldZ);
    }

    /// <summary>
    /// Horizontal water flow velocity (world units/s) at (<paramref name="worldX"/>, <paramref name="worldZ"/>).
    /// </summary>
    public Vector2 FlowAt(float worldX, float worldZ)
    {
        var patches = _current;
        return patches.IsEmpty ? Vector2.Zero : patches.FlowAt(worldX, worldZ);
    }

    /// <summary>
    /// Publishes a new global sea level and/or per-texel water-level patches. Pass null for <paramref name="patches"/> to keep the current set.
    /// </summary>
    public void Publish(float seaLevel, WaterLevelPatches? patches = null)
    {
        if (!float.IsFinite(seaLevel)) throw new ArgumentOutOfRangeException(nameof(seaLevel), "Sea level must be finite.");

        var current = _current;
        var next = patches ?? current;
        bool seaChanged = Volatile.Read(ref _seaLevel) != seaLevel;
        bool patchesChanged = !ReferenceEquals(current, next) && (current.Count != next.Count || current.Hash != next.Hash);
        if (!seaChanged && !patchesChanged) return;

        Volatile.Write(ref _seaLevel, seaLevel);
        if (patchesChanged) _current = next;
        Interlocked.Increment(ref _version);
    }

    /// <summary>
    /// Resets to vanilla flat sea (<see cref="WorldWater.Height"/>, no patches).
    /// </summary>
    public void Reset() => Publish(WorldWater.Height, WaterLevelPatches.Empty);
}
