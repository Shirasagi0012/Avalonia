using System;
using Avalonia.OpenGL.Egl;
using Avalonia.Platform;
using Xunit;
using static Avalonia.OpenGL.GlConsts;
using ImageFormat = Avalonia.Platform.PlatformGraphicsExternalImageFormat;

namespace Avalonia.Skia.UnitTests;

public class EglDmaBufTests
{
    [Theory]
    [InlineData(ImageFormat.R16G16B16A16Float, 0x48344241u, GL_RGBA16F)] // AB4H
    [InlineData(ImageFormat.R8G8B8A8UNorm, 0x34324241u, GL_RGBA8)] // AB24
    [InlineData(ImageFormat.B8G8R8A8UNorm, 0x34325241u, GL_RGBA8)] // AR24
    public void Reports_The_Imported_Texture_Format(ImageFormat format, uint fourcc, int expected)
    {
        var pair = new PlatformGraphicsDrmFormat(fourcc, PlatformGraphicsExternalImageDmaBufProperties.DrmModifierInvalid);
        Assert.Equal(expected, EglExternalObjectsFeature.GetDmaBufInternalFormat(format, pair, false, null));
    }

    [Theory]
    [InlineData(ImageFormat.R16G16B16A16Float, 0x34324241u)] // AB24
    [InlineData(ImageFormat.R16G16B16A16Float, 0x38344241u)] // AB48, integer channels
    [InlineData(ImageFormat.R8G8B8A8UNorm, 0x48344241u)] // AB4H
    public void Rejects_Inconsistent_Fp16_Descriptions(ImageFormat format, uint fourcc)
    {
        var pair = new PlatformGraphicsDrmFormat(fourcc, 0);
        Assert.Throws<ArgumentException>(() => EglExternalObjectsFeature.GetDmaBufInternalFormat(format, pair, true, [pair]));
    }

    [Fact]
    public void Explicit_Fp16_Layout_Requires_Modifier_Support_And_Matching_Pair_When_Enumerated()
    {
        var pair = new PlatformGraphicsDrmFormat(0x48344241, 0);
        var format = ImageFormat.R16G16B16A16Float;

        Assert.Equal(GL_RGBA16F, EglExternalObjectsFeature.GetDmaBufInternalFormat(format, pair, true, [pair]));
        Assert.Equal(GL_RGBA16F, EglExternalObjectsFeature.GetDmaBufInternalFormat(format, pair, true, null));
        Assert.Throws<NotSupportedException>(() => EglExternalObjectsFeature.GetDmaBufInternalFormat(format, pair, false, null));
        Assert.Throws<NotSupportedException>(() => EglExternalObjectsFeature.GetDmaBufInternalFormat(format, pair, true,
            [pair with { Modifier = 1 }, new(0x34324241, pair.Modifier)]));
    }
}
