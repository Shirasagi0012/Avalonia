using System;
using System.Collections.Generic;
using Avalonia.Platform;
using Avalonia.Utilities;

namespace Avalonia.Rendering.Composition.Server;

internal partial class ServerCompositor
{
    // PublicFeatures is the backend's read-only, any-thread feature snapshot.
    private volatile IPlatformRenderInterfaceContext? _publishedContext;

    void RT_OnContextCreated(IPlatformRenderInterfaceContext context) => _publishedContext = context;

    void RT_OnContextDisposed() => _publishedContext = null;

    public IPlatformRenderInterfaceContext? PublishedContext => _publishedContext;

    public IBitmapImpl CreateCompositionVisualSnapshot(ServerCompositionVisual visual,
        double scaling, bool renderChildren)
    {
        using (RenderInterface.EnsureCurrent())
        {
            var pixelSize = PixelSize.FromSize(new Size(visual.Size.X, visual.Size.Y), scaling);
            
            var scaleTransform = Matrix.CreateScale(scaling, scaling);
            var invertRootTransform = visual.CombinedTransformMatrix.Invert();

            IDrawingContextLayerImpl? target = null;
            try
            {
                target = RenderInterface.Value.CreateOffscreenRenderTarget(pixelSize, new(scaling, scaling), true);
                using (var canvas = target.CreateDrawingContext())
                {
                    canvas.Transform = scaleTransform;
                    visual.Render(canvas, LtrbRect.Infinite, null, renderChildren);
                }

                if (target is IDrawingContextLayerWithRenderContextAffinityImpl affined
                    && affined.HasRenderContextAffinity)
                    return affined.CreateNonAffinedSnapshot();
                
                // We are returning the original target, so prevent it from being disposed
                var rv = target;
                target = null;
                return rv;
            }
            finally
            {
                target?.Dispose();
            }
        }
    }

    public void ResetAllGpuResources()
    {
        foreach (var target in _activeTargets)
            target.ResetRenderTarget();
        RenderInterface.Reset();
    }
    
    public void InvalidateAllCompositionTargets()
    {
        foreach (var target in _activeTargets)
            target.RequestFullRedraw();
    }
}
