using System;
using System.Collections.Generic;
using Avalonia.Metadata;
using Avalonia.Rendering.Composition.Server;

namespace Avalonia.Rendering.Composition;

/// <summary>
/// Observes marked visuals in paint order on the render thread. The platform visits the
/// retained tree while drawing its target, independently of damage and bitmap caching.
/// </summary>
[PrivateApi]
public sealed class CompositionVisualObserver
{
    private readonly ServerCompositionVisual _root;
    private readonly Dictionary<ServerCompositionVisual, List<object>> _markers = new();
    private readonly HashSet<ServerCompositionVisual> _ancestors = new();
    private readonly List<(RoundedRect Shape, Matrix Transform, bool Exact)> _clips = new();

    public CompositionVisualObserver(CompositionVisual root)
    {
        _root = root.Server;
    }

    /// <summary>
    /// Request a presentation of the attached target from the render thread's pre-update callback.
    /// The target can repair the acquired buffer even when the scene has no new damage.
    /// </summary>
    public void RequestPresentation()
    {
        _root.Compositor.VerifyAccess();
        _root.Root?.RequestFullRedraw();
    }

    /// <summary>Whether the shared compositor's animation clock requires another render tick.</summary>
    public bool CompositorNeedsAnimationTick
    {
        get
        {
            _root.Compositor.VerifyAccess();
            return _root.Compositor.Animations.NeedNextTick;
        }
    }

    /// <summary>Bind immutable render data to a visual in the next composition batch.</summary>
    public void Add(CompositionVisual visual, object marker)
    {
        var node = visual.Server;
        visual.Compositor.PostServerJob(() =>
        {
            if (!_markers.TryGetValue(node, out var markers))
            {
                markers = new List<object>();
                _markers.Add(node, markers);
            }
            markers.Add(marker);
        });
    }

    public void Remove(CompositionVisual visual, object marker)
    {
        var node = visual.Server;
        visual.Compositor.PostServerJob(() =>
        {
            var markers = _markers[node];
            markers.Remove(marker);
            if (markers.Count == 0)
            {
                _markers.Remove(node);
            }
        });
    }

    /// <summary>Clip data is valid only for the duration of the callback.</summary>
    public delegate void Visitor(object marker, Vector size, Matrix transform, double opacity, bool preservesOpacity,
        IReadOnlyList<(RoundedRect Shape, Matrix Transform, bool Exact)> clips);

    /// <summary>Visit visible marked visuals in target-local logical coordinates.</summary>
    public void Visit(Visitor visitor)
    {
        _root.Compositor.VerifyAccess();
        _ancestors.Clear();
        _clips.Clear();
        foreach (var visual in _markers.Keys)
        {
            for (var node = visual; node != null && _ancestors.Add(node); node = node.Parent)
            {
            }
        }
        Visit(_root, Matrix.Identity, 1, true, visitor);
    }

    private void Visit(ServerCompositionVisual node, Matrix transform, double opacity, bool preservesOpacity, Visitor visitor)
    {
        if (!node.Visible)
        {
            return;
        }
        if (node.OwnTransform is { } local)
        {
            transform = local * transform;
        }
        opacity *= node.Opacity;
        preservesOpacity &= node.OpacityMaskBrush is null && node.Effect is null;
        var depth = _clips.Count;
        if (node.ClipToBounds)
        {
            _clips.Add((new RoundedRect(new Rect(0, 0, node.Size.X, node.Size.Y), node.BoundsClipRadius),
                transform, true));
        }
        if (node.RectangularClip is { } rectangle)
        {
            _clips.Add((rectangle.Shape, rectangle.Transform * transform, true));
        }
        else if (node.Clip is { } clip)
        {
            _clips.Add((new RoundedRect(clip.Bounds), transform, false));
        }
        if (_markers.TryGetValue(node, out var markers))
        {
            foreach (var marker in markers)
            {
                visitor(marker, node.Size, transform, opacity, preservesOpacity, _clips);
            }
        }
        foreach (var child in node.Children!.List)
        {
            if (_ancestors.Contains(child))
            {
                Visit(child, transform, opacity, preservesOpacity, visitor);
            }
        }
        _clips.RemoveRange(depth, _clips.Count - depth);
    }
}

internal sealed record CompositionRectangleClip(RoundedRect Shape, Matrix Transform);
