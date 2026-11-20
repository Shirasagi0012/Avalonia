using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;

namespace Avalonia.OpenGL;

internal sealed class CompositionGlContext : ICompositionGlContext
{
    private readonly ICompositionGpuInterop _interop;
    private readonly IOpenGlTextureSharingRenderInterfaceContextFeature? _sharingFeature;
    private readonly IGlContextExternalObjectsFeature? _externalObjects;
    private readonly List<CompositionGlTexture> _textures = new();
    private bool _disposed;

    public CompositionGlContext(Compositor compositor, IGlContext glContext, ICompositionGpuInterop interop,
        IOpenGlTextureSharingRenderInterfaceContextFeature? sharingFeature,
        IGlContextExternalObjectsFeature? externalObjects)
    {
        Compositor = compositor;
        GlContext = glContext;
        _interop = interop;
        _sharingFeature = sharingFeature;
        _externalObjects = externalObjects;
    }

    public Compositor Compositor { get; }

    public IGlContext GlContext { get; }

    public bool IsValidForInterop => !_disposed && !GlContext.IsLost && !_interop.IsLost;

    public bool IsColorFormatSupported(PlatformSurfaceColorFormat colorFormat)
    {
        Compositor.Dispatcher.VerifyAccess();
        if (_disposed)
            throw new ObjectDisposedException(nameof(ICompositionGlContext));
        if (!IsValidForInterop)
            return false;

        if (_sharingFeature != null)
            return _sharingFeature.IsSharedTextureColorFormatSupported(GlContext, colorFormat);

        if (colorFormat == PlatformSurfaceColorFormat.Unmanaged)
            return true;

        return colorFormat.Encoding == PlatformPixelEncoding.RgbaF16
            && colorFormat.ColorSpace is PlatformColorSpace.ScRgbLinear or PlatformColorSpace.Srgb
            && _externalObjects != null
            && _externalObjects
                .GetSupportedFormatsForExternalMemoryType(
                    KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle)
                .Contains(PlatformGraphicsExternalImageFormat.R16G16B16A16Float);
    }

    public ICompositionGlTexture CreateTexture(CompositionDrawingSurface surface, PixelSize size) =>
        CreateTexture(surface, size, default);

    public ICompositionGlTexture CreateTexture(CompositionDrawingSurface surface, PixelSize size,
        CompositionGlTextureOptions options)
    {
        if (surface == null)
            throw new ArgumentNullException(nameof(surface));
        Compositor.Dispatcher.VerifyAccess();
        if (_disposed)
            throw new ObjectDisposedException(nameof(ICompositionGlContext));
        if (!IsValidForInterop)
            throw new InvalidOperationException("This context is no longer valid for interop with the compositor");
        if (surface.Compositor != Compositor)
            throw new InvalidOperationException("The surface belongs to a different Compositor");
        if (size.Width < 1 || size.Height < 1)
            throw new ArgumentOutOfRangeException(nameof(size));
        if (!IsColorFormatSupported(options.ColorFormat))
            throw new NotSupportedException($"Color format {options.ColorFormat} is not supported by this context.");

        CompositionGlTexture texture = _sharingFeature != null
            ? new SharedCompositionGlTexture(this, _sharingFeature, _interop, surface, size, options.ColorFormat)
            : new ExternalImageCompositionGlTexture(this, _externalObjects!, _interop, surface, size,
                options.ColorFormat);
        _textures.Add(texture);
        return texture;
    }

    internal void OnTextureDisposed(CompositionGlTexture texture) => _textures.Remove(texture);

    public async ValueTask DisposeAsync()
    {
        Compositor.Dispatcher.VerifyAccess();
        if (_disposed)
            return;
        _disposed = true;

        foreach (var texture in _textures.ToArray())
            await texture.DisposeAsync();
        _textures.Clear();

        GlContext.Dispose();
    }
}
