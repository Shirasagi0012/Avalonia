namespace Avalonia.Rendering.Composition.Server;

internal interface IServerClockItem
{
    // A null target means the item may affect more than one output.
    ServerCompositionTarget? ExclusiveTarget { get; }
    void OnTick();
}
