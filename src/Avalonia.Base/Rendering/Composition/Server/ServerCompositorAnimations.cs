using System.Collections.Generic;

namespace Avalonia.Rendering.Composition.Server;

internal class ServerCompositorAnimations
{
    private readonly HashSet<IServerClockItem> _clockItems = new();
    private readonly List<IServerClockItem> _clockItemsToUpdate = new();
    private readonly HashSet<ServerObjectAnimations> _dirtyAnimatedObjects = new();
    private readonly Queue<ServerObjectAnimations> _dirtyAnimatedObjectQueue = new();

    public void Clear()
    {
        _clockItems.Clear();
        _clockItemsToUpdate.Clear();
        _dirtyAnimatedObjects.Clear();
        _dirtyAnimatedObjectQueue.Clear();
    }

    public void AddToClock(IServerClockItem item) =>
        _clockItems.Add(item);

    public void RemoveFromClock(IServerClockItem item) =>
        _clockItems.Remove(item);

    public void Process()
    {
        foreach (var animation in _clockItems)
            _clockItemsToUpdate.Add(animation);

        foreach (var animation in _clockItemsToUpdate)
            animation.OnTick();

        _clockItemsToUpdate.Clear();

        while (_dirtyAnimatedObjectQueue.Count > 0)
        {
            var animation = _dirtyAnimatedObjectQueue.Dequeue();
            _dirtyAnimatedObjects.Remove(animation);
            animation.EvaluateAnimations();
        }

        _dirtyAnimatedObjects.Clear();
    }

    public bool NeedNextTick => _clockItems.Count > 0;

    public bool NeedsTickFor(ServerCompositionTarget target)
    {
        foreach (var item in _clockItems)
        {
            if (item.ExclusiveTarget is not { } owner || owner == target)
            {
                return true;
            }
        }
        return false;
    }

    public void AddDirtyAnimatedObject(ServerObjectAnimations obj)
    {
        if (_dirtyAnimatedObjects.Add(obj))
            _dirtyAnimatedObjectQueue.Enqueue(obj);
    }
}
