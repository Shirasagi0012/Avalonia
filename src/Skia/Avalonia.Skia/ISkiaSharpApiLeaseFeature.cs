using System;
using Avalonia.Metadata;
using Avalonia.Platform;
using SkiaSharp;

namespace Avalonia.Skia;

[Unstable]
public interface ISkiaSharpApiLeaseFeature
{
    public ISkiaSharpApiLease Lease();
}

[Unstable]
public interface ISkiaSharpApiLease : IDisposable
{
    SKCanvas SkCanvas { get; }
    GRContext? GrContext { get; }
    SKSurface? SkSurface { get; }
    double CurrentOpacity { get; }
    ISkiaSharpPlatformGraphicsApiLease? TryLeasePlatformGraphicsApi();

    /// <summary>
    /// The pixel encoding and color space of the surface being drawn into. HDR window composition
    /// uses <see cref="PlatformPixelEncoding.RgbaF16"/> with <see cref="PlatformColorSpace.Srgb"/>,
    /// even when the platform presents in linear scRGB or PQ. Inspect this format before writing
    /// raw pixels or choosing a tone-mapping policy.
    /// </summary>
    PlatformSurfaceColorFormat ColorFormat => default;

    /// <summary>
    /// The destination color space for Skia drawing, or null for an unmanaged surface.
    /// Tag images and shaders with their source color space so Skia can convert them to this space.
    /// </summary>
    SKColorSpace? SkColorSpace => null;

    /// <summary>
    /// The frame's color-volume snapshot, or null if unavailable. In the extended sRGB composition
    /// layer, SDR reference white is 1 and <see cref="PlatformSurfaceColorVolume.SurfaceNitsPerUnit"/>
    /// is null. The snapshot retains the platform's presentation information, including headroom,
    /// tone mapping and native transfer. Use <see cref="ColorFormat"/> for the drawing transfer function.
    /// </summary>
    PlatformSurfaceColorVolume? PreferredColorVolume => null;
}

[Unstable]
public interface ISkiaSharpPlatformGraphicsApiLease : IDisposable
{
    IPlatformGraphicsContext Context { get; }
}
