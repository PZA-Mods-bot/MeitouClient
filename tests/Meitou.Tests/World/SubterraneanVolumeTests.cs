using System.Numerics;
using Meitou.Data.Save;
using Meitou.Data.World;
using Xunit;

namespace Meitou.Tests.World;

public sealed class SubterraneanVolumeTests
{
    [Fact]
    public void VolumeNormalizesBoundsAndChecksContainment()
    {
        var vol = new SubterraneanVolume(
            "cave_hall",
            new Vector3(500, 120, 400),
            new Vector3(100, -50, 200),
            SubterraneanVolumeKind.TerrainCutout | SubterraneanVolumeKind.DryVolume);

        Assert.Equal(new Vector3(100, -50, 200), vol.Min);
        Assert.Equal(new Vector3(500, 120, 400), vol.Max);
        Assert.True(vol.Contains(new Vector3(300, 20, 300)));
        Assert.False(vol.Contains(new Vector3(300, 150, 300)));
        Assert.True(vol.ContainsXZ(300, 300));
        Assert.True(vol.IntersectsXZ(50, 150, 120, 220));
        Assert.False(vol.IntersectsXZ(510, 410, 600, 500));
    }

    [Fact]
    public void VolumesCollectionUpdatesAndHashesDeterministically()
    {
        var a = new SubterraneanVolume("mouth", new Vector3(0, 0, 0), new Vector3(100, 100, 100), SubterraneanVolumeKind.TerrainCutout);
        var b = new SubterraneanVolume("vault", new Vector3(50, -100, 50), new Vector3(250, 90, 250), SubterraneanVolumeKind.DryVolume | SubterraneanVolumeKind.UndergroundVolume);

        var set = SubterraneanVolumes.Empty.With(a).With(b);
        Assert.Equal(2, set.Count);
        Assert.True(set.IsCutout(25, 25));
        Assert.False(set.IsCutout(200, 200));
        Assert.True(set.IsDry(new Vector3(150, 10, 150)));
        Assert.False(set.IsDry(new Vector3(25, 10, 25)));
        Assert.True(set.IsUnderground(new Vector3(150, 10, 150)));

        var set2 = SubterraneanVolumes.Empty.With(a).With(b);
        Assert.Equal(set.Hash, set2.Hash);

        var removed = set.Without("mouth");
        Assert.Equal(1, removed.Count);
        Assert.Null(removed.Find("mouth"));
        Assert.NotNull(removed.Find("vault"));
        Assert.False(removed.IsCutout(25, 25));
    }

    [Fact]
    public void SaveSubterraneanVolumesRoundTripsAndRejectsCorruptData()
    {
        Assert.Null(SaveSubterraneanVolumes.Write(SubterraneanVolumes.Empty));
        Assert.Same(SubterraneanVolumes.Empty, SaveSubterraneanVolumes.Read(null));

        var v1 = new SubterraneanVolume("mod/mouth", new Vector3(-200, 50, -100), new Vector3(-100, 150, 0), SubterraneanVolumeKind.TerrainCutout);
        var v2 = new SubterraneanVolume("mod/deep", new Vector3(10, -250, 20), new Vector3(310, 80, 320), SubterraneanVolumeKind.All);
        var orig = SubterraneanVolumes.Empty.With(v1).With(v2);

        byte[]? bytes = SaveSubterraneanVolumes.Write(orig);
        Assert.NotNull(bytes);

        var loaded = SaveSubterraneanVolumes.Read(bytes);
        Assert.NotNull(loaded);
        Assert.Equal(orig.Count, loaded.Count);
        Assert.Equal(orig.Hash, loaded.Hash);
        Assert.Equal(v2.Min, loaded.Find("mod/deep")!.Min);
        Assert.Equal(v2.Max, loaded.Find("mod/deep")!.Max);
        Assert.Equal(SubterraneanVolumeKind.All, loaded.Find("mod/deep")!.Kind);

        Assert.Null(SaveSubterraneanVolumes.Read("BAD!"u8.ToArray()));
    }

    [Fact]
    public void TerrainEditLayerPublishesAndDeduplicatesVolumes()
    {
        var layer = new TerrainEditLayer();
        var v = new SubterraneanVolume("mod/dry", new Vector3(0, -100, 0), new Vector3(100, 95, 100), SubterraneanVolumeKind.DryVolume);
        var set1 = SubterraneanVolumes.Empty.With(v);
        var set2 = SubterraneanVolumes.Empty.With(v);

        layer.PublishVolumes(set1);
        Assert.Same(set1, layer.Volumes);

        // Identical content (different reference) must not churn reference equality
        layer.PublishVolumes(set2);
        Assert.Same(set1, layer.Volumes);

        layer.PublishVolumes(SubterraneanVolumes.Empty);
        Assert.True(layer.Volumes.IsEmpty);
    }

    [Fact]
    public void UndergroundVolumeProvidesFloorForCameraDescent()
    {
        var upper = new SubterraneanVolume("mod/upper", new Vector3(0, 40, 0), new Vector3(200, 120, 200), SubterraneanVolumeKind.UndergroundVolume);
        var lower = new SubterraneanVolume("mod/lower", new Vector3(50, -30, 50), new Vector3(150, 80, 150), SubterraneanVolumeKind.UndergroundVolume);
        var vols = SubterraneanVolumes.Empty.With(upper).With(lower);

        Assert.True(vols.TryGetUndergroundFloor(100, 60, 100, out float deepFloor));
        Assert.Equal(-30f, deepFloor);

        Assert.True(vols.TryGetUndergroundFloor(20, 60, 20, out float upperFloor));
        Assert.Equal(40f, upperFloor);

        Assert.False(vols.TryGetUndergroundFloor(100, 150, 100, out _));
        Assert.False(vols.TryGetUndergroundFloor(300, 60, 300, out _));
    }

    [Fact]
    public void ChangedZonesDetectsAddedModifiedAndRemovedVolumes()
    {
        var v1 = new SubterraneanVolume("mod/cave", new Vector3(100, 0, 100), new Vector3(200, 100, 200), SubterraneanVolumeKind.TerrainCutout);
        var added = SubterraneanVolumes.Empty.With(v1);
        var expectedZone = WorldLayout.ZoneOf(150, 150);

        Assert.Contains(expectedZone, added.ChangedZones(SubterraneanVolumes.Empty));
        Assert.Empty(added.ChangedZones(added));

        // Moving to another zone invalidates both old and new zones
        var v2 = new SubterraneanVolume("mod/cave", new Vector3(10000, 0, 10000), new Vector3(10200, 100, 10200), SubterraneanVolumeKind.TerrainCutout);
        var moved = added.With(v2);
        var movedZones = moved.ChangedZones(added);
        Assert.Contains(expectedZone, movedZones);
        Assert.Contains(WorldLayout.ZoneOf(10100, 10100), movedZones);

        // Removing invalidates the old zone
        Assert.Contains(WorldLayout.ZoneOf(10100, 10100), moved.Without("mod/cave").ChangedZones(moved));
    }
}
