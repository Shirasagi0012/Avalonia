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
        var visual = services.Compositor.CreateCustomVisual(handler);
        visual.Size = new Vector(40, 30);
        visual.Offset = new Vector3D(50, 70, 0);
        ElementComposition.SetElementChildVisual(services.TopLevel, visual);
        services.RunJobs();
        services.Events.Rects.Clear();
        var initialDraws = handler.DrawCount;

        var damage = new Rect(3, 5, 9, 7);
        visual.SendHandlerMessage(localDamage ? damage : "all");
        services.AssertRects(localDamage ? new Rect(53, 75, 9, 7) : new Rect(50, 70, 40, 30));
        Assert.Equal(initialDraws + 1, handler.DrawCount);

        services.AssertRects();
        Assert.Equal(initialDraws + 1, handler.DrawCount);
    }

    private sealed class Handler : CompositionCustomVisualHandler
    {
        public int DrawCount { get; private set; }

        public override void OnMessage(object message)
        {
            if (message is Rect damage)
            {
                Invalidate(damage);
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
