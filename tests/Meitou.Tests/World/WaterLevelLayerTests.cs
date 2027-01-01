using System.Numerics;
using System.Runtime.InteropServices;
using Meitou.Data.World;
using Meitou.Game.Rendering.Water;
using Meitou.Simulation.Bodies;

namespace Meitou.Tests.World;

/// <summary>
/// Per-texel water-level map and movable sea (<see cref="WaterLevelLayer"/>, <see cref="WaterLevelPatch"/>,
/// <see cref="Speed.WaterState(float, float, bool, float)"/>, and <see cref="WaterRenderer.WaterConstants"/> layout).
/// </summary>
public class WaterLevelLayerTests
{
    [Fact]
    public void WaterLevelPatch_interpolates_wet_cells_and_falls_back_on_dry_cells()
    {
        // 3x3 patch covering [0..100] x [0..100], BaseHeight = 100, HeightSpan = 1000.
        // Center row (z=1) is a sloped river: x=0 -> 1100 (65535), x=1 -> 600 (32768), x=2 -> 0 (dry).
        var levels = new ushort[9];
        levels[3] = 65535; // (0, 50) -> 1100
        levels[4] = 32768; // (50, 50) -> ~600
        levels[5] = 0;     // (100, 50) -> dry

        var flow = new Vector2[9];
        flow[3] = new Vector2(10f, 0f);
        flow[4] = new Vector2(20f, 5f);

        var patch = new WaterLevelPatch("zion", 0, 0, 100, 100, 3, 3, 100f, 1000f, levels, flow);
        Assert.True(patch.HasFlow);

        // Outside patch -> null
        Assert.Null(patch.SampleLevel(-10f, 50f));
        Assert.Null(patch.SampleLevel(110f, 50f));

        // Exact sample at (0, 50) -> 1100
        float? upstream = patch.SampleLevel(0f, 50f);
        Assert.NotNull(upstream);
        Assert.InRange(upstream!.Value, 1099.5f, 1100.5f);

        // Midpoint between (0,50)=1100 and (50,50)=600 -> ~850
        float? mid = patch.SampleLevel(25f, 50f);
        Assert.NotNull(mid);
        Assert.InRange(mid!.Value, 845f, 855f);

        // Flow at (25, 50) -> lerp((10,0), (20,5), 0.5) = (15, 2.5)
        var f = patch.SampleFlow(25f, 50f);
        Assert.InRange(f.X, 14.9f, 15.1f);
        Assert.InRange(f.Y, 2.4f, 2.6f);

        // Dry corner (100, 100) -> null
        Assert.Null(patch.SampleLevel(100f, 100f));
    }

    [Fact]
    public void WaterLevelLayer_and_Speed_respect_raised_sea_and_patches()
    {
        var layer = new WaterLevelLayer();
        Assert.Equal(WorldWater.Height, layer.SeaLevel);
        Assert.False(layer.IsCustom);
        Assert.Equal(100f, layer.LevelAt(500f, 500f));

        // Publish raised sea + elevated canyon river patch
        var levels = new ushort[] { 65535, 65535, 65535, 65535 };
        var river = new WaterLevelPatch("canyon", 1000f, 1000f, 2000f, 2000f, 2, 2, 100f, 1000f, levels);
        layer.Publish(200f, new WaterLevelPatches([river]));

        Assert.True(layer.IsCustom);
        Assert.Equal(200f, layer.LevelAt(0f, 0f));
        Assert.InRange(layer.LevelAt(1500f, 1500f), 1099.5f, 1100.5f);

        // Character standing at y=1080 in the 1100-unit canyon river is in deep water (state 3), dry at y=1105 (state 0).
        float riverLevel = layer.LevelAt(1500f, 1500f);
        Assert.Equal(3, Speed.WaterState(1080f, 1f, swims: true, riverLevel));
        Assert.Equal(0, Speed.WaterState(1105f, 1f, swims: true, riverLevel));
        Assert.InRange(Speed.WadingHeight(1050f, 1f, swims: true, riverLevel), 1084.5f, 1085.5f);

        layer.Reset();
        Assert.False(layer.IsCustom);
        Assert.Equal(100f, layer.LevelAt(1500f, 1500f));
    }

    [Fact]
    public void WaterConstants_is_std140_aligned()
    {
        int size = Marshal.SizeOf<WaterRenderer.WaterConstants>();
        Assert.Equal(720, size);
        Assert.Equal(0, size % 16);
    }
}
