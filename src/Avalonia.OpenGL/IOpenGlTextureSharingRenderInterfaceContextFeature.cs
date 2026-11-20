using System;
using System.Collections.Generic;
using Avalonia.Metadata;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;

namespace Avalonia.OpenGL
{
    public interface IOpenGlTextureSharingRenderInterfaceContextFeature
    {
        bool CanCreateSharedContext { get; }
        IGlContext? CreateSharedContext(IEnumerable<GlVersion>? preferredVersions = null);
        ICompositionImportableOpenGlSharedTexture CreateSharedTextureForComposition(IGlContext context, PixelSize size);

        [Unstable]
        bool IsSharedTextureColorFormatSupported(IGlContext context, PlatformSurfaceColorFormat colorFormat) =>
            colorFormat == PlatformSurfaceColorFormat.Unmanaged;

        [Unstable]
        ICompositionImportableOpenGlSharedTexture CreateSharedTextureForComposition(
            IGlContext context, PixelSize size, PlatformSurfaceColorFormat colorFormat)
        {
            if (colorFormat != PlatformSurfaceColorFormat.Unmanaged)
                throw new NotSupportedException($"Color format {colorFormat} is not supported.");
            return CreateSharedTextureForComposition(context, size);
        }
    }

    public interface ICompositionImportableOpenGlSharedTexture : ICompositionImportableSharedGpuContextImage
    {
        int TextureId { get; }
        int InternalFormat { get; }
        PixelSize Size { get; }

        [Unstable]
        PlatformSurfaceColorFormat ColorFormat => PlatformSurfaceColorFormat.Unmanaged;
    }
}
