using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform;
using Avalonia.Rendering;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Server;
using Avalonia.Threading;
using Avalonia.UnitTests;
using Moq;
using Xunit;

namespace Avalonia.Base.UnitTests.Rendering;

public class CompositorShutdownTests : ScopedTestBase
{
    [Fact]
    public void Shutdown_Settles_Received_Submitted_And_Unsubmitted_Work_While_Unready()
    {
        using var app = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface);
        var timer = new CompositorTestServices.ManualRenderTimer();
        var graphics = new Graphics { Ready = false };
        var compositor = new Compositor(RenderLoop.FromTimer(timer), graphics);
        var before = compositor.InvokeServerJobAsync(() => 1);
        var after = compositor.InvokeServerJobAsync(() => 2, postTarget: true);
        var processed = compositor.RequestCompositionBatchCommitAsync();
        Pump();
        timer.TriggerTick();
        Assert.True(processed.Rendered.IsCompletedSuccessfully);
        Assert.False(before.IsCompleted);
        Assert.False(after.IsCompleted);

        var first = new Release(compositor.Server);
        compositor.DisposeOnNextBatch(first);
        var submitted = compositor.InvokeServerJobAsync(() => 3);
        var queuedBatch = compositor.Commit()!;
        var second = new Release(compositor.Server);
        compositor.DisposeOnNextBatch(second);
        var unsent = compositor.RequestCompositionBatchCommitAsync();
        var callbackRan = false;
        compositor.RequestCompositionUpdate(() => callbackRan = true);

        var stopped = compositor.ShutdownAsync();
        Assert.Same(stopped, compositor.ShutdownAsync());
        Assert.Throws<ObjectDisposedException>(() => compositor.RequestCompositionUpdate(() => { }));
        timer.TriggerTick();
        Assert.False(stopped.IsCompleted);
        Pump();

        Completed(stopped);
        Assert.True(before.IsCanceled && after.IsCanceled && submitted.IsCanceled);
        Assert.True(queuedBatch.Processed.IsCompletedSuccessfully && queuedBatch.Rendered.IsCanceled);
        Assert.True(unsent.Processed.IsCanceled && unsent.Rendered.IsCanceled);
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);
        Assert.False(callbackRan);
        Assert.Equal(0, graphics.Acquisitions);
        Assert.Null(timer.Tick);
    }

    [Fact]
    public void PreUpdate_Runs_After_Ready_Server_Jobs_And_Is_Released_On_Shutdown()
    {
        using var app = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface);
        var timer = new CompositorTestServices.ManualRenderTimer();
        var graphics = new Graphics { Ready = false };
        var compositor = new Compositor(RenderLoop.FromTimer(timer), graphics);
        var calls = new List<string>();
        var callback = RegisterPreUpdate(compositor, calls);
        compositor.PostServerJob(() => calls.Add("job"));
        compositor.Commit();
        timer.TriggerTick();
        Assert.Empty(calls);

        graphics.Ready = true;
        timer.TriggerTick();
        Assert.Equal(["job", "pre-update"], calls);

        var stopped = compositor.ShutdownAsync();
        Assert.Throws<ObjectDisposedException>(() => compositor.SetPreUpdateCallback(() => calls.Add("late")));
        timer.TriggerTick();
        Pump();
        Completed(stopped);
        Assert.Equal(["job", "pre-update"], calls);
        GC.Collect();
        Assert.False(callback.IsAlive);
        GC.KeepAlive(compositor);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference RegisterPreUpdate(Compositor compositor, List<string> calls)
        {
            Action callback = () => calls.Add("pre-update");
            compositor.SetPreUpdateCallback(callback);
            return new WeakReference(callback);
        }
    }

    [Fact]
    public void Shutdown_Wakes_The_Last_Idle_Task()
    {
        using var app = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface);
        var timer = new CompositorTestServices.ManualRenderTimer();
        var compositor = new Compositor(RenderLoop.FromTimer(timer), null);
        for (var i = 0; timer.Tick != null && i < 100; i++)
            timer.TriggerTick();
        Assert.Null(timer.Tick);

        var stopped = compositor.ShutdownAsync();
        Assert.NotNull(timer.Tick);
        timer.TriggerTick();
        Pump();
        Completed(stopped);
        Assert.Null(timer.Tick);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void Shutdown_Uses_Existing_Context_And_Ignores_A_Copied_Task(bool shared, bool lost)
    {
        var graphics = new Graphics { UsesSharedContext = shared };
        var backend = new Mock<IPlatformRenderInterfaceContext>();
        backend.SetupGet(x => x.PublicFeatures).Returns(new Dictionary<Type, object>());
        var platform = new Mock<IPlatformRenderInterface>();
        platform.Setup(x => x.CreateBackendContext(graphics.Context.Object)).Returns(backend.Object);
        using var app = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface.With(renderInterface: platform.Object));
        var timer = new CompositorTestServices.ManualRenderTimer();
        var compositor = new Compositor(RenderLoop.FromTimer(timer), graphics);
        timer.TriggerTick();
        var copied = (IRenderLoopTask)compositor.Server;
        graphics.Context.SetupGet(x => x.IsLost).Returns(lost);
        graphics.Ready = false;

        var stopped = compositor.ShutdownAsync();
        timer.TriggerTick();
        Pump();
        Completed(stopped);
        var probes = graphics.ReadinessChecks;
        Assert.False(copied.Render());
        Assert.Equal(probes, graphics.ReadinessChecks);
        Assert.Same(stopped, compositor.ShutdownAsync());
        Assert.Equal(1, graphics.Acquisitions);
        backend.Verify(x => x.Dispose(), Times.Once());
        graphics.Context.Verify(x => x.EnsureCurrent(), lost ? Times.Never() : Times.Once());
        graphics.Context.Verify(x => x.Dispose(), shared ? Times.Never() : Times.Once());
    }

    [Fact]
    public void InFlight_Frame_Finishes_Before_Render_Thread_Cleanup()
    {
        using var app = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface);
        var timer = new CompositorTestServices.ManualRenderTimer();
        var compositor = new Compositor(RenderLoop.FromTimer(timer), null);
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var preUpdates = 0;
        compositor.SetPreUpdateCallback(() => preUpdates++);
        var frame = compositor.InvokeServerJobAsync(() =>
        {
            entered.Set();
            Assert.True(resume.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        });
        compositor.Commit();
        var tick = Task.Run(timer.TriggerTick, TestContext.Current.CancellationToken);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var release = new Release(compositor.Server);
        compositor.DisposeOnNextBatch(release);
        var stopped = compositor.ShutdownAsync();
        Assert.False(stopped.IsCompleted);
        var competingTick = new Thread(() => ((IRenderLoopTask)compositor.Server).Render()) { IsBackground = true };
        competingTick.Start();
        try
        {
            // The default timer coalesces simultaneous ticks. Drive its copied task directly
            // to exercise the same serialization boundary used by synchronous rendering.
            Assert.True(SpinWait.SpinUntil(() => !competingTick.IsAlive ||
                competingTick.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(3)));
            Assert.True(competingTick.IsAlive);
            Assert.Equal(0, release.Calls);
        }
        finally
        {
            resume.Set();
        }
        Join(tick);
        Assert.True(competingTick.Join(TimeSpan.FromSeconds(5)));
        Completed(frame);
        Pump();
        Completed(stopped);
        Assert.True(release.OnBackgroundThread);
        Assert.Equal(0, preUpdates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reentrant_Shutdown_Leaves_Other_Compositor_Scheduled(bool duringUpdate)
    {
        using var app = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface);
        var timer = new CompositorTestServices.ManualRenderTimer();
        var loop = RenderLoop.FromTimer(timer);
        var first = new Compositor(loop, null);
        var second = new Compositor(loop, null);
        Task stopped = null!;
        void Stop() => stopped = first.ShutdownAsync();
        if (duringUpdate)
        {
            first.RequestCompositionUpdate(Stop);
        }
        else
        {
            first.AfterCommit += Stop;
        }
        var batch = first.RequestCompositionBatchCommitAsync();
        var job = second.InvokeServerJobAsync(() => 42);
        Pump();
        timer.TriggerTick();
        Pump();
        Completed(stopped);
        Assert.True(batch.Processed.IsCompleted && batch.Rendered.IsCompleted);
        Assert.Equal(42, Result(job));

        var another = second.InvokeServerJobAsync(() => 43);
        Pump();
        timer.TriggerTick();
        Assert.Equal(43, Result(another));
        var last = second.ShutdownAsync();
        timer.TriggerTick();
        Pump();
        Completed(last);
        Assert.Null(timer.Tick);
    }

    [Fact]
    public void Shutdown_Retires_Imported_Objects_And_Releases_Canceled_Import_Handles()
    {
        using var app = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface);
        var timer = new CompositorTestServices.ManualRenderTimer();
        var graphics = new Graphics();
        var compositor = new Compositor(RenderLoop.FromTimer(timer), graphics);
        var feature = new Mock<IExternalObjectsRenderInterfaceContextFeature>();
        var semaphore = new Mock<IPlatformRenderInterfaceImportedSemaphore>();
        feature.Setup(f => f.ImportSemaphore(It.IsAny<IPlatformHandle>())).Returns(semaphore.Object);
        var interop = new CompositionInterop(compositor, compositor.Server.RenderInterface.Value, feature.Object);
        var imported = interop.ImportSemaphore(new PlatformHandle(1, "test"));
        Pump();
        timer.TriggerTick();
        Completed(imported.ImportCompleted);

        graphics.Ready = false;
        var dispose = imported.DisposeAsync().AsTask();
        var wrapped = new Mock<IExternalObjectsWrappedGpuHandle>();
        var skipped = interop.ImportSemaphore(wrapped.Object);
        compositor.Commit();
        timer.TriggerTick();
        Assert.False(dispose.IsCompleted);
        var stopped = compositor.ShutdownAsync();
        timer.TriggerTick();
        Pump();

        Completed(stopped);
        Completed(dispose);
        Assert.True(skipped.ImportCompleted.IsCanceled);
        wrapped.Verify(handle => handle.Dispose(), Times.Once());
        semaphore.Verify(value => value.Dispose(), Times.Once());
        feature.Verify(f => f.ImportSemaphore(It.IsAny<IPlatformHandle>()), Times.Once());
    }

    [Fact]
    public void Cleanup_Failure_Faults_Shutdown_After_Unregister_And_Other_Releases()
    {
        using var app = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface);
        var timer = new CompositorTestServices.ManualRenderTimer();
        var compositor = new Compositor(RenderLoop.FromTimer(timer), null);
        var error = new InvalidOperationException("release failed");
        var failed = compositor.InvokeServerCleanupAsync(() => throw error);
        var release = new Release(compositor.Server);
        compositor.DisposeOnNextBatch(release);
        var stopped = compositor.ShutdownAsync();
        timer.TriggerTick();
        Pump();

        Assert.Same(error, Assert.Single(failed.Exception!.InnerExceptions));
        Assert.Same(error, Assert.Single(stopped.Exception!.InnerExceptions));
        Assert.Equal(1, release.Calls);
        Assert.Null(timer.Tick);
    }

    [Fact]
    public void Shutdown_From_Synchronous_Commit_Preserves_Requests_Made_By_Its_Callback()
    {
        using var app = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface);
        var timer = new CompositorTestServices.ManualRenderTimer();
        var loop = RenderLoop.FromTimer(timer);
        var compositor = new Compositor(loop, null);
        var other = new Compositor(loop, null);
        var target = compositor.CreateCompositionTarget(() => []);
        Task stopped = null!;
        Task<int> job = null!;
        compositor.RequestCompositionUpdate(() =>
        {
            stopped = compositor.ShutdownAsync();
            job = other.InvokeServerJobAsync(() => 42);
        });
        Avalonia.Media.MediaContext.Instance.ImmediateRenderRequested(target, true, true);
        Pump();
        timer.TriggerTick();
        Pump();
        Completed(stopped);
        Assert.Equal(42, Result(job));
    }

    private static void Pump() => Dispatcher.UIThread.RunJobs(null, TestContext.Current.CancellationToken);

    // Keep control of the dispatcher thread between ticks. A missing notification fails immediately.
    private static void Completed(Task task)
    {
        Assert.True(task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static T Result<T>(Task<T> task)
    {
        Completed(task);
        return task.GetAwaiter().GetResult();
    }

    private static void Join(Task tick) =>
        tick.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).GetAwaiter().GetResult();

    private sealed class Release(ServerCompositor compositor) : SimpleServerObject(compositor), IDisposable
    {
        public int Calls { get; private set; }
        public bool OnBackgroundThread { get; private set; }
        public void Dispose()
        {
            Compositor.VerifyAccess();
            OnBackgroundThread = !Dispatcher.UIThread.CheckAccess();
            Calls++;
        }
    }

    private sealed class Graphics : IPlatformGraphicsWithFeatures, IPlatformGraphicsReadyStateFeature
    {
        public bool Ready { get; set; } = true;
        public int ReadinessChecks { get; private set; }
        public bool IsReady
        {
            get
            {
                ReadinessChecks++;
                return Ready;
            }
        }
        public bool UsesContexts => true;
        public bool UsesSharedContext { get; init; }
        public int Acquisitions { get; private set; }
        public Mock<IPlatformGraphicsContext> Context { get; } = new();
        public object? TryGetFeature(Type type) => type == typeof(IPlatformGraphicsReadyStateFeature) ? this : null;
        public IPlatformGraphicsContext GetSharedContext() => Acquire();
        public IPlatformGraphicsContext CreateContext() => Acquire();
        private IPlatformGraphicsContext Acquire()
        {
            Acquisitions++;
            return Context.Object;
        }
    }
}
