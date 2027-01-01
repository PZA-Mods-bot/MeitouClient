using System.Numerics;
using Meitou.Data.World;
using Meitou.Modding;

namespace Meitou.Tests.World;

/// <summary>
/// Incremental terrain sub-rectangle updates (<see cref="TerrainPatch.WithRegion"/>, <see cref="TerrainPatches.UpdateRegion"/>,
/// <see cref="TerrainEditLayer.UpdatePatchRegion"/>) and batched <see cref="ModMeshes.DrawInstanced"/>.
/// </summary>
public class TerrainDeltaAndInstancingTests
{
    [Fact]
    public void TerrainPatches_UpdateRegion_reports_only_mutated_subrectangles()
    {
        var raw = new ushort[64 * 64];
        Array.Fill(raw, (ushort)1000);
        var patch = new TerrainPatch("dam", 500, 600, 64, 64, raw);

        var v0 = TerrainPatches.Empty.With(patch);
        var crest = new ushort[4 * 4];
        Array.Fill(crest, (ushort)2500);
        var v1 = v0.UpdateRegion("dam", 10, 20, 4, 4, crest);

        // ChangedSince returns ONLY the 4x4 world rect [510..514) x [620..624), not the 64x64 patch.
        var rects = v1.ChangedSince(v0);
        Assert.Single(rects);
        Assert.Equal((510, 620, 514, 624), rects[0]);

        // Mutated cells updated, neighboring cells untouched.
        Assert.True(v1.TryGet(510, 620, out ushort hit));
        Assert.Equal((ushort)2500, hit);
        Assert.True(v1.TryGet(509, 620, out ushort neighbor));
        Assert.Equal((ushort)1000, neighbor);

        // Chained second delta also stays tight.
        var erode = new ushort[2 * 2];
        Array.Fill(erode, (ushort)1800);
        var v2 = v1.UpdateRegion("dam", 11, 21, 2, 2, erode);
        var chained = v2.ChangedSince(v0);
        Assert.Equal(2, chained.Count);
        Assert.Contains((510, 620, 514, 624), chained);
        Assert.Contains((511, 621, 513, 623), chained);
    }

    [Fact]
    public void TerrainEditLayer_UpdatePatchRegion_publishes_and_handles_missing_id()
    {
        var layer = new TerrainEditLayer();
        Assert.False(layer.UpdatePatchRegion("missing", 0, 0, 1, 1, [(ushort)5]));

        var raw = new ushort[8 * 8];
        layer.Publish(TerrainPatches.Empty.With(new TerrainPatch("volcano", 100, 200, 8, 8, raw)));
        var before = layer.Current;

        Assert.True(layer.UpdatePatchRegion("volcano", 2, 3, 2, 2, [10, 20, 30, 40]));
        var after = layer.Current;
        Assert.NotSame(before, after);

        var rects = after.ChangedSince(before);
        Assert.Single(rects);
        Assert.Equal((102, 203, 104, 205), rects[0]);
        Assert.True(after.TryGet(103, 204, out ushort v));
        Assert.Equal((ushort)40, v);
    }

    [Fact]
    public void ModMeshes_DrawInstanced_validates_inputs_and_handles_empty_or_capped_batches()
    {
        var host = new ModMeshHost();
        var meshes = new ModMeshes(host, "pza.disasters");

        Assert.Throws<ArgumentNullException>(() => meshes.DrawInstanced(null!, "brick.mesh", [Matrix4x4.Identity]));
        Assert.Throws<ArgumentException>(() => meshes.DrawInstanced("k", "", [Matrix4x4.Identity]));

        // Empty span and over-cap span (with null Host) are safe no-ops.
        meshes.DrawInstanced("bricks", "brick.mesh", ReadOnlySpan<Matrix4x4>.Empty);
        var big = new Matrix4x4[ModMeshes.MaxInstances + 32];
        Array.Fill(big, Matrix4x4.Identity);
        meshes.DrawInstanced("bricks", "brick.mesh", big);
    }
}
