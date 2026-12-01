using System;

namespace Avalonia.Rendering.Composition.Transport;

internal readonly record struct CompositionJob(Action Execute, Action? OnShutdown);
