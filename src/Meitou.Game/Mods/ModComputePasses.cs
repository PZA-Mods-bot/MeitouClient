namespace Meitou.Modding;

/// <summary>
/// The code mods' compute passes (<see cref="ModContext.AddComputePass"/>), in running order: by <see cref="ComputePass.Order"/>,
/// then by registration. Committed on the boot worker when a mod's <see cref="IMod.Initialize"/> returns; read on the render thread.
/// </summary>
internal sealed class ModComputePasses
{
    /// <summary>
    /// The passes in running order; replaced whole when a mod's are committed.
    /// </summary>
    volatile ComputePass[] _passes = [];

    /// <summary>
    /// Every mod's compute passes, in running order.
    /// </summary>
    public IReadOnlyList<ComputePass> All => _passes;

    /// <summary>
    /// Adds one mod's compute passes after those of the same order already registered.
    /// </summary>
    public void Add(IReadOnlyList<ComputePass> passes)
    {
        if (passes.Count == 0) return;
        _passes = [.. _passes.Concat(passes).OrderBy(p => p.Order)];
    }
}
