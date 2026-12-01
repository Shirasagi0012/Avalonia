using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Layout;
using Avalonia.Rendering;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Transport;
using Avalonia.Threading;

namespace Avalonia.Media;

internal partial class MediaContext : ICompositorScheduler
{
    private DispatcherOperation? _nextRenderOp;
    private DispatcherOperation? _inputMarkerOp;
    private TimeSpan _inputMarkerAddedAt;
    private bool _isRendering;
    private bool _animationsAreWaitingForComposition;
    private readonly double MaxSecondsWithoutInput;
    private readonly Action _render;
    private readonly Action _inputMarkerHandler;
    private readonly HashSet<Compositor> _requestedCommits = new();
    private readonly Dictionary<Compositor, CompositionBatch> _pendingCompositionBatches = new();
    private readonly Dispatcher _dispatcher;
    private record  TopLevelInfo(Compositor Compositor, CompositingRenderer Renderer, ILayoutManager LayoutManager);

    private readonly Queue<Action> _invokeOnRenderCallbacks = new();

    private readonly DispatcherTimer _animationsTimer = new(DispatcherPriority.Render)
    {
        // Since this timer is used to drive animations that didn't contribute to the previous frame at all
        // We can safely use 16ms interval until we fix our animation system to actually report the next expected 
        // frame
        Interval = TimeSpan.FromMilliseconds(16)
    };

    private readonly Dictionary<object, TopLevelInfo> _topLevels = new();

    private MediaContext(Dispatcher dispatcher, TimeSpan inputStarvationTimeout)
    {
        _render = Render;
        _inputMarkerHandler = InputMarkerHandler;
        _clock = new(this);
        _dispatcher = dispatcher;
        MaxSecondsWithoutInput = inputStarvationTimeout.TotalSeconds;
        _animationsTimer.Tick += (_, _) =>
        {
            _animationsTimer.Stop();
            ScheduleRender(false);
        };
    }
    
    public static MediaContext Instance
    {
        get
        {
            // Technically it's supposed to be a thread-static singleton, but we don't have multiple threads
            // and need to do a full reset for unit tests
            var context = AvaloniaLocator.Current.GetService<MediaContext>();

            if (context == null)
            {
                var opts = AvaloniaLocator.Current.GetService<DispatcherOptions>() ?? new();
                context = new MediaContext(Dispatcher.UIThread, opts.InputStarvationTimeout);
                AvaloniaLocator.CurrentMutable.Bind<MediaContext>().ToConstant(context);
            }

            return context;
        }
    }
    
    /// <summary>
    /// Schedules the next render operation, handles render throttling for input processing
    /// </summary>
    private void ScheduleRender(bool now)
    {
        // Already scheduled, nothing to do
        if (_nextRenderOp != null)
        {
            if (now)
                _nextRenderOp.Priority = DispatcherPriority.Render;
            return;
        }
        // Sometimes our animation, layout and render passes might be taking more than a frame to complete
        // which can cause a "freeze"-like state when UI is being updated, but input is never being processed
        // So here we inject an operation with Input priority to check if Input wasn't being processed
        // for a long time. If that's the case the next rendering operation will be scheduled to happen after all pending input
        
        var priority = DispatcherPriority.Render;
        
        if (_inputMarkerOp == null)
        {
            _inputMarkerOp = new DispatcherOperation(_dispatcher, DispatcherPriority.Input, _inputMarkerHandler,
                throwOnUiThread: true, captureExecutionContext: false);
            _dispatcher.InvokeAsyncImpl(_inputMarkerOp, CancellationToken.None);
            _inputMarkerAddedAt = _time.Elapsed;
        }
        else if (!now && (_time.Elapsed - _inputMarkerAddedAt).TotalSeconds > MaxSecondsWithoutInput)
        {
            priority = DispatcherPriority.Input;
        }

        var renderOp = new DispatcherOperation(_dispatcher, priority, _render, throwOnUiThread: true, captureExecutionContext: false);
        _nextRenderOp = renderOp;
        _dispatcher.InvokeAsyncImpl(renderOp, CancellationToken.None);
    }
    
    /// <summary>
    /// This handles the _inputMarkerOp message.  We're using
    /// _inputMarkerOp to determine if input priority dispatcher ops
    /// have been processes.
    /// </summary>
    private void InputMarkerHandler()
    {
        //set the marker to null so we know that input priority has been processed
        _inputMarkerOp = null;
    }

    private void Render()
    {
        try
        {
            _isRendering = true;
            RenderCore();
        }
        finally
        {
            _nextRenderOp = null;
            _isRendering = false;
        }

        if (_pendingCompositionBatches.Count == 0 && _requestedCommits.Count > 0)
            ScheduleRender(false);
    }
    
    private void PulseAndFireInvokeOnRenderCallbacks(bool pulseClock)
    {
        if (pulseClock)
            _clock.Pulse(_time.Elapsed);

        // Since new animations could be started during the layout and can affect layout/render
        // We are doing several iterations when it happens
        for (var c = 0; c < 10; c++)
        {
            FireInvokeOnRenderCallbacks();
            
            if (_clock.HasNewSubscriptions)
            {
                _clock.PulseNewSubscriptions();
                continue;
            }

            break;
        }
    }

    private void RenderCore()
    {
        PulseAndFireInvokeOnRenderCallbacks(!_animationsAreWaitingForComposition);
        
        if (_requestedCommits.Count > 0 || _clock.HasSubscriptions)
        {
            _animationsAreWaitingForComposition = CommitCompositorsWithThrottling();
            if (!_animationsAreWaitingForComposition && _clock.HasSubscriptions) 
                _animationsTimer.Start();
        }
    }

    // Used for unit tests
    public bool IsTopLevelActive(object key) => _topLevels.ContainsKey(key);

    public void AddTopLevel(object key, ILayoutManager layoutManager, IRenderer renderer)
    {
        if(_topLevels.ContainsKey(key))
            return;
        var render = (CompositingRenderer)renderer;
        _topLevels.Add(key, new TopLevelInfo(render.Compositor, render, layoutManager));
        render.Start();
        ScheduleRender(true);
    }

    public void RemoveTopLevel(object key)
    {
        if (_topLevels.Remove(key, out var info))
        {
            info.Renderer.Stop();
        }
    }

    /// <summary>
    /// Calls all _invokeOnRenderCallbacks until no more are added
    /// </summary>
    private void FireInvokeOnRenderCallbacks()
    {
        for (var pass = 0; _invokeOnRenderCallbacks.Count > 0; ++pass)
        {
            if (pass == 153)
                throw new InvalidOperationException("Infinite layout loop detected");

            // Callbacks added during layout run in the following pass.
            try
            {
                for (var remaining = _invokeOnRenderCallbacks.Count; remaining > 0; --remaining)
                    _invokeOnRenderCallbacks.Dequeue()();
            }
            catch
            {
                SchedulePendingRenderAfterFailure();
                throw;
            }
        }
    }

    private void SchedulePendingRenderAfterFailure()
    {
        // A render requested here could coalesce with the operation that is unwinding.
        if (_invokeOnRenderCallbacks.Count > 0 || _requestedCommits.Count > 0)
            _dispatcher.Post(() => ScheduleRender(false), DispatcherPriority.Send);
    }

    /// <summary>
    /// Executes the <paramref name="callback">callback</paramref> in the next iteration of the current UI-thread
    /// render loop / layout pass that.
    /// </summary>
    /// <param name="callback"></param>
    public void BeginInvokeOnRender(Action callback)
    {
        _invokeOnRenderCallbacks.Enqueue(callback);

        if (!_isRendering) 
            ScheduleRender(true);
    }
}
