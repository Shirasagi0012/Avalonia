using System;
using System.Linq;
using System.Threading;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Base.UnitTests.Composition;

public class CompositionCustomVisualTests : ScopedTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Message_Invalidation_Redraws_Its_Region_In_The_Same_Frame(bool localDamage)
    {
        using var services = new CompositorTestServices();
        var handler = new Handler();
        var visual = AttachVisual(services, handler);
        var initialDraws = handler.DrawCount;

        var damage = new Rect(3, 5, 9, 7);
        visual.SendHandlerMessage(localDamage ? damage : "all");
        services.AssertRects(localDamage ? new Rect(53, 75, 9, 7) : new Rect(50, 70, 40, 30));
        Assert.Equal(initialDraws + 1, handler.DrawCount);

        services.AssertRects();
        Assert.Equal(initialDraws + 1, handler.DrawCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreUpdate_Invalidation_Redraws_Its_Region_In_One_Background_Tick(bool localDamage)
    {
        using var services = new CompositorTestServices();
        var handler = new Handler();
        AttachVisual(services, handler);
        var initialDraws = handler.DrawCount;
        var damage = new Rect(3, 5, 9, 7);
        Thread? callbackThread = null;
        services.Compositor.SetPreUpdateCallback(() =>
        {
            callbackThread = Thread.CurrentThread;
            handler.InvalidateContent(localDamage ? damage : null);
        });

        ThreadRunHelper.RunOnDedicatedThreadAndWait(() =>
        {
            services.Timer.TriggerTick();
            Assert.Same(Thread.CurrentThread, callbackThread);
        });
        var expected = localDamage ? new Rect(53, 75, 9, 7) : new Rect(50, 70, 40, 30);
        Assert.Equal(expected, Assert.Single(services.Events.Rects.Distinct()));
        Assert.Equal(initialDraws + 1, handler.DrawCount);

        services.Compositor.SetPreUpdateCallback(null);
        services.Events.Rects.Clear();
        ThreadRunHelper.RunOnDedicatedThreadAndWait(services.Timer.TriggerTick);
        Assert.Empty(services.Events.Rects);
        Assert.Equal(initialDraws + 1, handler.DrawCount);
    }

    [Fact]
    public void Offscreen_Drawing_Is_Render_Scoped_And_Does_Not_Invalidate_The_Target()
    {
        using var services = new CompositorTestServices();
        var handler = new Handler();
        AttachVisual(services, handler);
        var initialDraws = handler.DrawCount;
        var size = new PixelSize(21, 17);
        var compositor = services.Compositor;
        Assert.Throws<InvalidOperationException>(() => compositor.RenderOffscreen(size, _ => { }));
        Thread? drawnOn = null;
        compositor.SetPreUpdateCallback(() =>
        {
            Assert.Throws<ApplicationException>(() =>
                compositor.RenderOffscreen(size, _ => throw new ApplicationException()));
            compositor.RenderOffscreen(size, drawing =>
            {
                drawing.Clear(Colors.Transparent);
                drawnOn = Thread.CurrentThread;
            });
        });
        ThreadRunHelper.RunOnDedicatedThreadAndWait(() =>
        {
            services.Timer.TriggerTick();
            Assert.Same(Thread.CurrentThread, drawnOn);
            Assert.Throws<InvalidOperationException>(() => compositor.RenderOffscreen(size, _ => { }));
        });
        compositor.SetPreUpdateCallback(null);
        Assert.Equal(initialDraws, handler.DrawCount);
    }

    [Fact]
    public void Throwing_PreUpdate_Releases_Render_Access_And_Can_Run_Again()
    {
        using var services = new CompositorTestServices();
        var handler = new Handler();
        AttachVisual(services, handler);
        var initialDraws = handler.DrawCount;
        var calls = 0;
        services.Compositor.SetPreUpdateCallback(() =>
        {
            if (++calls == 1)
            {
                throw new InvalidOperationException("pre-update failed");
            }
            handler.InvalidateContent(null);
        });

        ThreadRunHelper.RunOnDedicatedThreadAndWait(() =>
        {
            services.Timer.TriggerTick();
            Assert.Throws<InvalidOperationException>(() => handler.InvalidateContent(null));
        });
        Assert.Equal(initialDraws, handler.DrawCount);
        ThreadRunHelper.RunOnDedicatedThreadAndWait(services.Timer.TriggerTick);
        Assert.Equal(2, calls);
        Assert.Equal(initialDraws + 1, handler.DrawCount);
        services.Compositor.SetPreUpdateCallback(null);
    }

    private static CompositionCustomVisual AttachVisual(CompositorTestServices services, Handler handler)
    {
        var visual = services.Compositor.CreateCustomVisual(handler);
        visual.Size = new Vector(40, 30);
        visual.Offset = new Vector3D(50, 70, 0);
        ElementComposition.SetElementChildVisual(services.TopLevel, visual);
        services.RunJobs();
        services.Events.Rects.Clear();
        return visual;
    }

    private sealed class Handler : CompositionCustomVisualHandler
    {
        public int DrawCount { get; private set; }

        public override void OnMessage(object message) => InvalidateContent(message as Rect?);

        public void InvalidateContent(Rect? damage)
        {
            if (damage is { } rect)
            {
                Invalidate(rect);
            }
            else
            {
                Invalidate();
            }
        }

        public override void OnRender(ImmediateDrawingContext drawingContext)
        {
            DrawCount++;
        }
    }
}
