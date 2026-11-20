using Avalonia.Metadata;
using Avalonia.Platform;

namespace Avalonia.OpenGL;

/// <summary>
/// Options for creating an <see cref="ICompositionGlTexture"/> via <see cref="ICompositionGlContext.CreateTexture(Rendering.Composition.CompositionDrawingSurface, PixelSize, CompositionGlTextureOptions)"/>.
/// </summary>
[Unstable]
public readonly record struct CompositionGlTextureOptions
{
    /// <summary>
    /// The requested pixel encoding and color space for the texture.
    /// Defaults to <see cref="PlatformSurfaceColorFormat.Unmanaged"/>.
    /// </summary>
    public PlatformSurfaceColorFormat ColorFormat { get; init; }
}
