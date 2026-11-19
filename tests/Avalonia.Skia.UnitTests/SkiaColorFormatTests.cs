using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Skia;
using SkiaSharp;
using Xunit;

namespace Avalonia.Skia.UnitTests;

public class SkiaColorFormatTests
{
    private static readonly PlatformSurfaceColorFormat s_scRgb =
        new(PlatformPixelEncoding.RgbaF16, PlatformColorSpace.ScRgbLinear);

    [Fact]
    public void Reference_White_Scale_Is_Independent_Of_Nits_And_Platform()
    {
        var volume = new PlatformSurfaceColorVolume { ReferenceWhiteScale = 2.5 };

        Assert.Equal(2.5, SkiaColorFormat.GetReferenceWhiteScale(s_scRgb, volume));
    }

    [Fact]
    public unsafe void ScRgb_Color_Conversion_Emits_Adjusted_Reference_White()
    {
        var volume = new PlatformSurfaceColorVolume { ReferenceWhiteScale = 2.5 };
        var destinationColorSpace = s_scRgb.ToSkColorSpace(volume);
        var imageInfo = new SKImageInfo(
            1, 1, SKColorType.RgbaF16, SKAlphaType.Premul, destinationColorSpace);

        using var surface = SKSurface.Create(imageInfo);
        using var sourceColorSpace = SKColorSpace.CreateSrgbLinear();
        using var shader = SKShader.CreateColor(new SKColorF(1, 1, 1, 1), sourceColorSpace);
        using var paint = new SKPaint { Shader = shader };
        surface.Canvas.DrawRect(SKRect.Create(1, 1), paint);

        var pixels = new float[4];
        var readInfo = new SKImageInfo(
            1, 1, SKColorType.RgbaF32, SKAlphaType.Premul, destinationColorSpace);
        fixed (float* buffer = pixels)
        {
            Assert.True(surface.ReadPixels(readInfo, (nint)buffer, readInfo.RowBytes, 0, 0));
        }

        Assert.Equal(2.5f, pixels[0], 2);
        Assert.Equal(2.5f, pixels[1], 2);
        Assert.Equal(2.5f, pixels[2], 2);
        Assert.Equal(1, pixels[3], 2);
    }

    [Fact]
    public unsafe void Untagged_Offscreen_Content_Is_Adjusted_When_Composited()
    {
        using var source = SKSurface.Create(new SKImageInfo(1, 1, SKColorType.Rgba8888));
        source.Canvas.Clear(SKColors.White);
        using var image = source.Snapshot();

        var volume = new PlatformSurfaceColorVolume { ReferenceWhiteScale = 2.5 };
        var destinationColorSpace = s_scRgb.ToSkColorSpace(volume);
        using var destination = SKSurface.Create(new SKImageInfo(
            1, 1, SKColorType.RgbaF16, SKAlphaType.Premul, destinationColorSpace));
        destination.Canvas.DrawImage(image, 0, 0);

        var pixels = new float[4];
        var readInfo = new SKImageInfo(
            1, 1, SKColorType.RgbaF32, SKAlphaType.Premul, destinationColorSpace);
        fixed (float* buffer = pixels)
        {
            Assert.True(destination.ReadPixels(readInfo, (nint)buffer, readInfo.RowBytes, 0, 0));
        }

        Assert.Equal(2.5f, pixels[0], 2);
        Assert.Equal(2.5f, pixels[1], 2);
        Assert.Equal(2.5f, pixels[2], 2);
    }

    [Theory]
    [InlineData(PlatformPixelEncoding.RgbaF16, PlatformColorSpace.ScRgbLinear, 2.5f, 0.54f, 10f, 5.50f, 0.025f)]
    // PQ code values for approximately 203, 43.8, 812 and 447 nits, using 203-nit SDR white.
    [InlineData(PlatformPixelEncoding.RgbaF16, PlatformColorSpace.Rec2020Pq, 0.581f, 0.428f, 0.729f, 0.665f, 0.002f)]
    [InlineData(PlatformPixelEncoding.Rgba1010102, PlatformColorSpace.Rec2020Pq, 0.581f, 0.428f, 0.729f, 0.665f, 0.002f)]
    public void Extended_Srgb_Layer_Preserves_Sdr_Blending_And_Converts_At_Presentation(
        PlatformPixelEncoding encoding, PlatformColorSpace colorSpace,
        float white, float blendedWhite, float peak, float blendedPeak, float tolerance)
    {
        var format = new PlatformSurfaceColorFormat(encoding, colorSpace);
        var outputVolume = colorSpace == PlatformColorSpace.ScRgbLinear
            ? new PlatformSurfaceColorVolume(SurfaceNitsPerUnit: 80) { ReferenceWhiteScale = 2.5 }
            : new PlatformSurfaceColorVolume(Transfer: PlatformTransferFunction.Pq) { ReferenceWhiteScale = 1 };
        var outputColorSpace = format.ToSkColorSpace(outputVolume);
        using var output = SKSurface.Create(new SKImageInfo(4, 1, format.ToSkColorType(SKColorType.Rgba8888),
            SKAlphaType.Premul, outputColorSpace));
        using var outputContext = new DrawingContextImpl(new DrawingContextImpl.CreateInfo
        {
            Surface = output,
            Dpi = new Vector(96, 96),
            ColorFormat = format,
            PreferredColorVolume = outputVolume
        });
        using var layer = outputContext.CreateLayer(new PixelSize(4, 1));

        using (var context = (DrawingContextImpl)layer.CreateDrawingContext())
        {
            var feature = (ISkiaSharpApiLeaseFeature)context.GetFeature(typeof(ISkiaSharpApiLeaseFeature))!;
            using (var lease = feature.Lease())
            {
                Assert.Equal(new PlatformSurfaceColorFormat(PlatformPixelEncoding.RgbaF16, PlatformColorSpace.Srgb),
                    lease.ColorFormat);
                Assert.True(lease.ColorFormat.IsExtendedRange);
                Assert.Equal(outputVolume with { ReferenceWhiteScale = 1, SurfaceNitsPerUnit = null },
                    lease.PreferredColorVolume);
            }

            context.Clear(Colors.Black);
            context.DrawRectangle(Brushes.White, null, new RoundedRect(new Rect(0, 0, 1, 1)));
            var halfWhite = new SolidColorBrush(Color.FromArgb(128, 255, 255, 255));
            context.DrawRectangle(halfWhite, null, new RoundedRect(new Rect(1, 0, 1, 1)));

            // Use two equal gradient stops to produce a constant above-white color without clamping.
            using var linearSrgb = SKColorSpace.CreateSrgbLinear();
            var highlight = new SKColorF(4, 4, 4, 1);
            using var shader = SKShader.CreateLinearGradient(
                new SKPoint(2, 0), new SKPoint(4, 0), [highlight, highlight], linearSrgb, [0f, 1f],
                SKShaderTileMode.Clamp);
            using var paint = new SKPaint { Shader = shader };
            context.Canvas.DrawRect(SKRect.Create(2, 0, 2, 1), paint);
            context.DrawRectangle(halfWhite, null, new RoundedRect(new Rect(3, 0, 1, 1)));

            using var srgb = SKColorSpace.CreateSrgb();
            Assert.InRange(ReadRed(context.Surface!, srgb, 1), 0.501f, 0.503f);
            Assert.InRange(ReadRed(context.Surface!, srgb, 3), 1.409f, 1.412f);
        }

        outputContext.Clear(Colors.Transparent);
        layer.Blit(outputContext);

        Assert.InRange(ReadRed(output, outputColorSpace, 0), white - tolerance, white + tolerance);
        Assert.InRange(ReadRed(output, outputColorSpace, 1), blendedWhite - tolerance, blendedWhite + tolerance);
        Assert.InRange(ReadRed(output, outputColorSpace, 2), peak - tolerance, peak + tolerance);
        Assert.InRange(ReadRed(output, outputColorSpace, 3), blendedPeak - tolerance, blendedPeak + tolerance);
    }

    private static unsafe float ReadRed(SKSurface surface, SKColorSpace? colorSpace, int x)
    {
        var info = new SKImageInfo(1, 1, SKColorType.RgbaF32, SKAlphaType.Premul, colorSpace);
        var pixel = stackalloc float[4];
        Assert.True(surface.ReadPixels(info, (nint)pixel, info.RowBytes, x, 0));
        return pixel[0];
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Invalid_White_Scale_Uses_Sdr_Drawing_Scale(double? scale)
    {
        var volume = new PlatformSurfaceColorVolume { ReferenceWhiteScale = scale };
        Assert.Equal(1, SkiaColorFormat.GetReferenceWhiteScale(s_scRgb, volume));
    }
}
