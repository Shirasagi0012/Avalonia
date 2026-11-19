using System;
using System.Collections.Generic;
using Avalonia.Platform;
using SkiaSharp;

namespace Avalonia.Skia;

/// <summary>
/// Maps Avalonia's platform-level surface color formats onto Skia color types and color spaces.
/// </summary>
internal static class SkiaColorFormat
{
    // SKColorSpace wraps a ref-counted native object, so the well-known ones are created once.
    private static readonly SKColorSpace s_srgb = SKColorSpace.CreateSrgb();
    private static readonly SKColorSpace s_srgbLinear = SKColorSpace.CreateSrgbLinear();

    private static readonly SKColorSpace s_displayP3 =
        SKColorSpace.CreateRgb(SKColorSpaceTransferFn.TwoDotTwo, SKColorSpaceXyz.DisplayP3);

    private static readonly SKColorSpace s_rec2020 =
        SKColorSpace.CreateRgb(SKColorSpaceTransferFn.TwoDotTwo, SKColorSpaceXyz.Rec2020);

    private static readonly SKColorSpace s_rec2020Pq = CreateRec2020PqColorSpace();

    private static readonly Dictionary<double, SKColorSpace> s_scaledScRgb = new();

    private static SKColorSpace CreateRec2020PqColorSpace()
    {
        const float pqPeakNits = 10000;
        const float referenceWhiteNits = 203;

        // Skia m119's PQ curve decodes into units of 10,000 nits. Scale its numerator so the
        // decoded result is in units of the Wayland PQ reference white instead.
        var transfer = SKColorSpaceTransferFn.Pq;
        var numeratorScale = MathF.Pow(pqPeakNits / referenceWhiteNits, 1 / transfer.F);
        transfer.A *= numeratorScale;
        transfer.B *= numeratorScale;
        return SKColorSpace.CreateRgb(transfer, SKColorSpaceXyz.Rec2020);
    }

    /// <summary>
    /// Returns the Skia color space for the given platform color space, or null for
    /// <see cref="PlatformColorSpace.Unmanaged"/>, which puts Skia in its legacy, non color managed mode.
    /// </summary>
    public static SKColorSpace? ToSkColorSpace(this PlatformColorSpace colorSpace) => colorSpace switch
    {
        PlatformColorSpace.Srgb => s_srgb,
        PlatformColorSpace.DisplayP3 => s_displayP3,
        PlatformColorSpace.Rec2020 => s_rec2020,
        PlatformColorSpace.ScRgbLinear => s_srgbLinear,
        PlatformColorSpace.Rec2020Pq => s_rec2020Pq,
        _ => null
    };

    /// <summary>
    /// Returns the Skia color type for the given pixel encoding.
    /// </summary>
    /// <param name="encoding">The requested pixel encoding.</param>
    /// <param name="platformDefault">
    /// The color type to use for <see cref="PlatformPixelEncoding.Default"/>. This differs per backend
    /// (Rgba8888 for OpenGL, Bgra8888 for Metal, the CPU-native order for offscreen surfaces).
    /// </param>
    public static SKColorType ToSkColorType(this PlatformPixelEncoding encoding, SKColorType platformDefault) =>
        encoding switch
        {
            PlatformPixelEncoding.Rgba1010102 => SKColorType.Rgba1010102,
            PlatformPixelEncoding.RgbaF16 => SKColorType.RgbaF16,
            _ => platformDefault
        };

    public static SKColorType ToSkColorType(this PlatformSurfaceColorFormat format, SKColorType platformDefault) =>
        format.Encoding.ToSkColorType(platformDefault);

    public static SKColorSpace? ToSkColorSpace(this PlatformSurfaceColorFormat format) =>
        format.ColorSpace.ToSkColorSpace();

    /// <summary>
    /// Returns the logical color space used while drawing a frame, scaled to the surface's
    /// reported diffuse white. Unknown mappings retain the standard SDR drawing scale.
    /// </summary>
    public static SKColorSpace? ToSkColorSpace(this PlatformSurfaceColorFormat format,
        PlatformSurfaceColorVolume? colorVolume)
    {
        var scale = GetReferenceWhiteScale(format, colorVolume);
        if (Math.Abs(scale - 1.0) < 0.000001)
            return format.ToSkColorSpace();

        lock (s_scaledScRgb)
        {
            if (s_scaledScRgb.TryGetValue(scale, out var cached))
                return cached;

            var values = SKColorSpaceXyz.Srgb.Values;
            for (var i = 0; i < values.Length; i++)
                values[i] /= (float)scale;

            var result = SKColorSpace.CreateRgb(
                SKColorSpaceTransferFn.Linear, new SKColorSpaceXyz(values));
            s_scaledScRgb.Add(scale, result);
            return result;
        }
    }

    internal static double GetReferenceWhiteScale(PlatformSurfaceColorFormat format,
        PlatformSurfaceColorVolume? colorVolume)
    {
        return format.ColorSpace == PlatformColorSpace.ScRgbLinear &&
            colorVolume?.ReferenceWhiteScale is > 0 and var scale && double.IsFinite(scale)
            ? scale : 1.0;
    }
}
