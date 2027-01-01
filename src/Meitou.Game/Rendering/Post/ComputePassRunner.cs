using System.Diagnostics;
using System.Runtime.InteropServices;
using Meitou.Content;
using Meitou.Game.Rendering.Frame;
using Meitou.Game.Rendering.Gpu;
using Meitou.Modding;

namespace Meitou.Game.Rendering.Post;

/// <summary>
/// Runs code mods' <see cref="ComputePass"/> dispatches on either backend (Vulkan or Metal): lazily compiles GLSL compute shaders,
/// allocates 2D/3D <see cref="ComputeTexture"/> GPU images, uploads staged CPU slices, records barriers and dispatches, and exposes
/// allocated <see cref="GpuTexture"/>s to <see cref="PostPassRunner"/> for sampling.
/// </summary>
sealed class ComputePassRunner(IGpuContext ctx) : IDisposable
{
    /// <summary>
    /// A compiled compute pass (its program and compute pipeline).
    /// </summary>
    sealed record Compiled(GpuProgram Program, GpuComputePipeline Pipeline);

    /// <summary>
    /// A mod-owned <see cref="ComputeTexture"/> allocated on the GPU.
    /// </summary>
    sealed class LiveComputeTexture(GpuTexture gpu, long lastUsed)
    {
        public readonly GpuTexture Gpu = gpu;
        public long Version = -1;
        public long LastUsed = lastUsed;
    }

    /// <summary>
    /// A mod-owned <see cref="PostTexture"/> uploaded for sampling inside a compute pass.
    /// </summary>
    sealed class LivePostTexture(GpuTexture gpu, long lastUsed)
    {
        public readonly GpuTexture Gpu = gpu;
        public long Version = -1;
        public long LastUsed = lastUsed;
    }

    /// <summary>
    /// Frames a cached compute texture may stay unbound before release.
    /// </summary>
    const long EvictTicks = 120;

    readonly Dictionary<ComputePass, Compiled> _compiled = [];
    readonly Dictionary<ComputeTexture, LiveComputeTexture> _computeTextures = [];
    readonly Dictionary<PostTexture, LivePostTexture> _postTextures = [];
    readonly ComputePassFrame _frame = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly SampledTexture _linear = MakeSampler(ctx, TextureMinFilter.Linear, TextureMagFilter.Linear);
    readonly SampledTexture _nearest = MakeSampler(ctx, TextureMinFilter.Nearest, TextureMagFilter.Nearest);

    ModComputePasses? _passes;
    long _tick;

    /// <summary>
    /// Resolves a <see cref="ComputeTexture"/> to its live <see cref="GpuTexture"/> so <see cref="PostPassRunner"/> can sample it.
    /// </summary>
    public GpuTexture? Resolve(ComputeTexture tex)
    {
        if (!_computeTextures.TryGetValue(tex, out var live)) return null;
        live.LastUsed = _tick;
        return live.Gpu;
    }

    /// <summary>
    /// Runs every enabled <see cref="ComputePass"/> in <paramref name="passes"/> on <paramref name="cmd"/>. Returns the number dispatched.
    /// </summary>
    public int Run(IGpuCommandList cmd, ModComputePasses? passes)
    {
        if (passes is null) return 0;
        if (!ReferenceEquals(passes, _passes)) Forget(passes);
        if (passes.All.Count == 0) return 0;

        long tick = ++_tick;
        int dispatched = 0;

        foreach (var pass in passes.All)
        {
            if (!pass.Enabled || pass.Fault is not null || pass.Prepare is null) continue;
            if (!TryCompile(pass, out var compiled)) continue;

            _frame.Open(_clock.Elapsed.TotalSeconds);
            bool ok;
            try
            {
                pass.Prepare(_frame);
                ok = !_frame.Skip && _frame.GroupsX > 0 && _frame.GroupsY > 0 && _frame.GroupsZ > 0;
            }
            catch (Exception e)
            {
                Fail(pass, "its Prepare threw", e);
                ok = false;
            }
            finally
            {
                _frame.Close();
            }

            if (!ok) continue;

            SyncResources(_frame.Bindings, tick);
            DispatchPass(cmd, pass, compiled, _frame);
            dispatched++;
        }

        EvictUnused(tick);
        return dispatched;
    }

    bool TryCompile(ComputePass pass, out Compiled compiled)
    {
        if (_compiled.TryGetValue(pass, out compiled!)) return true;

        try
        {
            string label = $"mod {pass.Owner} {pass.Name}";
            var program = ctx.Shaders.Compute(pass.Glsl, label);
            var pipeline = ctx.Pipelines.Get(new ComputePipelineDesc(program, label));
            _compiled[pass] = compiled = new Compiled(program, pipeline);
            return true;
        }
        catch (Exception e)
        {
            Fail(pass, "its compute shader did not compile", e);
            compiled = null!;
            return false;
        }
    }

    void SyncResources(List<ComputeBindingEntry> bindings, long tick)
    {
        IGpuUploadBatch? batch = null;
        try
        {
            foreach (var b in bindings)
            {
                if (b.ComputeTex is { } ct) SyncComputeTexture(ct, tick, ref batch);
                else if (b.PostTex is { } pt) SyncPostTexture(pt, tick, ref batch);
            }
        }
        finally
        {
            batch?.Dispose();
        }
    }

    void SyncComputeTexture(ComputeTexture tex, long tick, ref IGpuUploadBatch? batch)
    {
        bool exists = _computeTextures.TryGetValue(tex, out var live);
        if (exists)
        {
            live!.LastUsed = tick;
            if (live.Version == tex.Version) return;
        }

        var open = batch ??= ctx.Uploads.Begin();
        if (!exists)
        {
            var desc = new TextureDesc(
                ToInternalFormat(tex.Format),
                tex.Width,
                tex.Height,
                Levels: 1,
                Layers: 1,
                Kind: tex.Is3D ? TextureKind.Texture3D : TextureKind.Texture2D,
                Use: TextureUse.Sampled | TextureUse.Storage | TextureUse.TransferDst | TextureUse.TransferSrc,
                Name: "mod compute tex",
                Depth: tex.Depth);
            _computeTextures[tex] = live = new LiveComputeTexture(open.Create(desc), tick);
        }

        var target = live!.Gpu;
        var region = new PixelRect(0, 0, (uint)tex.Width, (uint)tex.Height);
        tex.DrainUploads(ref live.Version, (z, slice) => open.Write(target, 0, z, region, slice));
    }

    void SyncPostTexture(PostTexture tex, long tick, ref IGpuUploadBatch? batch)
    {
        bool exists = _postTextures.TryGetValue(tex, out var live);
        if (exists)
        {
            live!.LastUsed = tick;
            if (live.Version == tex.Version) return;
        }

        var open = batch ??= ctx.Uploads.Begin();
        if (!exists)
        {
            var fmt = tex.Format == PostTextureFormat.R8 ? InternalFormat.R8 : InternalFormat.Rgba8;
            var desc = new TextureDesc(fmt, tex.Width, tex.Height, Use: TextureUse.Sampled | TextureUse.TransferDst, Name: "mod compute post tex");
            _postTextures[tex] = live = new LivePostTexture(open.Create(desc), tick);
        }

        var target = live!.Gpu;
        var region = new PixelRect(0, 0, (uint)tex.Width, (uint)tex.Height);
        tex.UploadIfChanged(ref live.Version, pixels => open.Write(target, 0, 0, region, pixels));
    }

    void DispatchPass(IGpuCommandList cmd, ComputePass pass, Compiled compiled, ComputePassFrame frame)
    {
        Span<GpuBinding> gpuBindings = frame.Bindings.Count <= 16
            ? stackalloc GpuBinding[frame.Bindings.Count]
            : new GpuBinding[frame.Bindings.Count];

        for (int i = 0; i < frame.Bindings.Count; i++)
        {
            var b = frame.Bindings[i];
            gpuBindings[i] = b.Kind switch
            {
                ComputeBindingKind.StorageImage => GpuBinding.StorageImage(b.Slot, new SampledTexture(default, _computeTextures[b.ComputeTex!].Gpu.View())),
                ComputeBindingKind.ComputeSampler => GpuBinding.Sampled(b.Slot,
                    (b.ComputeTex!.Filter == PostTextureFilter.Nearest ? _nearest : _linear) with { View = _computeTextures[b.ComputeTex].Gpu.View() }),
                ComputeBindingKind.PostSampler => GpuBinding.Sampled(b.Slot,
                    (b.PostTex!.Filter == PostTextureFilter.Nearest ? _nearest : _linear) with { View = _postTextures[b.PostTex].Gpu.View() }),
                _ => throw new InvalidOperationException($"Unknown compute binding kind {b.Kind}"),
            };
        }

        cmd.BeginLabel("mod compute " + pass.Name);
        cmd.Order();
        cmd.BindPipeline(compiled.Pipeline);
        if (gpuBindings.Length > 0) cmd.BindProgramResources(compiled.Program, 0, gpuBindings);

        int pushBytes = Math.Min(frame.PushLength, (int)compiled.Program.PushConstantBytes);
        int words = pushBytes / 4;
        if (words > 0)
        {
            var wordSpan = MemoryMarshal.Cast<byte, uint>(frame.PushBuffer.AsSpan(0, words * 4));
            for (int w = 0; w < words; w++)
                cmd.PushConstants(compiled.Program, GpuStage.Compute, in wordSpan[w], (uint)(w * 4));
        }

        cmd.Dispatch(frame.GroupsX, frame.GroupsY, frame.GroupsZ);
        cmd.Order();
        cmd.EndLabel();
    }

    void Forget(ModComputePasses passes)
    {
        _passes = passes;
        foreach (var (pass, compiled) in _compiled.Where(c => !passes.All.Contains(c.Key)).ToList())
        {
            ctx.Shaders.Dispose(compiled.Program);
            _compiled.Remove(pass);
        }

        DisposeTextures();
    }

    void EvictUnused(long tick)
    {
        if (_computeTextures.Count > 0)
        {
            List<ComputeTexture>? stale = null;
            foreach (var (key, live) in _computeTextures)
                if (tick - live.LastUsed > EvictTicks) (stale ??= []).Add(key);
            if (stale is not null)
            {
                foreach (var key in stale)
                {
                    _computeTextures[key].Gpu.Dispose();
                    _computeTextures.Remove(key);
                }
            }
        }

        if (_postTextures.Count > 0)
        {
            List<PostTexture>? stale = null;
            foreach (var (key, live) in _postTextures)
                if (tick - live.LastUsed > EvictTicks) (stale ??= []).Add(key);
            if (stale is not null)
            {
                foreach (var key in stale)
                {
                    _postTextures[key].Gpu.Dispose();
                    _postTextures.Remove(key);
                }
            }
        }
    }

    void DisposeTextures()
    {
        foreach (var live in _computeTextures.Values) live.Gpu.Dispose();
        _computeTextures.Clear();
        foreach (var live in _postTextures.Values) live.Gpu.Dispose();
        _postTextures.Clear();
    }

    static InternalFormat ToInternalFormat(ComputeTextureFormat format) => format switch
    {
        ComputeTextureFormat.Rgba16F => InternalFormat.Rgba16F,
        ComputeTextureFormat.Rg16F => InternalFormat.Rg16F,
        ComputeTextureFormat.R16F => InternalFormat.R16F,
        ComputeTextureFormat.R32F => InternalFormat.R32F,
        ComputeTextureFormat.Rgba8 => InternalFormat.Rgba8,
        _ => InternalFormat.Rgba16F,
    };

    static SampledTexture MakeSampler(IGpuContext ctx, TextureMinFilter min, TextureMagFilter mag)
    {
        var desc = SamplerDesc.FromGl(min, mag, TextureWrapMode.ClampToEdge, TextureWrapMode.ClampToEdge, TextureWrapMode.ClampToEdge,
            false, DepthFunction.Lequal, false, 1, false, 0);
        return new SampledTexture(ctx.Samplers.Get(desc), default);
    }

    static void Fail(ComputePass pass, string what, Exception e)
    {
        pass.Fault = $"{what}: {e.Message}";
        Console.Error.WriteLine($"mod       {pass.Owner}: compute pass '{pass.Name}' is off, {what}: {e.GetType().Name}: {e.Message}");
        CodeModFaults.Tell(pass.Owner, e);
    }

    public void Dispose()
    {
        foreach (var compiled in _compiled.Values) ctx.Shaders.Dispose(compiled.Program);
        _compiled.Clear();
        DisposeTextures();
    }
}
