namespace Meitou.Modding;

/// <summary>
/// Texel format of a mod-owned <see cref="ComputeTexture"/>.
/// </summary>
public enum ComputeTextureFormat
{
    /// <summary>
    /// Four 16-bit floating-point channels (RGBA16F; 8 bytes per texel).
    /// </summary>
    Rgba16F,
    /// <summary>
    /// Two 16-bit floating-point channels (RG16F; 4 bytes per texel).
    /// </summary>
    Rg16F,
    /// <summary>
    /// One 16-bit floating-point channel (R16F; 2 bytes per texel).
    /// </summary>
    R16F,
    /// <summary>
    /// One 32-bit floating-point channel (R32F; 4 bytes per texel).
    /// </summary>
    R32F,
    /// <summary>
    /// Four 8-bit normalised channels (RGBA8; 4 bytes per texel).
    /// </summary>
    Rgba8,
}

/// <summary>
/// A mod-owned 2D or 3D GPU texture writable by a <see cref="ComputePass"/> (<c>image2D</c> / <c>image3D</c>) and readable by
/// <see cref="ComputePass"/> or <see cref="PostPass"/> (<c>sampler2D</c> / <c>sampler3D</c>). When <see cref="Depth"/> is above 1,
/// the backend allocates a native 3D texture with hardware trilinear filtering.
/// </summary>
public sealed class ComputeTexture
{
    /// <summary>
    /// Maximum width or height in texels.
    /// </summary>
    public const int MaxSize = 2048;

    /// <summary>
    /// Maximum depth in texels for a 3D volume texture.
    /// </summary>
    public const int MaxDepth = 256;

    /// <summary>
    /// Maximum total byte size of a single compute texture (64 MiB).
    /// </summary>
    public const long MaxByteLength = 64L * 1024 * 1024;

    /// <summary>
    /// Synchronises staged CPU slice uploads between writer threads and the render thread.
    /// </summary>
    private readonly object _lock = new();

    /// <summary>
    /// Pending CPU slice uploads (slice Z -> tightly packed row-major bytes), cleared once uploaded to the GPU.
    /// </summary>
    private Dictionary<int, byte[]>? _pendingSlices;

    /// <summary>
    /// Monotonic counter bumped whenever a slice is staged with <see cref="SetSlice"/>.
    /// </summary>
    private long _version;

    /// <summary>
    /// Creates a 2D (<paramref name="depth"/> == 1) or 3D (<paramref name="depth"/> &gt; 1) GPU compute texture.
    /// </summary>
    public ComputeTexture(int width, int height, ComputeTextureFormat format = ComputeTextureFormat.Rgba16F,
        int depth = 1, PostTextureFilter filter = PostTextureFilter.Linear)
    {
        if (width < 1 || width > MaxSize)
            throw new ArgumentOutOfRangeException(nameof(width), $"Width must be 1 to {MaxSize}.");
        if (height < 1 || height > MaxSize)
            throw new ArgumentOutOfRangeException(nameof(height), $"Height must be 1 to {MaxSize}.");
        if (depth < 1 || depth > MaxDepth)
            throw new ArgumentOutOfRangeException(nameof(depth), $"Depth must be 1 to {MaxDepth}.");
        int bpp = BytesPerTexel(format);
        if (filter is not (PostTextureFilter.Linear or PostTextureFilter.Nearest))
            throw new ArgumentOutOfRangeException(nameof(filter));

        long total = (long)width * height * depth * bpp;
        if (total > MaxByteLength)
            throw new ArgumentOutOfRangeException(nameof(depth), $"Byte length {total} exceeds the {MaxByteLength} byte cap.");

        Width = width;
        Height = height;
        Depth = depth;
        Format = format;
        Filter = filter;
        SliceByteLength = width * height * bpp;
        ByteLength = total;
    }

    /// <summary>
    /// Width in texels.
    /// </summary>
    public int Width { get; }

    /// <summary>
    /// Height in texels.
    /// </summary>
    public int Height { get; }

    /// <summary>
    /// Depth in texels (1 for 2D, &gt; 1 for a native 3D volume texture).
    /// </summary>
    public int Depth { get; }

    /// <summary>
    /// Whether this texture is a native 3D volume (<see cref="Depth"/> &gt; 1).
    /// </summary>
    public bool Is3D => Depth > 1;

    /// <summary>
    /// Texel format.
    /// </summary>
    public ComputeTextureFormat Format { get; }

    /// <summary>
    /// Sampling filter when bound as a sampler.
    /// </summary>
    public PostTextureFilter Filter { get; }

    /// <summary>
    /// Byte length of one 2D XY slice (<see cref="SetSlice"/>).
    /// </summary>
    public int SliceByteLength { get; }

    /// <summary>
    /// Total GPU byte length of level 0.
    /// </summary>
    public long ByteLength { get; }

    /// <summary>
    /// Monotonic version bumped whenever <see cref="SetSlice"/> stages new data.
    /// </summary>
    internal long Version
    {
        get { lock (_lock) return _version; }
    }

    /// <summary>
    /// Stages initial or updated CPU texels for slice <paramref name="z"/> (0 for 2D textures; 0..<see cref="Depth"/>-1 for 3D); uploaded
    /// before the next frame's compute dispatch. Thread-safe.
    /// </summary>
    public void SetSlice(int z, ReadOnlySpan<byte> data)
    {
        if (z < 0 || z >= Depth)
            throw new ArgumentOutOfRangeException(nameof(z), $"Slice z must be 0 to {Depth - 1}.");
        if (data.Length != SliceByteLength)
            throw new ArgumentException($"Expected {SliceByteLength} bytes for {Width}x{Height} {Format} slice, got {data.Length}.", nameof(data));

        lock (_lock)
        {
            _pendingSlices ??= [];
            if (!_pendingSlices.TryGetValue(z, out var buf))
                _pendingSlices[z] = buf = new byte[SliceByteLength];
            data.CopyTo(buf);
            _version++;
        }
    }

    /// <summary>
    /// Drains any pending CPU slice uploads to <paramref name="upload"/> on the render thread and updates <paramref name="uploadedVersion"/>.
    /// </summary>
    internal void DrainUploads(ref long uploadedVersion, Action<int, ReadOnlySpan<byte>> upload)
    {
        lock (_lock)
        {
            if (_pendingSlices is null || _pendingSlices.Count == 0)
            {
                uploadedVersion = _version;
                return;
            }

            foreach (var (z, buf) in _pendingSlices) upload(z, buf);
            _pendingSlices.Clear();
            uploadedVersion = _version;
        }
    }

    /// <summary>
    /// Bytes per texel of <paramref name="format"/>.
    /// </summary>
    static int BytesPerTexel(ComputeTextureFormat format) => format switch
    {
        ComputeTextureFormat.Rgba16F => 8,
        ComputeTextureFormat.Rg16F => 4,
        ComputeTextureFormat.R16F => 2,
        ComputeTextureFormat.R32F => 4,
        ComputeTextureFormat.Rgba8 => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };
}
