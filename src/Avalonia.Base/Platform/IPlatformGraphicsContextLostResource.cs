using System;
using Avalonia.Metadata;

namespace Avalonia.Platform;

/// <summary>A graphics resource that supports retirement after loss of its creating context.</summary>
[PrivateApi]
public interface IPlatformGraphicsContextLostResource
{
    /// <summary>Releases remaining ownership without binding the lost context or issuing GPU commands.</summary>
    void Abandon();

    internal static void Abandon(IDisposable? resource)
    {
        if (resource is IPlatformGraphicsContextLostResource lost)
            lost.Abandon();
        else if (resource != null)
            throw new PlatformGraphicsContextLostException();
    }
}
