using System;
using System.Collections.Generic;
using Avalonia.Metadata;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using Avalonia.Reactive;

namespace Avalonia.Rendering;

internal class PlatformRenderInterfaceContextManager : IDisposable
{
    private readonly IPlatformGraphics? _graphics;
    private bool _shuttingDown;
    private IPlatformRenderInterfaceContext? _backend;
    private OwnedDisposable<IPlatformGraphicsContext>? _gpuContext;
    private readonly IPlatformGraphicsReadyStateFeature? _readyStateFeature;
    public event Action? ContextDisposed;
    public event Action<IPlatformRenderInterfaceContext>? ContextCreated;

    public PlatformRenderInterfaceContextManager(IPlatformGraphics? graphics)
    {
        _graphics = graphics;
        _readyStateFeature = (_graphics as IPlatformGraphicsWithFeatures)
            ?.TryGetFeature<IPlatformGraphicsReadyStateFeature>();
    }

    public bool IsReady => _readyStateFeature?.IsReady ?? true;
    
    public void EnsureValidBackendContext()
    {
        if (_shuttingDown)
        {
            if (_backend == null || GpuContext?.IsLost == true)
                throw new PlatformGraphicsContextLostException();
            return;
        }
        if (!IsReady)
            throw new InvalidOperationException("Platform graphics isn't ready yet");
        
        if (_backend == null || _gpuContext?.Value.IsLost == true)
        {
            Reset();
            if (_gpuContext != null)
            {
                _gpuContext?.Dispose();
                _gpuContext = null;
            }

            if (_graphics != null)
            {
                if (_readyStateFeature?.UsesContexts != false)
                {
                    if (_graphics.UsesSharedContext)
                        _gpuContext =
                            new OwnedDisposable<IPlatformGraphicsContext>(_graphics.GetSharedContext(), false);
                    else
                        _gpuContext = new OwnedDisposable<IPlatformGraphicsContext>(_graphics.CreateContext(), true);
                }
            }

            _backend = AvaloniaLocator.Current.GetRequiredService<IPlatformRenderInterface>()
                .CreateBackendContext(_gpuContext?.Value);
            ContextCreated?.Invoke(_backend);
        }
    }

    public IPlatformRenderInterfaceContext Value
    {
        get
        {
            EnsureValidBackendContext();
            return _backend!;
        }
    }

    internal IPlatformGraphicsContext? GpuContext => _gpuContext?.Value;

    public IDisposable EnsureCurrent()
    {
        EnsureValidBackendContext();
        if (_gpuContext.HasValue)
            return _gpuContext.Value.Value.EnsureCurrent();
        return Disposable.Empty;
    }
    
    public IRenderTarget CreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces)
    {
        EnsureValidBackendContext();
        return _backend!.CreateRenderTarget(surfaces);
    }

    public bool IsReadyToCreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces)
    {
        if (_backend == null)
            return IsReady;
        return _backend.IsReadyToCreateRenderTarget(surfaces);
    }

    internal static IDisposable? BindForDisposal(IPlatformGraphicsContext? gpu)
    {
        if (gpu is not { IsLost: false })
            return null;
        try
        {
            return gpu.EnsureCurrent();
        }
        catch (PlatformGraphicsContextLostException) when (gpu.IsLost)
        {
            // A driver may first report loss while binding the context.
            return null;
        }
    }

    internal static void DisposeResource(IPlatformGraphicsContext? owner, IDisposable? resource)
    {
        if (resource == null)
            return;

        using (BindForDisposal(owner))
        {
            if (owner?.IsLost == true)
                IPlatformGraphicsContextLostResource.Abandon(resource);
            else
                resource.Dispose();
        }
    }

    public void BeginShutdown() => _shuttingDown = true;

    public void Dispose()
    {
        try
        {
            Reset();
        }
        finally
        {
            _gpuContext?.Dispose();
            _gpuContext = null;
        }
    }

    public void Reset()
    {
        var backend = _backend;
        if (backend == null)
            return;

        _backend = null;
        ContextDisposed?.Invoke();
        // A lost backend abandons its driver resources without binding the lost device.
        using var current = BindForDisposal(GpuContext);
        backend.Dispose();
    }
}
