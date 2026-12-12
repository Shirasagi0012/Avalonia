using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using Avalonia.Rendering.Composition.Transport;
using Avalonia.Threading;

namespace Avalonia.Rendering.Composition.Server
{
    /// <summary>
    /// Server-side counterpart of the <see cref="Compositor"/>.
    /// 1) manages deserialization of changes received from the UI thread
    /// 2) triggers animation ticks
    /// 3) asks composition targets to render themselves
    /// </summary>
    internal partial class ServerCompositor : IRenderLoopTask
    {
        private readonly IRenderLoop _renderLoop;

        private readonly Queue<CompositionBatch> _batches = new Queue<CompositionBatch>();
        private readonly Queue<CompositionJob> _receivedJobQueue = new();
        private readonly Queue<CompositionJob> _receivedPostTargetJobQueue = new();
        public long LastBatchId { get; private set; }
        public Stopwatch Clock { get; } = Stopwatch.StartNew();
        public TimeSpan ServerNow { get; private set; }
        private readonly List<ServerCompositionTarget> _activeTargets = new();
        internal BatchStreamObjectPool<object?> BatchObjectPool;
        internal BatchStreamMemoryPool BatchMemoryPool;
        public CompositorPools Pools { get; } = new();
        private readonly object _lock = new object();
        private Thread? _safeThread;
        private volatile Action? _preUpdateCallback;
        private bool _uiThreadIsInsideRender;
        public PlatformRenderInterfaceContextManager RenderInterface { get; }
        public CompositionOptions Options { get; }
        public ServerCompositorAnimations Animations { get; }
        public ReadbackIndices Readback { get; } = new();
        
        private int _ticksSinceLastCommit;
        private const int CommitGraceTicks = 10;

        public ServerCompositor(IRenderLoop renderLoop, IPlatformGraphics? platformGraphics,
            CompositionOptions options,
            BatchStreamObjectPool<object?> batchObjectPool, BatchStreamMemoryPool batchMemoryPool)
        {
            Options = options;
            Animations = new();
            _renderLoop = renderLoop;
            RenderInterface = new PlatformRenderInterfaceContextManager(platformGraphics);
            RenderInterface.ContextDisposed += RT_OnContextDisposed;
            RenderInterface.ContextCreated += RT_OnContextCreated;
            BatchObjectPool = batchObjectPool;
            BatchMemoryPool = batchMemoryPool;
            _renderLoop.Add(this);
        }

        public void EnqueueBatch(CompositionBatch batch)
        {
            lock (_batches) 
                _batches.Enqueue(batch);
            _renderLoop.Wakeup();
        }

        internal void UpdateServerTime() => ServerNow = Clock.Elapsed;

        public void SetPreUpdateCallback(Action? callback) => _preUpdateCallback = callback;

        readonly List<CompositionBatch> _reusableToNotifyProcessedList = new();
        readonly List<CompositionBatch> _reusableToNotifyRenderedList = new();
        void ApplyPendingBatches(ref CleanupErrors batchErrors)
        {
            bool hadBatches = false;
            while (true)
            {
                CompositionBatch batch;
                lock (_batches)
                {
                    if (_batches.Count == 0)
                        break;
                    batch = _batches.Dequeue();
                }

                var errors = new CleanupErrors();
                using (var stream = new BatchStreamReader(batch.Changes, BatchMemoryPool, BatchObjectPool))
                {
                    try
                    {
                        while (!stream.IsObjectEof)
                        {
                            var target = stream.ReadObject<SimpleServerObject>();
                            target.DeserializeChanges(stream, batch);
#if DEBUG_COMPOSITOR_SERIALIZATION
                            if (stream.ReadObject() != BatchStreamDebugMarkers.ObjectEndMarker)
                                throw new InvalidOperationException(
                                    $"Object {target.GetType()} failed to deserialize properly on object stream");
                            if (stream.Read<Guid>() != BatchStreamDebugMarkers.ObjectEndMagic)
                                throw new InvalidOperationException(
                                    $"Object {target.GetType()} failed to deserialize properly on data stream");
#endif
                        }
                    }
                    catch (Exception error)
                    {
                        errors.Add(error);
                    }
                }

                ReceiveBatchWork(batch, ref errors);
                if (errors.Exception is { } failure)
                {
                    batch.Fail(failure);
                    batchErrors.Add(failure);
                }
                else
                {
                    _reusableToNotifyProcessedList.Add(batch);
                    LastBatchId = batch.SequenceId;
                }
                hadBatches = true;
            }

            if (hadBatches)
                _ticksSinceLastCommit = 0;
            else if (_ticksSinceLastCommit < int.MaxValue)
                _ticksSinceLastCommit++;
        }

        private void ReceiveBatchWork(CompositionBatch batch, ref CleanupErrors errors)
        {
            foreach (var resource in batch.Changes.Disposals)
            {
                try
                {
                    resource.Dispose();
                }
                catch (Exception error)
                {
                    errors.Add(error);
                }
            }
            foreach (var job in batch.Changes.Jobs)
                _receivedJobQueue.Enqueue(job);
            foreach (var job in batch.Changes.PostTargetJobs)
                _receivedPostTargetJobQueue.Enqueue(job);
        }

        private static void ExecuteServerJobs(Queue<CompositionJob> queue)
        {
            while (queue.TryDequeue(out var job))
            {
                try
                {
                    job.Execute();
                }
                catch
                {
                    // Fire-and-forget jobs do not interrupt the frame.
                }
            }
        }

        void NotifyBatchesProcessed()
        {
            foreach (var batch in _reusableToNotifyProcessedList) 
                batch.NotifyProcessed();

            foreach (var batch in _reusableToNotifyProcessedList)
                _reusableToNotifyRenderedList.Add(batch);

            _reusableToNotifyProcessedList.Clear();
        }
        
        void NotifyBatchesRendered()
        {
            foreach (var batch in _reusableToNotifyRenderedList) 
                batch.NotifyRendered();

            _reusableToNotifyRenderedList.Clear();
        }

        bool IRenderLoopTask.Render() => ExecuteRender(true);
        public void Render(bool catchExceptions) => ExecuteRender(catchExceptions);
        
        private bool ExecuteRender(bool catchExceptions)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                if (_uiThreadIsInsideRender)
                    throw new InvalidOperationException("Reentrancy is not supported");
                _uiThreadIsInsideRender = true;
                try
                {
                    using (Dispatcher.UIThread.DisableProcessing()) 
                        return RenderReentrancySafe(catchExceptions);
                }
                finally
                {
                    _uiThreadIsInsideRender = false;
                }
            }
            else
                return RenderReentrancySafe(catchExceptions);
        }
        
        private bool RenderReentrancySafe(bool catchExceptions)
        {
            lock (_lock)
            {
                try
                {
                    try
                    {
                        _safeThread = Thread.CurrentThread;
                        switch (_lifecycle)
                        {
                            case Lifecycle.Running:
                                return RenderCore(catchExceptions);
                            case Lifecycle.StopRequested:
                                StopOnRenderThread();
                                break;
                        }
                        return false;
                    }
                    finally
                    {
                        NotifyBatchesRendered();
                    }
                }
                finally
                {
                    _safeThread = null;
                }
            }
        }

        private TimeSpan ExecuteGlobalPasses()
        {
            var compositorGlobalPassesStarted = Stopwatch.GetTimestamp();
            var errors = new CleanupErrors();
            ApplyPendingBatches(ref errors);
            NotifyBatchesProcessed();
            if (errors.Exception is { } error)
                throw error;

            Animations.Process();

            ApplyEnqueuedRenderResourceChangesPass();
            
            return Stopwatch.GetElapsedTime(compositorGlobalPassesStarted);
        }
        
        private bool RenderCore(bool catchExceptions)
        {
            UpdateServerTime();
            
            var compositorGlobalPassesElapsed = ExecuteGlobalPasses();
            
            try
            {
                if (!RenderInterface.IsReady)
                    return true;
                RenderInterface.EnsureValidBackendContext();
                ExecuteServerJobs(_receivedJobQueue);

                var visualPassesStarted = Stopwatch.GetTimestamp();
                if (_preUpdateCallback is { } preUpdate)
                {
                    // Resolve targets after attachment and resource updates. The platform
                    // can then distinguish this tick's scene work from the content it adds.
                    foreach (var visual in _visualOwnPropertiesRecomputePass)
                        visual.Root?.RequestUpdate();
                    preUpdate();
                }
                VisualOwnPropertiesUpdatePass();
                AdornerUpdatePass();
                compositorGlobalPassesElapsed += Stopwatch.GetElapsedTime(visualPassesStarted);

                foreach (var t in _activeTargets)
                {
                    t.Update(compositorGlobalPassesElapsed);
                    t.Render();
                }

                VisualReadbackUpdatePass();
                
                ExecuteServerJobs(_receivedPostTargetJobQueue);
            }
            catch (PlatformGraphicsContextLostException)
            {
                RT_OnContextDisposed();
                throw;
            }
            
            // Request a tick if we have active animations or if there are recent batches
            if (Animations.NeedNextTick || _ticksSinceLastCommit < CommitGraceTicks)
                return true;
            
            // Request a tick if we had unready targets in the last tick, to check if they are ready next time
            // But skip targets that are waiting for a render loop wakeup from the platform
            foreach (var target in _activeTargets)
                if (target.IsWaitingForReadyRenderTarget && !target.IsWaitingForRenderLoopWakeup)
                    return true;
            
            // Otherwise there is no need to waste CPU cycles, tell the timer to pause
            return false;
        }

        public void AddCompositionTarget(ServerCompositionTarget target)
        {
            _activeTargets.Add(target);
        }

        public void RemoveCompositionTarget(ServerCompositionTarget target)
        {
            _activeTargets.Remove(target);
        }
        
        public IRenderTarget CreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces)
        {
            using (RenderInterface.EnsureCurrent())
                return RenderInterface.CreateRenderTarget(surfaces);
        }

        public bool IsReadyToCreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces)
        {
            return RenderInterface.IsReadyToCreateRenderTarget(surfaces);
        }

        public bool CheckAccess() => _safeThread == Thread.CurrentThread;
        public void VerifyAccess()
        {
            if (!CheckAccess())
                throw new InvalidOperationException("This object can be only accessed under compositor lock");
        }
    }
}
