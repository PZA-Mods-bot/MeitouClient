namespace Meitou.Data.World;

/// <summary>
/// The terrain patches in force (docs/game/terrain-patches.md), in the order they were set: where two cover a sample, the later one's applies.
/// Immutable, so a reader on any thread keeps one set for a whole read; a change makes a new set.
/// </summary>
public sealed class TerrainPatches
{
    /// <summary>
    /// No patches.
    /// </summary>
    public static readonly TerrainPatches Empty = new(GridPatchList<TerrainPatch>.Empty);

    /// <summary>
    /// The patches, oldest first.
    /// </summary>
    readonly GridPatchList<TerrainPatch> _list;

    /// <summary>
    /// Optional single-step sub-rectangle delta from <see cref="UpdateRegion"/> so <see cref="ChangedSince"/> returns only the mutated
    /// sub-rectangle rather than the whole patch.
    /// </summary>
    readonly (TerrainPatches Previous, (int Column0, int Row0, int Column1, int Row1) Rect)? _delta;

    /// <summary>
    /// A set of the patches of <paramref name="list"/>.
    /// </summary>
    TerrainPatches(GridPatchList<TerrainPatch> list,
        (TerrainPatches Previous, (int Column0, int Row0, int Column1, int Row1) Rect)? delta = null)
    {
        _list = list;
        _delta = delta;
    }

    /// <summary>
    /// A set of <paramref name="patches"/>, oldest first; a later patch of an id already given replaces the earlier in its place.
    /// </summary>
    public static TerrainPatches Of(IEnumerable<TerrainPatch> patches)
    {
        var set = Empty;
        foreach (var patch in patches) set = set.With(patch);
        return set;
    }

    /// <summary>
    /// The patches, oldest first.
    /// </summary>
    public IReadOnlyList<TerrainPatch> All => _list.Items;

    /// <summary>
    /// The number of patches.
    /// </summary>
    public int Count => _list.Items.Length;

    /// <summary>
    /// Whether there are none.
    /// </summary>
    public bool IsEmpty => _list.Items.Length == 0;

    #region Changing

    /// <summary>
    /// This set with <paramref name="patch"/>: in place of the patch of its id, else after every other.
    /// </summary>
    public TerrainPatches With(TerrainPatch patch) => new(_list.With(patch));

    /// <summary>
    /// This set without the patch <paramref name="id"/> (this set when it has none): what lies under it shows again.
    /// </summary>
    public TerrainPatches Without(string id)
    {
        var list = _list.Without(id);
        if (ReferenceEquals(list, _list)) return this;

        return list.Items.Length == 0 ? Empty : new TerrainPatches(list);
    }

    /// <summary>
    /// Replaces a local sub-rectangle of the existing patch <paramref name="id"/> and records the exact dirty heightmap rectangle for
    /// <see cref="ChangedSince"/> so <c>TerrainStreamer</c> re-reads only the mutated area.
    /// </summary>
    public TerrainPatches UpdateRegion(string id, int localCol0, int localRow0, int width, int height, ReadOnlySpan<ushort> raw)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var existing = _list.Find(id) ?? throw new KeyNotFoundException($"Terrain patch '{id}' not found.");
        var updated = existing.WithRegion(localCol0, localRow0, width, height, raw);
        var rect = (existing.Column0 + localCol0, existing.Row0 + localRow0, existing.Column0 + localCol0 + width, existing.Row0 + localRow0 + height);
        return new TerrainPatches(_list.With(updated), (this, rect));
    }

    /// <summary>
    /// The patch <paramref name="id"/>, or null.
    /// </summary>
    public TerrainPatch? Find(string id) => _list.Find(id);

    #endregion

    #region Reading

    /// <summary>
    /// The patched sample at heightmap (<paramref name="column"/>, <paramref name="row"/>): the newest patch's that owns it; false where none does.
    /// </summary>
    public bool TryGet(int column, int row, out ushort value)
    {
        value = 0;
        if (!Touches(column, row, column + 1, row + 1)) return false;

        var items = _list.Items;
        for (int k = items.Length - 1; k >= 0; k--)
        {
            if (items[k].TryGet(column, row, out value)) return true;
        }

        return false;
    }

    /// <summary>
    /// Writes the patched samples of heightmap row <paramref name="row"/> into <paramref name="samples"/> (the whole row, column 0 first), the newest
    /// patch's last.
    /// </summary>
    public void ApplyRow(int row, Span<ushort> samples)
    {
        if (row < _list.Row0 || row >= _list.Row1) return;

        foreach (var patch in _list.Items) patch.ApplyRow(row, samples);
    }

    /// <summary>
    /// Whether any patch overlaps heightmap columns <paramref name="column0"/>..<paramref name="column1"/> and rows <paramref name="row0"/>..
    /// <paramref name="row1"/> (ends excluded).
    /// </summary>
    public bool Touches(int column0, int row0, int column1, int row1) => _list.Touches(column0, row0, column1, row1);

    #endregion

    #region Hashes and changes

    /// <summary>
    /// A hash of every patch in order (<see cref="GridPatch.Hash"/>), the same in every process; 0 for none.
    /// </summary>
    public ulong Hash => _list.Hash(WorldLayout.HeightmapSize);

    /// <summary>
    /// A hash of the patches that overlap heightmap columns <paramref name="column0"/>..<paramref name="column1"/> and rows
    /// <paramref name="row0"/>..<paramref name="row1"/> (ends excluded), in order, for a cache of that rectangle; 0 when none does, so the cache's key
    /// stays as without patches.
    /// </summary>
    public ulong Stamp(int column0, int row0, int column1, int row1) => _list.Stamp(column0, row0, column1, row1);

    /// <summary>
    /// The heightmap rectangles (ends excluded) where this set may read differently from <paramref name="previous"/>: each patch one of them has and
    /// the other has not, and, when the order of the patches both have changed, theirs too.
    /// </summary>
    public IReadOnlyList<(int Column0, int Row0, int Column1, int Row1)> ChangedSince(TerrainPatches previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        if (ReferenceEquals(this, previous)) return [];

        // Walk a short chain of sub-rect deltas when stepping directly from previous (e.g. active dam erosion or volcano growth).
        if (_delta is not null)
        {
            var rects = new List<(int Column0, int Row0, int Column1, int Row1)>();
            var cur = this;
            for (int depth = 0; depth < 16 && cur._delta is { } d; depth++)
            {
                rects.Add(d.Rect);
                cur = d.Previous;
                if (ReferenceEquals(cur, previous)) return rects;
            }
        }

        return _list.ChangedSince(previous._list);
    }

    #endregion
}
