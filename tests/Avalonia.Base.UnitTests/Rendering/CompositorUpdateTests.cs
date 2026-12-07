using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Threading;
using Avalonia.UnitTests;
using Moq;
using Xunit;

namespace Avalonia.Base.UnitTests.Rendering;

public class CompositorUpdateTests : CompositorTestsBase
{
    [Fact]
    public void Render_Exception_Leaves_Other_Visuals_And_Subsequent_Frames_Renderable()
    {
        using var services = new CompositorCanvas();
        var error = new InvalidOperationException();
        var operation = new Mock<ICustomDrawOperation>();
        var faulty = new DrawingControl { Width = 20, Height = 20 };
        var sibling = new DrawingControl { Width = 20, Height = 20, [Canvas.LeftProperty] = 30 };
        services.Canvas.Children.Add(faulty);
        services.Canvas.Children.Add(sibling);
        services.RunJobs();

        faulty.Draw = context =>
        {
            context.PushOpacity(0.5);
            context.Custom(operation.Object);
            throw error;
        };
        var rect = new Rect(0, 0, 10, 10);
        var draws = 0;
        sibling.Draw = context =>
        {
            ++draws;
            context.DrawRectangle(Brushes.Red, null, rect);
        };
        faulty.InvalidateVisual();
        sibling.InvalidateVisual();
        var batch = services.Compositor.RequestCompositionBatchCommitAsync();

        Assert.Same(error, Assert.Throws<InvalidOperationException>(services.RunJobs));
        operation.Verify(x => x.Dispose(), Times.Once);

        services.AssertHitTest(35, 5, null, sibling);
        Assert.Equal(1, draws);
        Assert.True(batch.Rendered.IsCompletedSuccessfully);

        services.Canvas.Children.Remove(faulty);
        rect = new Rect(10, 10, 10, 10);
        sibling.InvalidateVisual();
        services.AssertHitTest(45, 15, null, sibling);
        services.AssertHitTest(35, 5, null);
        Assert.Equal(2, draws);
    }

    [Fact]
    public void Scheduled_Commit_Resumes_Pending_Updates_In_Order_After_A_Callback_Throws()
    {
        using var app = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface);
        var timer = new CompositorTestServices.ManualRenderTimer();
        var loop = RenderLoop.FromTimer(timer);
        var compositor = new Compositor(loop, null);
        var other = new Compositor(loop, null);
        var calls = new List<string>();
        var error = new InvalidOperationException();
        compositor.RequestCompositionUpdate(() => calls.Add("first"));
        compositor.RequestCompositionUpdate(() =>
        {
            calls.Add("throw");
            compositor.RequestCompositionUpdate(() => calls.Add("nested"));
            throw error;
        });
        compositor.RequestCompositionUpdate(() => calls.Add("last"));
        var batch = compositor.RequestCompositionBatchCommitAsync();
        var otherBatch = other.RequestCompositionBatchCommitAsync();

        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => Dispatcher.UIThread.RunJobs(null, TestContext.Current.CancellationToken)));
        Assert.Equal(new[] { "first", "throw" }, calls);
        Assert.False(batch.Processed.IsCompleted);

        Dispatcher.UIThread.RunJobs(null, TestContext.Current.CancellationToken);
        timer.TriggerTick();
        Dispatcher.UIThread.RunJobs(null, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "first", "throw", "last", "nested" }, calls);
        Assert.True(batch.Processed.IsCompletedSuccessfully);
        Assert.True(batch.Rendered.IsCompletedSuccessfully);
        Assert.True(otherBatch.Rendered.IsCompletedSuccessfully);
    }

    private sealed class DrawingControl : Control
    {
        public Action<DrawingContext>? Draw { get; set; }

        public override void Render(DrawingContext context) => Draw?.Invoke(context);
    }
}
