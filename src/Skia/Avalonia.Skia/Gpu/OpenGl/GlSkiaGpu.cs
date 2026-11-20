using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Logging;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Surfaces;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using SkiaSharp;
using static Avalonia.OpenGL.GlConsts;

namespace Avalonia.Skia
{
    internal class GlSkiaGpu : ISkiaGpu, IOpenGlTextureSharingRenderInterfaceContextFeature
    {
        private readonly GRContext _grContext;
        private readonly IGlContext _glContext;
        public GRContext GrContext => _grContext;
        public IGlContext GlContext => _glContext;
        private readonly List<Action> _postDisposeCallbacks = new();
        private readonly bool _supportsFp16SharedTextures;
        private readonly ConditionalWeakTable<IGlContext, StrongBox<bool>> _fp16ContextSupportCache = new();
        private bool? _canCreateSurfaces;
        private readonly IExternalObjectsRenderInterfaceContextFeature? _externalObjectsFeature;

        public GlSkiaGpu(IGlContext context, long? maxResourceBytes, bool? useStencilBuffers)
        {
            _glContext = context;
            using (_glContext.EnsureCurrent())
            {
                GRGlInterface iface;

                if (context.TryGetFeature<IGlSkiaSpecificOptionsFeature>() is { } skiaOptions &&
                    skiaOptions.UseNativeSkiaGrGlInterface)
                {
                    iface = GRGlInterface.Create();
                }
                else
                    iface = context.Version.Type == GlProfileType.OpenGL
                        ? GRGlInterface.CreateOpenGl(proc => context.GlInterface.GetProcAddress(proc))
                        : GRGlInterface.CreateGles(proc => context.GlInterface.GetProcAddress(proc));
                
                using(iface)
                {
                    var avoidStencilBuffers = SkiaOptions.ShouldAvoidStencilBuffers(useStencilBuffers);
                    _grContext = GRContext.CreateGl(iface, new GRContextOptions { AvoidStencilBuffers = avoidStencilBuffers });
                    if (maxResourceBytes.HasValue)
                    {
                        _grContext.SetResourceCacheLimit(maxResourceBytes.Value);
                    }
                }

                context.TryGetFeature<IGlContextExternalObjectsFeature>(out var externalObjects);
                _externalObjectsFeature = new GlSkiaExternalObjectsFeature(this, externalObjects);
                _supportsFp16SharedTextures = CheckFp16ColorBufferSupport(context);
            }
        }

        private class SurfaceWrapper : IGlPlatformSurface
        {
            private readonly IPlatformRenderSurface _surface;

            public SurfaceWrapper(IPlatformRenderSurface surface)
            {
                _surface = surface;
            }

            public bool IsReady => _surface.IsReady;

            public IGlPlatformSurfaceRenderTarget CreateGlRenderTarget(IGlContext context)
            {
                var feature = context.TryGetFeature<IGlPlatformSurfaceRenderTargetFactory>()!;
                return feature.CreateRenderTarget(context, _surface);
            }
        }

        public ISkiaGpuRenderTarget? TryCreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces)
        {
            var customRenderTargetFactory = _glContext.TryGetFeature<IGlPlatformSurfaceRenderTargetFactory>();
            foreach (var surface in surfaces)
            {
                if (customRenderTargetFactory?.CanRenderToSurface(_glContext, surface) == true)
                {
                    return new GlRenderTarget(_grContext, _glContext, new SurfaceWrapper(surface));
                }
                if (surface is IGlPlatformSurface glSurface)
                {
                    return new GlRenderTarget(_grContext, _glContext, glSurface);
                }
            }

            return null;
        }

        public bool IsReadyToCreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces)
        {
            var customRenderTargetFactory = _glContext.TryGetFeature<IGlPlatformSurfaceRenderTargetFactory>();
            foreach (var surface in surfaces)
            {
                if (customRenderTargetFactory?.CanRenderToSurface(_glContext, surface) == true
                    || surface is IGlPlatformSurface)
                {
                    return surface.IsReady;
                }
            }

            return false;
        }

        public ISkiaSurface? TryCreateSurface(PixelSize size, ISkiaGpuRenderSession? session)
        {
            // Only windows platform needs our FBO trickery
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return null;

            // Blit feature requires glBlitFramebuffer
            if (!_glContext.GlInterface.IsBlitFramebufferAvailable)
                return null;
            
            size = new PixelSize(Math.Max(size.Width, 1), Math.Max(size.Height, 1));
            if (_canCreateSurfaces == false)
                return null;
            try
            {
                var surface = new FboSkiaSurface(this, _grContext, _glContext, size, 
                    session?.SurfaceOrigin ?? GRSurfaceOrigin.TopLeft, session?.ColorFormat ?? default,
                    session?.PreferredColorVolume);
                _canCreateSurfaces = true;
                return surface;
            }
            catch (Exception)
            {
                Logger.TryGet(LogEventLevel.Error, "OpenGL")
                    ?.Log(this, "Unable to create a Skia-compatible FBO manually");
                _canCreateSurfaces ??= false;
                return null;
            }
        }

        public bool CanCreateSharedContext => _glContext.CanCreateSharedContext;

        public IGlContext? CreateSharedContext(IEnumerable<GlVersion>? preferredVersions = null) =>
            _glContext.CreateSharedContext(preferredVersions);

        private static bool CheckFp16ColorBufferSupport(IGlContext context)
        {
            if (context.Version.Type == GlProfileType.OpenGL)
            {
                if (context.Version.Major >= 3)
                    return true;

                var extensions = context.GlInterface.GetExtensions();
                return extensions.Contains("GL_ARB_texture_float")
                    && extensions.Contains("GL_ARB_color_buffer_float");
            }

            if (context.Version.Type == GlProfileType.OpenGLES && context.Version.Major >= 3)
            {
                var extensions = context.GlInterface.GetExtensions();
                return extensions.Contains("GL_EXT_color_buffer_float")
                    || extensions.Contains("GL_EXT_color_buffer_half_float");
            }

            return false;
        }

        private bool IsFp16ColorBufferSupported(IGlContext context)
        {
            if (!_supportsFp16SharedTextures || context.IsLost)
                return false;

            if (_fp16ContextSupportCache.TryGetValue(context, out var cached))
                return cached.Value;

            bool supported;
            using (context.EnsureCurrent())
                supported = CheckFp16ColorBufferSupport(context);

            _fp16ContextSupportCache.AddOrUpdate(context, new StrongBox<bool>(supported));
            return supported;
        }

        public bool IsSharedTextureColorFormatSupported(IGlContext context, PlatformSurfaceColorFormat colorFormat)
        {
            if (!context.IsSharedWith(_glContext) || context.IsLost)
                return false;

            if (colorFormat == PlatformSurfaceColorFormat.Unmanaged ||
                (colorFormat.Encoding == PlatformPixelEncoding.Default &&
                 colorFormat.ColorSpace == PlatformColorSpace.Srgb))
                return true;

            if (colorFormat.Encoding == PlatformPixelEncoding.RgbaF16 &&
                colorFormat.ColorSpace is PlatformColorSpace.ScRgbLinear or PlatformColorSpace.Srgb)
                return IsFp16ColorBufferSupported(context);

            return false;
        }

        public ICompositionImportableOpenGlSharedTexture CreateSharedTextureForComposition(IGlContext context, PixelSize size) =>
            CreateSharedTextureForComposition(context, size, PlatformSurfaceColorFormat.Unmanaged);

        public ICompositionImportableOpenGlSharedTexture CreateSharedTextureForComposition(
            IGlContext context, PixelSize size, PlatformSurfaceColorFormat colorFormat)
        {
            if (!context.IsSharedWith(_glContext))
                throw new InvalidOperationException("Contexts do not belong to the same share group");
            if (!IsSharedTextureColorFormatSupported(context, colorFormat))
                throw new NotSupportedException($"Color format {colorFormat} is not supported for shared composition textures.");
            
            using (context.EnsureCurrent())
            {
                var gl = context.GlInterface;
                gl.GetIntegerv(GL_TEXTURE_BINDING_2D, out int oldTexture);
                var tex = gl.GenTexture();

                var isFp16 = colorFormat.Encoding == PlatformPixelEncoding.RgbaF16;
                var format = isFp16
                    ? GL_RGBA16F
                    : context.Version.Type == GlProfileType.OpenGLES && context.Version.Major == 2
                        ? GL_RGBA
                        : GL_RGBA8;
                var pixelType = isFp16 ? GL_HALF_FLOAT : GL_UNSIGNED_BYTE;
                
                gl.BindTexture(GL_TEXTURE_2D, tex);
                gl.TexImage2D(GL_TEXTURE_2D, 0,
                    format, size.Width, size.Height,
                    0, GL_RGBA, pixelType, IntPtr.Zero);

                gl.TexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
                gl.TexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
                gl.BindTexture(GL_TEXTURE_2D, oldTexture);
                
                return new GlSkiaSharedTextureForComposition(context, tex, format, size, colorFormat);
            }
        }

        public void Dispose()
        {
            if (_glContext.IsLost)
                _grContext.AbandonContext();
            else
                _grContext.AbandonContext(true);
            _grContext.Dispose();
            
            lock(_postDisposeCallbacks)
                foreach (var cb in _postDisposeCallbacks)
                    cb();
        }

        public bool IsLost => _glContext.IsLost;
        public IDisposable EnsureCurrent() => _glContext.EnsureCurrent();
        public IPlatformGraphicsContext? PlatformGraphicsContext => _glContext;
        public IScopedResource<GRContext> TryGetGrContext() =>
            ScopedResource<GRContext>.Create(GrContext, EnsureCurrent().Dispose);

        public object? TryGetFeature(Type featureType)
        {
            if (featureType == typeof(IOpenGlTextureSharingRenderInterfaceContextFeature))
                return this;
            if (featureType == typeof(IExternalObjectsRenderInterfaceContextFeature))
                return _externalObjectsFeature;
            if (featureType == typeof(IExternalObjectsHandleWrapRenderInterfaceContextFeature))
                return _glContext.TryGetFeature(featureType);
            return null;
        }
        
        public void AddPostDispose(Action dispose)
        {
            lock (_postDisposeCallbacks)
                _postDisposeCallbacks.Add(dispose);
        }
    }
}
