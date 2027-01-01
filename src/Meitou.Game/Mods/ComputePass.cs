using System.Runtime.InteropServices;

namespace Meitou.Modding;

/// <summary>
/// A GPU compute pass a mod adds with <see cref="ModContext.AddComputePass"/>: a GLSL compute shader (<c>#version 450 core</c>)
/// dispatched once per frame before <see cref="PostStage.Scene"/> passes. Writes into <see cref="ComputeTexture"/> storage images
/// (<c>image2D</c> / <c>image3D</c>) that subsequent compute passes or <see cref="PostPass"/> shaders can sample.
/// </summary>
public sealed class ComputePass
{
    /// <summary>
    /// The longest <see cref="Name"/>.
    /// </summary>
    public const int MaxNameLength = 64;

    /// <summary>
    /// The longest <see cref="Glsl"/> source, in characters.
    /// </summary>
    public const int MaxSourceLength = 256 * 1024;

    /// <summary>
    /// The most compute passes one mod registers.
    /// </summary>
    public const int MaxPerMod = 16;

    /// <summary>
    /// Maximum push-constant payload size in bytes (Vulkan minimum guarantee).
    /// </summary>
    public const int MaxPushBytes = 128;

    /// <summary>
    /// Maximum workgroup count per axis in a single <see cref="ComputePassFrame.Dispatch"/> call.
    /// </summary>
    public const int MaxGroupsX = 512, MaxGroupsY = 512, MaxGroupsZ = 128;

    /// <summary>
    /// A compute pass named <paramref name="name"/> running <paramref name="glsl"/>.
    /// </summary>
    public ComputePass(string name, string glsl)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(glsl);
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength || name.Any(char.IsControl))
            throw new ArgumentException($"A compute pass's name is 1 to {MaxNameLength} characters on one line.", nameof(name));
        if (string.IsNullOrWhiteSpace(glsl) || glsl.Length > MaxSourceLength)
            throw new ArgumentException($"A compute pass's GLSL is at most {MaxSourceLength} characters.", nameof(glsl));

        Name = name;
        Glsl = glsl;
    }

    /// <summary>
    /// The pass's name (log lines and GPU debug labels).
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// The compute shader's GLSL source (<c>#version 450 core</c>).
    /// </summary>
    public string Glsl { get; }

    /// <summary>
    /// Running order among all mods' compute passes: lower first, equal in registration order.
    /// </summary>
    public int Order { get; init; }

    /// <summary>
    /// Called on the render thread each frame the pass is enabled to bind images/samplers, set push constants, and call
    /// <see cref="ComputePassFrame.Dispatch"/>. A throw disables the pass for the session (<see cref="Fault"/>).
    /// </summary>
    public Action<ComputePassFrame>? Prepare { get; init; }

    /// <summary>
    /// Whether the pass runs; set from any thread. A disabled pass costs nothing.
    /// </summary>
    public bool Enabled
    {
        get => Volatile.Read(ref _enabled);
        set => Volatile.Write(ref _enabled, value);
    }

    /// <summary>
    /// Why the game disabled the pass for the session (compile error or <see cref="Prepare"/> threw); null while healthy.
    /// </summary>
    public string? Fault { get; internal set; }

    /// <summary>
    /// The id of the mod that registered this pass (set by <see cref="ModContext.AddComputePass"/>).
    /// </summary>
    internal string Owner { get; set; } = "";

    /// <summary>
    /// Backing field for <see cref="Enabled"/>.
    /// </summary>
    bool _enabled = true;
}

/// <summary>
/// Kind of resource bound to a compute pass's set-0 slot.
/// </summary>
internal enum ComputeBindingKind
{
    StorageImage,
    ComputeSampler,
    PostSampler,
}

/// <summary>
/// One binding queued during <see cref="ComputePass.Prepare"/>.
/// </summary>
internal readonly record struct ComputeBindingEntry(uint Slot, ComputeBindingKind Kind, ComputeTexture? ComputeTex, PostTexture? PostTex);

/// <summary>
/// Frame context handed to <see cref="ComputePass.Prepare"/> on the render thread. Valid during the call only.
/// </summary>
public sealed class ComputePassFrame
{
    /// <summary>
    /// Whether the frame is currently open inside a <see cref="ComputePass.Prepare"/> callback.
    /// </summary>
    bool _open;

    /// <summary>
    /// Bindings recorded for set 0 during this <see cref="ComputePass.Prepare"/> call.
    /// </summary>
    internal readonly List<ComputeBindingEntry> Bindings = [];

    /// <summary>
    /// Push-constant bytes staged for this dispatch (up to <see cref="ComputePass.MaxPushBytes"/>).
    /// </summary>
    internal readonly byte[] PushBuffer = new byte[ComputePass.MaxPushBytes];

    /// <summary>
    /// Active byte count in <see cref="PushBuffer"/> (0 when no push constants were set).
    /// </summary>
    internal int PushLength;

    /// <summary>
    /// Dispatched workgroup counts (0 means do not dispatch this frame).
    /// </summary>
    internal uint GroupsX, GroupsY, GroupsZ;

    /// <summary>
    /// Seconds since the game started, on the real clock.
    /// </summary>
    public double Seconds { get; internal set; }

    /// <summary>
    /// Set to true to skip this pass for the current frame.
    /// </summary>
    public bool Skip { get; set; }

    /// <summary>
    /// Binds a <see cref="ComputeTexture"/> as a storage image (<c>layout(set = 0, binding = N, ...) uniform image2D/image3D</c>).
    /// </summary>
    public void BindImage(uint binding, ComputeTexture texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (!_open) return;
        SetBinding(new ComputeBindingEntry(binding, ComputeBindingKind.StorageImage, texture, null));
    }

    /// <summary>
    /// Binds a <see cref="ComputeTexture"/> as a combined image sampler (<c>layout(set = 0, binding = N) uniform sampler2D/sampler3D</c>).
    /// </summary>
    public void BindSampler(uint binding, ComputeTexture texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (!_open) return;
        SetBinding(new ComputeBindingEntry(binding, ComputeBindingKind.ComputeSampler, texture, null));
    }

    /// <summary>
    /// Binds a <see cref="PostTexture"/> as a combined 2D sampler (<c>layout(set = 0, binding = N) uniform sampler2D</c>).
    /// </summary>
    public void BindSampler(uint binding, PostTexture texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (!_open) return;
        SetBinding(new ComputeBindingEntry(binding, ComputeBindingKind.PostSampler, null, texture));
    }

    /// <summary>
    /// Copies <paramref name="value"/> into the pass's push-constant block (must be a multiple of 4 bytes, at most
    /// <see cref="ComputePass.MaxPushBytes"/>).
    /// </summary>
    public void SetPushConstants<T>(in T value) where T : unmanaged =>
        SetPushConstants(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in value, 1)));

    /// <summary>
    /// Copies <paramref name="data"/> into the pass's push-constant block (at most <see cref="ComputePass.MaxPushBytes"/> bytes).
    /// </summary>
    public void SetPushConstants(ReadOnlySpan<byte> data)
    {
        if (!_open) return;
        if (data.Length > ComputePass.MaxPushBytes)
            throw new ArgumentOutOfRangeException(nameof(data), $"Push constants are at most {ComputePass.MaxPushBytes} bytes (got {data.Length}).");

        data.CopyTo(PushBuffer);
        PushLength = data.Length;
    }

    /// <summary>
    /// Requests a compute dispatch of (<paramref name="groupsX"/>, <paramref name="groupsY"/>, <paramref name="groupsZ"/>) workgroups.
    /// </summary>
    public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1)
    {
        if (!_open) return;
        if (groupsX < 1 || groupsX > ComputePass.MaxGroupsX)
            throw new ArgumentOutOfRangeException(nameof(groupsX), $"groupsX must be 1 to {ComputePass.MaxGroupsX}.");
        if (groupsY < 1 || groupsY > ComputePass.MaxGroupsY)
            throw new ArgumentOutOfRangeException(nameof(groupsY), $"groupsY must be 1 to {ComputePass.MaxGroupsY}.");
        if (groupsZ < 1 || groupsZ > ComputePass.MaxGroupsZ)
            throw new ArgumentOutOfRangeException(nameof(groupsZ), $"groupsZ must be 1 to {ComputePass.MaxGroupsZ}.");

        GroupsX = (uint)groupsX;
        GroupsY = (uint)groupsY;
        GroupsZ = (uint)groupsZ;
    }

    /// <summary>
    /// Opens the frame before calling <see cref="ComputePass.Prepare"/>.
    /// </summary>
    internal void Open(double seconds)
    {
        _open = true;
        Seconds = seconds;
        Skip = false;
        Bindings.Clear();
        PushLength = 0;
        GroupsX = GroupsY = GroupsZ = 0;
    }

    /// <summary>
    /// Closes the frame after <see cref="ComputePass.Prepare"/> returns.
    /// </summary>
    internal void Close()
    {
        _open = false;
    }

    void SetBinding(ComputeBindingEntry entry)
    {
        for (int i = 0; i < Bindings.Count; i++)
        {
            if (Bindings[i].Slot == entry.Slot)
            {
                Bindings[i] = entry;
                return;
            }
        }

        Bindings.Add(entry);
    }
}
