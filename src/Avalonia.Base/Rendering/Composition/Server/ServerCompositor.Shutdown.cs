using System;
using System.Collections.Generic;
using Avalonia.Rendering.Composition.Transport;

namespace Avalonia.Rendering.Composition.Server;

internal partial class ServerCompositor
{
    private enum Lifecycle
    {
        Running,
        StopRequested,
        Stopping,
        Stopped
    }

    private volatile Lifecycle _lifecycle;
    private CompositionBatch? _unsubmitted;
    private Action<Exception?>? _shutdownFinished;

    public void RequestShutdown(CompositionBatch? unsubmitted, Action<Exception?> finished)
    {
        _unsubmitted = unsubmitted;
        _shutdownFinished = finished;
        _lifecycle = Lifecycle.StopRequested;
        _renderLoop.Wakeup();
    }

    private void StopOnRenderThread()
    {
        // The render lock lets an admitted callback finish before cleanup begins.
        _lifecycle = Lifecycle.Stopping;
        var errors = new CleanupErrors();
        try
        {
            RenderInterface.BeginShutdown();
            ApplyPendingBatches(ref errors);
            NotifyBatchesProcessed();
            foreach (var batch in _reusableToNotifyRenderedList)
                batch.CancelRender();
            _reusableToNotifyRenderedList.Clear();

            if (_unsubmitted is { } pending)
            {
                ReceiveBatchWork(pending, ref errors);
                // An interrupted serializer may already have rented segments for this batch.
                new BatchStreamReader(pending.Changes, BatchMemoryPool, BatchObjectPool).Dispose();
                pending.Cancel();
                _unsubmitted = null;
            }

            CancelJobs(_receivedJobQueue, ref errors);
            CancelJobs(_receivedPostTargetJobQueue, ref errors);
            foreach (var target in _activeTargets.ToArray())
                errors.Attempt(target.Dispose);

            _activeTargets.Clear();
            ClearPendingPasses();
            Animations.Clear();
            errors.Attempt(RenderInterface.Dispose);
            BatchMemoryPool.Dispose();
            BatchObjectPool.Dispose();
        }
        catch (Exception error)
        {
            errors.Add(error);
        }
        finally
        {
            _lifecycle = Lifecycle.Stopped;
            _shutdownFinished!(errors.Exception);
            _shutdownFinished = null;
        }
    }

    private static void CancelJobs(Queue<CompositionJob> queue, ref CleanupErrors errors)
    {
        while (queue.TryDequeue(out var job))
        {
            if (job.OnShutdown is { } cancel)
                errors.Attempt(cancel);
        }
    }
}
