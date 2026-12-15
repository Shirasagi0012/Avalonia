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

    /// <summary>How the visual and its ancestors consume the visual's content.</summary>
    public readonly record struct ContentProperties(bool PreservesOpacity, bool CanClipToViewport);

    /// <summary>Clip data is valid only for the duration of the callback.</summary>
    public delegate void Visitor(object marker, Vector size, Matrix transform, double opacity, ContentProperties content,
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
        if (_root.Root?.Root is { } root)
            Visit(root, Matrix.Identity, 1, new ContentProperties(true, true), visitor);
    }

    private void Visit(ServerCompositionVisual node, Matrix transform, double opacity, ContentProperties content, Visitor visitor)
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
        // A mask changes coverage without expanding the source footprint. Effects can
        // sample outside the viewport, and a resampled cache can move without repainting.
        content = new ContentProperties(
            content.PreservesOpacity && node.OpacityMaskBrush is null && node.Effect is null && node.Cache is null,
            content.CanClipToViewport && node.Effect is null && node.Cache is null);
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
                visitor(marker, node.Size, transform, opacity, content, _clips);
            }
        }
        foreach (var child in node.Children!.List)
        {
            if (_ancestors.Contains(child))
            {
                Visit(child, transform, opacity, content, visitor);
            }
        }
        _clips.RemoveRange(depth, _clips.Count - depth);
    }
}

internal sealed record CompositionRectangleClip(RoundedRect Shape, Matrix Transform);
