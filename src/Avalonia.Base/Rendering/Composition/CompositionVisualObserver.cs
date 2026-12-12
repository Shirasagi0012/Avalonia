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
    /// Read from the platform pre-update callback. Reports changes already applied to
    /// this target, including animation steps, shared resource changes and marker edits.
    /// </summary>
    public bool HasPendingChanges
    {
        get
        {
            _root.Compositor.VerifyAccess();
            return _root.Root?.UpdateRequested == true;
        }
    }

    /// <summary>
    /// Request a presentation of the attached target from the render thread's pre-update callback.
    /// The target can repair the acquired buffer even when the scene has no new damage.
    /// The optional callback runs once after updating the visual tree, before opening a
    /// drawing context. Return true if the platform presented the target independently.
    /// </summary>
    public void RequestPresentation(Func<bool>? tryPresent = null)
    {
        _root.Compositor.VerifyAccess();
        _root.Root?.RequestPresentation(tryPresent);
    }

    /// <summary>
    /// Find the marker of the last custom visual to paint, provided no other content
    /// can cover or modify it. The platform can identify marked custom visuals known
    /// to emit no drawing commands for this frame. Geometry and clipping are reported
    /// by <see cref="Visit(Visitor)"/>.
    /// </summary>
    public object? TopmostCustomVisual(Predicate<object> isEmpty)
    {
        _root.Compositor.VerifyAccess();
        if (_root.Root is not { Root: { } root } target ||
            target.DebugOverlays != RendererDebugOverlays.None)
            return null;

        return Find(root).Marker;

        (bool Blocks, object? Marker) Find(ServerCompositionVisual node)
        {
            if (!node.Visible || node.Opacity == 0)
                return default;
            if (node.Opacity != 1 || node.OpacityMaskBrush != null || node.Effect != null ||
                node.BackdropEffect != null || node.Cache != null || node.AdornedVisual != null ||
                node.RenderOptions != default)
                return (true, null);

            // RenderCore draws before children. Walk the entire target in reverse paint
            // order, including branches with no markers and no hit-testable content.
            var children = node.Children!.List;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                var child = Find(children[i]);
                if (child.Blocks)
                    return child;
            }

            if (node is ServerCompositionCustomVisual && _markers.TryGetValue(node, out var markers) &&
                markers.Count == 1)
                return isEmpty(markers[0]) ? default : (true, markers[0]);

            // Subclasses may implement their own RenderCore.
            if (node.GetType() == typeof(ServerCompositionContainerVisual) ||
                node is ServerCompositionDrawListVisual { DrawListIsComplete: true, HasDrawCommands: false })
                return default;

            return (true, null);
        }
    }

    /// <summary>Whether this target or a shared animation needs another render tick.</summary>
    public bool TargetNeedsAnimationTick
    {
        get
        {
            _root.Compositor.VerifyAccess();
            return _root.Root is { } target && _root.Compositor.Animations.NeedsTickFor(target);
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
            _root.Root?.RequestUpdate();
        });
    }

    public void Remove(CompositionVisual visual, object marker)
    {
        var node = visual.Server;
        visual.Compositor.PostServerJob(() =>
        {
            var markers = _markers[node];
            markers.Remove(marker);
            _root.Root?.RequestUpdate();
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
