using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Metadata;
using Avalonia.Platform;
using Avalonia.Rendering.Composition.Server;
using Avalonia.Rendering.Composition.Transport;
using Avalonia.Threading;
using Avalonia.Utilities;

namespace Avalonia.Rendering.Composition
{
    /// <summary>
    /// The Compositor class manages communication between UI-thread and render-thread parts of the composition engine.
    /// It also serves as a factory to create UI-thread parts of various composition objects 
    /// </summary>
    public partial class Compositor
    {
        internal IRenderLoop Loop { get; }
        internal bool UseUiThreadForSynchronousCommits { get; }
        private readonly ServerCompositor _server;
        private CompositionBatch? _nextCommit;
        private readonly BatchStreamObjectPool<object?> _batchObjectPool;
        private readonly BatchStreamMemoryPool _batchMemoryPool;
        private readonly Queue<ICompositorSerializable> _objectSerializationQueue = new();
        private readonly HashSet<ICompositorSerializable> _objectSerializationHashSet = new();
        private Queue<Action> _invokeBeforeCommitWrite = new(), _invokeBeforeCommitRead = new();
        private readonly HashSet<IDisposable> _disposeOnNextBatch = new();
        internal ServerCompositor Server => _server;
        private CompositionBatch? _pendingBatch;
        private readonly object _pendingBatchLock = new();
        private readonly List<CompositionJob> _pendingServerCompositorJobs = new();
        private readonly List<CompositionJob> _pendingServerCompositorPostTargetJobs = new();
        private readonly ICompositorScheduler _scheduler;
        private readonly Action _triggerCommitRequested;
        internal IEasing DefaultEasing { get; }

        internal Dispatcher Dispatcher { get; }

        internal event Action? AfterCommit;

        
        /// <summary>
        /// Creates a new compositor on a specified render loop that would use a particular GPU
        /// </summary>
        [PrivateApi]
        public Compositor(IPlatformGraphics? gpu, bool useUiThreadForSynchronousCommits = false)
            : this(AvaloniaLocator.Current.GetRequiredService<IRenderLoop>(), gpu, useUiThreadForSynchronousCommits)
        {
        }

        internal Compositor(IRenderLoop loop, IPlatformGraphics? gpu, bool useUiThreadForSynchronousCommits = false)
            : this(loop, gpu, useUiThreadForSynchronousCommits, MediaContext.Instance, false, Dispatcher.UIThread)
        {
        }

        internal Compositor(IRenderLoop loop, IPlatformGraphics? gpu,
            bool useUiThreadForSynchronousCommits,
            ICompositorScheduler scheduler, bool reclaimBuffersImmediately,
            Dispatcher dispatcher, CompositionOptions? options = null)
        {
            options ??= AvaloniaLocator.Current.GetService<CompositionOptions>() ?? new();
            Loop = loop;
            UseUiThreadForSynchronousCommits = useUiThreadForSynchronousCommits;
            Dispatcher = dispatcher;
            _batchMemoryPool = new(reclaimBuffersImmediately);
            _batchObjectPool = new(reclaimBuffersImmediately);
            _server = new ServerCompositor(loop, gpu, options, _batchObjectPool, _batchMemoryPool);
            _scheduler = scheduler;
            _triggerCommitRequested = () =>
            {
                if (!IsShuttingDown)
                    scheduler.CommitRequested(this);
            };

            DefaultEasing = new SplineEasing(new KeySpline(0.25, 0.1, 0.25, 1.0));
        }

        /// <summary>
        /// Requests pending changes in the composition objects to be serialized and sent to the render thread
        /// </summary>
        /// <returns>A task that completes when sent changes are applied on the render thread</returns>
        public Task RequestCommitAsync() => RequestCompositionBatchCommitAsync().Processed;

        /// <summary>
        /// Requests pending changes in the composition objects to be serialized and sent to the render thread
        /// </summary>
        /// <returns>A CompositionBatch object that provides batch lifetime information</returns>
        public CompositionBatch RequestCompositionBatchCommitAsync()
        {
            Dispatcher.VerifyAccess();
            VerifyActive();
            if (_nextCommit == null)
            {
                using var _ = NonPumpingLockHelper.Use();
                _nextCommit = new ();
                var pending = _pendingBatch;
                if (pending != null)
                    pending.Processed.ContinueWith(
                        _ => Dispatcher.Post(_triggerCommitRequested, DispatcherPriority.Send),
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                else
                    _triggerCommitRequested();
            }

            return _nextCommit;
        }

        internal CompositionBatch? Commit()
        {
            if (IsShuttingDown)
                return null;

            _commitDepth++;
            try
            {
                return CommitCore();
            }
            finally
            {
                try
                {
                    if (!IsShuttingDown)
                    {
                        if (_invokeBeforeCommitWrite.Count > 0)
                            RequestCommitAsync();
                        AfterCommit?.Invoke();
                    }
                }
                finally
                {
                    _commitDepth--;
                    if (IsShuttingDown && _commitDepth == 0)
                        BeginServerShutdown();
                }
            }
        }
        
        CompositionBatch CommitCore()
        {
            Dispatcher.VerifyAccess();
            using var noPump = NonPumpingLockHelper.Use();
            
            var commit = _nextCommit ??= new();

            (_invokeBeforeCommitRead, _invokeBeforeCommitWrite) = (_invokeBeforeCommitWrite, _invokeBeforeCommitRead);
            try
            {
                while (_invokeBeforeCommitRead.TryDequeue(out var update))
                    update();
            }
            catch
            {
                // Serialization has not started. Retry the same batch, with unvisited updates
                // ahead of those requested by callbacks in this pass.
                while (_invokeBeforeCommitWrite.TryDequeue(out var update))
                    _invokeBeforeCommitRead.Enqueue(update);
                (_invokeBeforeCommitRead, _invokeBeforeCommitWrite) = (_invokeBeforeCommitWrite, _invokeBeforeCommitRead);
                _triggerCommitRequested();
                throw;
            }

            if (IsShuttingDown)
                return commit;

            using (var writer = new BatchStreamWriter(commit.Changes, _batchMemoryPool, _batchObjectPool))
            {
                while(_objectSerializationQueue.TryDequeue(out var obj))
                {
                    var serverObject = obj.TryGetServer(this);
                    if (serverObject != null)
                    {
                        writer.WriteObject(serverObject);
                        obj.SerializeChanges(this, writer);
#if DEBUG_COMPOSITOR_SERIALIZATION
                        writer.Write(BatchStreamDebugMarkers.ObjectEndMagic);
                        writer.WriteObject(BatchStreamDebugMarkers.ObjectEndMarker);
#endif
                    }
                }
                _objectSerializationHashSet.Clear();
            }
            TransferBatchWork(commit);

            _nextCommit.CommittedAt = Server.Clock.Elapsed;
            _server.EnqueueBatch(_nextCommit);
            
            lock (_pendingBatchLock)
            {
                _pendingBatch = _nextCommit;
                _pendingBatch.Processed.ContinueWith(t =>
                {
                    lock (_pendingBatchLock)
                    {
                        if (_pendingBatch?.Processed == t)
                            _pendingBatch = null;
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                _nextCommit = null;
                
                return commit;
            }
        }
        
        private void TransferBatchWork(CompositionBatch batch)
        {
            batch.Changes.Disposals.AddRange(_disposeOnNextBatch);
            _disposeOnNextBatch.Clear();
            batch.Changes.Jobs.AddRange(_pendingServerCompositorJobs);
            _pendingServerCompositorJobs.Clear();
            batch.Changes.PostTargetJobs.AddRange(_pendingServerCompositorPostTargetJobs);
            _pendingServerCompositorPostTargetJobs.Clear();
        }

        /// <summary>
        /// This method submits a composition with a single dispose command outside the normal
        /// commit cycle. This is currently used for disposing CompositionTargets since we need to do that ASAP
        /// and without affecting the not yet completed composition batch
        /// </summary>
        internal CompositionBatch OobDispose(CompositionObject obj)
        {
            using var _ = NonPumpingLockHelper.Use();
            VerifyActive();
            obj.Dispose();
            var batch = new CompositionBatch();
            if (obj.Server is IDisposable disposable)
            {
                _disposeOnNextBatch.Remove(disposable);
                batch.Changes.Disposals.Add(disposable);
            }

            batch.CommittedAt = Server.Clock.Elapsed;
            _server.EnqueueBatch(batch);
            return batch;
        }

        internal void RegisterForSerialization(ICompositorSerializable compositionObject)
        {
            Dispatcher.VerifyAccess();
            VerifyActive();
            if(_objectSerializationHashSet.Add(compositionObject))
                _objectSerializationQueue.Enqueue(compositionObject);
            RequestCommitAsync();
        }

        internal void DisposeOnNextBatch(SimpleServerObject obj)
        {
            VerifyActive();
            if (obj is IDisposable disposable && _disposeOnNextBatch.Add(disposable))
                RequestCommitAsync();
        }
        
        /// <summary>
        /// Enqueues a callback to be called before the next scheduled commit.
        /// If there is no scheduled commit it automatically schedules one
        /// This is useful for updating your composition tree objects after binding
        /// and layout passes have completed
        /// </summary>
        public void RequestCompositionUpdate(Action action)
        {
            Dispatcher.VerifyAccess();
            VerifyActive();
            _invokeBeforeCommitWrite.Enqueue(action);
            RequestCommitAsync();
        }

        /// <summary>
        /// Sets the callback that runs on the render thread after server jobs and immediately
        /// before visual updates for each frame with a ready graphics backend.
        /// </summary>
        /// <remarks>
        /// Call on the compositor's dispatcher. Pass null to clear the callback.
        /// An invocation already in progress can finish. Damage invalidated by the callback
        /// participates in the current frame. Use <see cref="IRenderLoop.Wakeup"/> to request
        /// a tick when work becomes available.
        /// </remarks>
        [PrivateApi]
        public void SetPreUpdateCallback(Action? callback)
        {
            Dispatcher.VerifyAccess();
            VerifyActive();
            _server.SetPreUpdateCallback(callback);
        }

        /// <summary>
        /// Draw into a temporary pixel-sized surface using this compositor's current backend.
        /// Only available during a render-thread callback. The drawing context and surface
        /// are released when the callback returns, including when drawing throws.
        /// </summary>
        [PrivateApi]
        public void RenderOffscreen(PixelSize size, Action<IDrawingContextImpl> draw)
        {
            _server.VerifyAccess();
            using var current = _server.RenderInterface.EnsureCurrent();
            using var target = _server.RenderInterface.Value.CreateOffscreenRenderTarget(
                size, new Vector(1, 1), enableTextAntialiasing: false);
            using var context = target.CreateDrawingContext();
            draw(context);
        }

        internal void PostServerJob(Action job) => EnqueueJob(new(job, null), false);

        private void EnqueueJob(CompositionJob job, bool postTarget)
        {
            Dispatcher.VerifyAccess();
            VerifyActive();
            (postTarget ? _pendingServerCompositorPostTargetJobs : _pendingServerCompositorJobs).Add(job);
            RequestCommitAsync();
        }

        internal Task InvokeServerJobAsync(Action job, bool postTarget = false, Action? onCancel = null) =>
            InvokeServerJobAsync<object?>(() =>
            {
                job();
                return null;
            }, postTarget, onCancel);

        internal Task<T> InvokeServerJobAsync<T>(Func<T> job, bool postTarget = false, Action? onCancel = null)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Run()
            {
                try
                {
                    completion.SetResult(job());
                }
                catch (Exception error)
                {
                    completion.SetException(error);
                }
            }

            void Cancel()
            {
                try
                {
                    onCancel?.Invoke();
                    completion.SetCanceled();
                }
                catch (Exception error)
                {
                    completion.SetException(error);
                    throw;
                }
            }

            EnqueueJob(new(Run, Cancel), postTarget);
            return completion.Task;
        }

        internal Task InvokeServerCleanupAsync(Action release)
        {
            var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Release()
            {
                try
                {
                    release();
                    completion.SetResult(null);
                }
                catch (Exception error)
                {
                    completion.SetException(error);
                    throw;
                }
            }

            EnqueueJob(new(Release, Release), false);
            return completion.Task;
        }

        internal ValueTask<IPlatformRenderInterfaceContext> GetRenderInterfaceContext()
        {
            VerifyActive();
            if (Server.PublishedContext is { } rv)
                return new(rv);
            Dispatcher.VerifyAccess();
            if (!Loop.RunsInBackground)
                return new(Server.RenderInterface.Value);
            return new(InvokeServerJobAsync(() => Server.RenderInterface.Value));
        }

        /// <summary>
        /// Attempts to query for a feature from the platform render interface
        /// </summary>
        public async ValueTask<object?> TryGetRenderInterfaceFeature(Type featureType)
        {
            (await GetRenderInterfaceContext().ConfigureAwait(false)).PublicFeatures.TryGetValue(featureType, out var rv);
            return rv;
        }

        public async Task<Bitmap> CreateCompositionVisualSnapshot(CompositionVisual visual, double scaling)
        {
            if (visual.Compositor != this)
                throw new InvalidOperationException();
            if (visual.Root == null)
                throw new InvalidOperationException();
            var impl = await InvokeServerJobAsync(() => _server.CreateCompositionVisualSnapshot(visual.Server, scaling, true), true);
            return new Bitmap(RefCountable.Create(impl));
        }
        
        /// <summary>
        /// Attempts to query for GPU interop feature from the platform render interface
        /// </summary>
        /// <returns></returns>
        public async ValueTask<ICompositionGpuInterop?> TryGetCompositionGpuInterop()
        {
            var context = await GetRenderInterfaceContext().ConfigureAwait(false);
            if (context.PublicFeatures.TryGetValue(typeof(IExternalObjectsRenderInterfaceContextFeature), out var feature))
                return new CompositionInterop(this, context, (IExternalObjectsRenderInterfaceContextFeature)feature);
            return null;
        }

        internal bool UnitTestIsRegisteredForSerialization(ICompositorSerializable serializable) =>
            _objectSerializationHashSet.Contains(serializable);

        /// <summary>
        /// Attempts to get the Compositor instance that will be used by default for new TopLevels
        /// created by the current platform backend.
        ///
        /// This won't work for every single platform backend and backend settings, e. g. with web we'll need to have
        /// separate Compositor instances per output HTML canvas since they don't share OpenGL state.
        /// Another case where default compositor won't be available is our planned multithreaded rendering mode
        /// where each window would get its own Compositor instance
        ///
        /// This method is still useful for obtaining GPU device LUID to speed up initialization, but you should
        /// always check if default Compositor matches one used by our control once it gets attached to a TopLevel
        /// </summary>
        /// <returns></returns>
        public static Compositor? TryGetDefaultCompositor() => AvaloniaLocator.Current.GetService<Compositor>();
    }
    
    internal interface ICompositorScheduler
    {
        void CommitRequested(Compositor compositor);
        void CompositorShuttingDown(Compositor compositor) { }
    }
}
