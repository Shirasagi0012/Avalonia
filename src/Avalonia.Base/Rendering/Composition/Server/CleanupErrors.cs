using System;
using System.Collections.Generic;

namespace Avalonia.Rendering.Composition.Server;

internal struct CleanupErrors
{
    private List<Exception>? _errors;
    public Exception? Exception => _errors?.Count switch
    {
        null => null,
        1 => _errors[0],
        _ => new AggregateException(_errors)
    };

    public void Add(Exception error) => (_errors ??= new()).Add(error);

    public void Attempt(Action cleanup)
    {
        try
        {
            cleanup();
        }
        catch (Exception error)
        {
            Add(error);
        }
    }
}
