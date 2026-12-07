using System;

namespace Avalonia.Threading;

/// <summary>
/// Represents the method that will handle the <see cref="Dispatcher.UnhandledException"/> event.
/// </summary>
public delegate void DispatcherUnhandledExceptionEventHandler(object sender, DispatcherUnhandledExceptionEventArgs e);

/// <summary>
/// Provides data for the <see cref="Dispatcher.UnhandledException"/> event.
/// </summary>
public sealed class DispatcherUnhandledExceptionEventArgs : DispatcherEventArgs
{
    private Exception? _exception;
    private bool _handled;

    internal DispatcherUnhandledExceptionEventArgs(Dispatcher dispatcher) : base(dispatcher)
    {
    }

    /// <summary>
    /// Gets the exception that was raised when executing code by way of the dispatcher.
    /// This value is available during the event callback.
    /// </summary>
    public Exception Exception => _exception!;
    
    /// <summary>
    /// Gets or sets whether the exception event has been handled.
    /// </summary>
    public bool Handled
    {
        get
        {
            return _handled;
        }
        set
        {
            // Only allow to be set true.
            if (value)
            {
                _handled = value;
            }
        }
    }

    internal (Exception? Exception, bool Handled) State
    {
        get => (_exception, _handled);
        set => (_exception, _handled) = value;
    }
}
