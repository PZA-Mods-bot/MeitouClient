using System.Runtime.InteropServices;
using Meitou.Game.Rendering.Frame;
using Meitou.Game.Rendering.Gpu;
using Meitou.Game.Rendering.Gpu.Core;
using Meitou.Game.Rendering.Post;
using Meitou.Modding;

namespace Meitou.Tests.Modding;

/// <summary>
/// Mod compute passes (<see cref="ComputePass"/>, <see cref="ComputeTexture"/>, <see cref="ComputePassRunner"/>):
/// validation, ordering, fault isolation, and real Vulkan 1.3 3D storage-image compute dispatch + push constants + readback.
/// </summary>
public class ModComputePassTests
{
    [StructLayout(LayoutKind.Sequential)]
    struct FillPush
    {
        public float R, G, B, A;
    }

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

    [Fact]
    public void ComputeTexture_and_ComputePass_validate_bounds_and_order()
    {
        var tex2D = new ComputeTexture(32, 16, ComputeTextureFormat.Rgba16F);
        Assert.False(tex2D.Is3D);
        Assert.Equal(1, tex2D.Depth);
        Assert.Equal(32 * 16 * 8, tex2D.SliceByteLength);

        var tex3D = new ComputeTexture(16, 16, ComputeTextureFormat.Rgba8, depth: 8);
        Assert.True(tex3D.Is3D);
        Assert.Equal(16 * 16 * 4, tex3D.SliceByteLength);
        Assert.Equal(16 * 16 * 8 * 4, tex3D.ByteLength);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ComputeTexture(0, 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ComputeTexture(16, 16, depth: 0));
        // 2048 * 2048 * 8 * 8 bytes = 256 MiB > 64 MiB cap
        Assert.Throws<ArgumentOutOfRangeException>(() => new ComputeTexture(2048, 2048, ComputeTextureFormat.Rgba16F, depth: 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => tex3D.SetSlice(8, new byte[tex3D.SliceByteLength]));
        Assert.Throws<ArgumentException>(() => tex3D.SetSlice(0, new byte[4]));

        Assert.Throws<ArgumentException>(() => new ComputePass("", "void main() {}"));
        Assert.Throws<ArgumentException>(() => new ComputePass("ok", ""));

        var list = new ModComputePasses();
        var b = new ComputePass("b", "#version 450 core\nvoid main(){}") { Order = 10 };
        var a1 = new ComputePass("a1", "#version 450 core\nvoid main(){}") { Order = 0 };
        var a2 = new ComputePass("a2", "#version 450 core\nvoid main(){}") { Order = 0 };
        list.Add([b, a1, a2]);
        Assert.Equal(["a1", "a2", "b"], list.All.Select(p => p.Name).ToArray());
    }

    [Fact]
    public void Vulkan_ComputePassRunner_dispatches_3D_volume_and_isolates_faults()
    {
        using var device = TryCreate();
        Assert.SkipWhen(device is null, "No Vulkan 1.3 device");

        const string fill3DGlsl = """
            #version 450 core
            layout(local_size_x = 1, local_size_y = 1, local_size_z = 1) in;
            layout(set = 0, binding = 0, rgba8) uniform writeonly image3D uVol;
            layout(push_constant) uniform Params {
                float r;
                float g;
                float b;
                float a;
            } pc;
            void main()
            {
                ivec3 p = ivec3(gl_GlobalInvocationID.xyz);
                float zNorm = float(p.z) / 3.0;
                imageStore(uVol, p, vec4(pc.r, pc.g, zNorm, pc.a));
            }
            """;

        using (var ctx = new GpuContext(device!))
        using (var runner = new ComputePassRunner(ctx))
        {
            const int size = 4;
            var vol = new ComputeTexture(size, size, ComputeTextureFormat.Rgba8, depth: size);

            var good = new ComputePass("fill3d", fill3DGlsl)
            {
                Owner = "test.mod",
                Prepare = frame =>
                {
                    frame.BindImage(0, vol);
                    frame.SetPushConstants(new FillPush { R = 0.25f, G = 0.5f, B = 0f, A = 1f });
                    frame.Dispatch(size, size, size);
                },
            };

            var bad = new ComputePass("broken", "#version 450 core\nthis is not valid glsl;")
            {
                Owner = "test.mod",
                Prepare = frame => frame.Dispatch(1),
            };

            var passes = new ModComputePasses();
            passes.Add([good, bad]);

            int sliceBytes = size * size * 4;
            using var readback = ReadbackBuffer.Create(ctx, (ulong)sliceBytes, "compute3d_readback");

            ctx.BeginFrame();
            var cmd = ctx.Frame.Commands;
            int dispatched = runner.Run(cmd, passes);
            Assert.Equal(1, dispatched);
            Assert.Null(good.Fault);
            Assert.NotNull(bad.Fault);

            var gpuTex = runner.Resolve(vol);
            Assert.NotNull(gpuTex);

            cmd.Barrier([GpuDependency.Full]);
            cmd.CopyTextureToBuffer(gpuTex!, level: 0, layer: 2, new PixelRect(0, 0, size, size), readback.Handle, 0);
            ctx.EndFrame();
            device!.Frames.WaitAll();

            var slice2 = readback.Read(0, (ulong)sliceBytes);
            Assert.InRange(slice2[0], 62, 66);   // 0.25 * 255 = 63.75
            Assert.InRange(slice2[1], 126, 130); // 0.50 * 255 = 127.5
            Assert.InRange(slice2[2], 168, 172); // 2/3  * 255 = 170.0
            Assert.Equal(255, slice2[3]);
        }

        Assert.True(device!.ValidationErrors == 0, "Validation errors:\n" + string.Join("\n", device.ValidationLog));
    }
}
