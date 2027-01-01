using Meitou.Game.Rendering.Frame;
using Meitou.Game.Rendering.Gpu;
using Meitou.Game.Rendering.Gpu.Core;
using Meitou.Game.Rendering.Gpu.Shaders;

namespace Meitou.Tests.Rendering;

/// <summary>
/// Native 3D texture support (<see cref="TextureKind.Texture3D"/>, <see cref="GpuViewType.Texture3D"/>) across descriptors,
/// conventions, stand-in textures, and Vulkan 1.3 create / slice upload / 3D mip generation / readback.
/// </summary>
public class Texture3DTests
{
    static VulkanDevice? TryCreate()
    {
        try
        {
            return VulkanDevice.Create(new VulkanDeviceOptions { Validation = true, SyncValidation = true });
        }
        catch (Exception e)
            when (e is VulkanException or DllNotFoundException or EntryPointNotFoundException or Silk.NET.Core.Loader.SymbolLoadingException)
        {
            try
            {
                return VulkanDevice.Create(new VulkanDeviceOptions());
            }
            catch (Exception e2)
                when (e2 is VulkanException or DllNotFoundException or EntryPointNotFoundException or Silk.NET.Core.Loader.SymbolLoadingException)
            {
                return null;
            }
        }
    }

    static void ExpectClean(VulkanDevice d) =>
        Assert.True(d.ValidationErrors == 0, "Validation errors:\n" + string.Join("\n", d.ValidationLog));

    [Fact]
    public void Descriptor_and_conventions_map_Texture3D()
    {
        var d2 = new TextureDesc(InternalFormat.Rgba8, 16, 16);
        Assert.Equal(1, d2.Depth);

        var d3 = new TextureDesc(InternalFormat.Rgba16F, 8, 8, Levels: 4, Kind: TextureKind.Texture3D,
            Use: TextureUse.Sampled | TextureUse.Storage | TextureUse.TransferDst | TextureUse.TransferSrc, Depth: 8);
        Assert.Equal(8, d3.Depth);
        Assert.Equal(TextureKind.Texture3D, d3.Kind);

        var s3 = new SamplerInfo("uVol", 0, 0, SamplerDimension.Dim3D, false, false, false, ScalarKind.Float, 0);
        Assert.Equal(3, GlConventions.SamplerSlot(s3));
        Assert.Equal(3, GlConventions.TargetSlot(TextureTarget.Texture3D));

        Assert.Throws<NotSupportedException>(() => BindlessTable.KindFor(InternalFormat.Rgba8, TextureKind.Texture3D));
        Assert.Throws<NotSupportedException>(() => BindlessTable.KindFor(InternalFormat.DepthComponent24, TextureKind.Texture3D, shadow: true));
    }

    [Fact]
    public void Vulkan_Texture3D_upload_mips_readback_and_standin_are_validation_clean()
    {
        using var device = TryCreate();
        Assert.SkipWhen(device is null, "No Vulkan 1.3 device");

        using (var ctx = new GpuContext(device!))
        {
            // Stand-in 1x1x1 3D texture for unbound sampler3D slots.
            var dummy = ctx.Dummy(new SamplerInfo("uVol", 0, 0, SamplerDimension.Dim3D, false, false, false, ScalarKind.Float, 0));
            Assert.False(dummy.IsNull);

            // Create a 4x4x4 RGBA8 3D texture with 3 mip levels (4x4x4 -> 2x2x2 -> 1x1x1).
            const int size = 4;
            int sliceBytes = size * size * 4;
            var slices = new byte[size][];
            for (int z = 0; z < size; z++)
            {
                var buf = new byte[sliceBytes];
                byte r = (byte)(z * 60);
                byte g = 128;
                byte b = (byte)(255 - z * 60);
                for (int p = 0; p < size * size; p++)
                {
                    int o = p * 4;
                    buf[o] = r;
                    buf[o + 1] = g;
                    buf[o + 2] = b;
                    buf[o + 3] = 255;
                }
                slices[z] = buf;
            }

            ctx.BeginFrame();
            using var tex = ctx.CreateTexture(new TextureDesc(
                InternalFormat.Rgba8, size, size, Levels: 3, Kind: TextureKind.Texture3D,
                Use: TextureUse.Sampled | TextureUse.Storage | TextureUse.TransferDst | TextureUse.TransferSrc,
                Name: "test_volume_3d", Depth: size));
            var view = tex.View();
            Assert.False(view.IsNull);

            using (var batch = ctx.Uploads.Begin())
            {
                for (int z = 0; z < size; z++)
                    batch.Write(tex, level: 0, layer: z, new PixelRect(0, 0, size, size), slices[z]);
            }

            using var dstSlice = ReadbackBuffer.Create(ctx, (ulong)sliceBytes, "vol3d_read_slice");
            using var dstMip = ReadbackBuffer.Create(ctx, 4, "vol3d_read_mip");

            var cmd = ctx.Frame.Commands;
            cmd.Barrier([GpuDependency.Full]);
            cmd.CopyTextureToBuffer(tex, level: 0, layer: 2, new PixelRect(0, 0, size, size), dstSlice.Handle, 0);

            cmd.GenerateMips(tex);
            cmd.CopyTextureToBuffer(tex, level: 2, layer: 0, new PixelRect(0, 0, 1, 1), dstMip.Handle, 0);
            ctx.EndFrame();
            device!.Frames.WaitAll();

            var slice2 = dstSlice.Read(0, (ulong)sliceBytes);
            Assert.Equal(120, slice2[0]); // z=2 -> 2 * 60
            Assert.Equal(128, slice2[1]);
            Assert.Equal(135, slice2[2]); // 255 - 120
            Assert.Equal(255, slice2[3]);

            // Mip 2 (1x1x1) is the trilinear average of all 4 slices: R avg = (0+60+120+180)/4 = 90, B avg = 165.
            var mip2 = dstMip.Read(0, 4);
            Assert.InRange(mip2[0], 88, 92);
            Assert.InRange(mip2[1], 126, 130);
            Assert.InRange(mip2[2], 163, 167);
            Assert.Equal(255, mip2[3]);
        }

        ExpectClean(device!);
    }
}
