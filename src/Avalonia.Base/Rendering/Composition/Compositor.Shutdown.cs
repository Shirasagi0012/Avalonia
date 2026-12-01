using System;
using System.Threading.Tasks;
using Avalonia.Metadata;
using Avalonia.Threading;

namespace Avalonia.Rendering.Composition;

public partial class Compositor
{
    private volatile TaskCompletionSource<object?>? _shutdown;
    private int _commitDepth;

    internal bool IsShuttingDown => _shutdown != null;

    internal void VerifyActive()
    {
        if (IsShuttingDown)
            throw new ObjectDisposedException(nameof(Compositor));
    }

    /// <summary>Stops this compositor and unregisters it from its render loop.</summary>
    /// <remarks>
    /// Call on its dispatcher after detaching and disposing all output roots, submitting disposal
    /// of caller-owned composition resources, and finishing application-defined visual messages.
    /// Keep the dispatcher and render loop running until the returned task completes.
    /// Unsubmitted batches and pending jobs can be canceled. A batch applied during shutdown
    /// completes Processed and cancels Rendered. Cleanup failures fault the shutdown task.
    /// </remarks>
    [PrivateApi]
    public Task ShutdownAsync()
    {
        Dispatcher.VerifyAccess();
        if (_shutdown != null)
            return _shutdown.Task;

        _shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.SetPreUpdateCallback(null);
        _scheduler.CompositorShuttingDown(this);
        _invokeBeforeCommitWrite.Clear();
        _invokeBeforeCommitRead.Clear();
        AfterCommit = null;
        if (_commitDepth == 0)
            BeginServerShutdown();

        return _shutdown.Task;
    }

    private void BeginServerShutdown()
    {
        var pending = _nextCommit;
        _nextCommit = null;
        if (pending != null)
            TransferBatchWork(pending);
        _objectSerializationQueue.Clear();
        _objectSerializationHashSet.Clear();
        _server.RequestShutdown(pending, error => Dispatcher.Post(() =>
        {
            try
            {
                Loop.Remove(_server);
            }
            catch (Exception unregisterError)
            {
                error = error == null ? unregisterError : new AggregateException(error, unregisterError);
            }

            if (error == null)
                _shutdown!.SetResult(null);
            else
                _shutdown!.SetException(error);
        }, DispatcherPriority.Send));
    }
}
