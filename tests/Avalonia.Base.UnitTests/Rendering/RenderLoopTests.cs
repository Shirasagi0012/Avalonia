using System;
using Avalonia.Rendering;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Base.UnitTests.Rendering;

public class RenderLoopTests : ScopedTestBase
{
    [Fact]
    public void Background_Wakeup_Rearms_An_Idle_Timer()
    {
        var timer = new CompositorTestServices.ManualRenderTimer();
        var loop = RenderLoop.FromTimer(timer);
        var calls = 0;
        loop.Add(new IdleTask(() => calls++));
        timer.TriggerTick();
        Assert.Null(timer.Tick);

        ThreadRunHelper.RunOnDedicatedThreadAndWait(loop.Wakeup);
        Assert.NotNull(timer.Tick);
        timer.TriggerTick();
        Assert.Equal(2, calls);
        Assert.Null(timer.Tick);
    }

    [Fact]
    public void Wakeup_During_Render_Keeps_The_Next_Tick_Armed()
    {
        var timer = new CompositorTestServices.ManualRenderTimer();
        var loop = RenderLoop.FromTimer(timer);
        var calls = 0;
        var wokeDuringRender = false;
        loop.Add(new IdleTask(() =>
        {
            if (++calls == 1)
            {
                var wakeup = ThreadRunHelper.RunOnDedicatedThread(loop.Wakeup);
                wokeDuringRender = wakeup.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            }
        }));

        timer.TriggerTick();
        Assert.True(wokeDuringRender);
        Assert.NotNull(timer.Tick);
        timer.TriggerTick();
        Assert.Equal(2, calls);
        Assert.Null(timer.Tick);
    }

    [Fact]
    public void Replacing_The_Last_Task_During_Render_Preserves_Its_First_Tick()
    {
        var timer = new CompositorTestServices.ManualRenderTimer();
        var loop = RenderLoop.FromTimer(timer);
        var calls = 0;
        var next = new IdleTask(() => calls++);
        IRenderLoopTask first = null!;
        first = new IdleTask(() =>
        {
            loop.Remove(first);
            loop.Add(next);
        });
        loop.Add(first);

        timer.TriggerTick();
        Assert.NotNull(timer.Tick);
        timer.TriggerTick();
        Assert.Equal(1, calls);
        Assert.Null(timer.Tick);
    }

    private sealed class IdleTask(Action render) : IRenderLoopTask
    {
        public bool Render()
        {
            render();
            return false;
        }
    }
}
