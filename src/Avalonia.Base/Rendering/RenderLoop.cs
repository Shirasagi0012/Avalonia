using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Logging;
using Avalonia.Metadata;
using Avalonia.Threading;

namespace Avalonia.Rendering
{
    /// <summary>
    /// Provides factory methods for creating <see cref="IRenderLoop"/> instances.
    /// </summary>
    [PrivateApi]
    public static class RenderLoop
    {
        /// <summary>
        /// Creates an <see cref="IRenderLoop"/> from an <see cref="IRenderTimer"/>.
        /// </summary>
        public static IRenderLoop FromTimer(IRenderTimer timer) => new DefaultRenderLoop(timer);

        /// <summary>
        /// Creates a loop for an event-driven timer. Each explicit wake requests a service tick,
        /// including wakes received while the timer remains armed for a future display frame.
        /// </summary>
        public static IRenderLoop FromTimer(IRenderTimer timer, Action requestTick) =>
            new DefaultRenderLoop(timer, requestTick);
    }

    /// <summary>
    /// Default implementation of the application render loop.
    /// </summary>
    /// <remarks>
    /// The render loop is responsible for advancing the animation timer and updating the scene
    /// graph for visible windows. It owns the sleep/wake state machine: setting
    /// <see cref="IRenderTimer.Tick"/> to a non-null callback to start the timer and to null to
    /// stop it, under a lock so that timer implementations never see concurrent changes.
    /// </remarks>
    internal class DefaultRenderLoop : IRenderLoop
    {
        private enum TimerState
        {
            Idle,
            Running,
            WakeupPending
        }

        private readonly List<IRenderLoopTask> _items = new List<IRenderLoopTask>();
        private readonly List<IRenderLoopTask> _itemsCopy = new List<IRenderLoopTask>();
        private Action<TimeSpan> _tick;
        private readonly IRenderTimer _timer;
        private readonly Action? _requestTick;
        private readonly object _timerLock = new();
        private int _inTick;
        private volatile bool _hasItems;
        private TimerState _timerState;
        
        /// <summary>
        /// Initializes a new instance of the <see cref="DefaultRenderLoop"/> class.
        /// </summary>
        /// <param name="timer">The render timer.</param>
        /// <param name="requestTick">Signals explicit work to an event-driven timer.</param>
        public DefaultRenderLoop(IRenderTimer timer, Action? requestTick = null)
        {
            _timer = timer;
            _requestTick = requestTick;
            _tick = TimerTick;
        }

        /// <inheritdoc/>
        public void Add(IRenderLoopTask i)
        {
            _ = i ?? throw new ArgumentNullException(nameof(i));
            Dispatcher.UIThread.VerifyAccess();

            bool shouldStart;
            lock (_items)
            {
                _items.Add(i);
                shouldStart = _items.Count == 1;
            }

            if (shouldStart)
            {
                _hasItems = true;
                Wakeup();
            }
        }

        /// <inheritdoc/>
        public void Remove(IRenderLoopTask i)
        {
            _ = i ?? throw new ArgumentNullException(nameof(i));
            Dispatcher.UIThread.VerifyAccess();

            bool shouldStop;
            lock (_items)
            {
                _items.Remove(i);
                shouldStop = _items.Count == 0;
            }

            if (shouldStop)
            {
                _hasItems = false;
                lock (_timerLock)
                {
                    if (_timerState != TimerState.Idle)
                    {
                        _timerState = TimerState.Idle;
                        _timer.Tick = null;
                    }
                }
            }
        }

        /// <inheritdoc />
        public bool RunsInBackground => _timer.RunsInBackground;

        internal IRenderTimer Timer => _timer;

        /// <inheritdoc />
        public void Wakeup()
        {
            lock (_timerLock)
            {
                if (!_hasItems)
                {
                    return;
                }

                // A tick for a removed task can still be finishing when the timer is rearmed.
                var startTimer = _timerState == TimerState.Idle;
                _timerState = TimerState.WakeupPending;
                if (startTimer)
                {
                    _timer.Tick = _tick;
                }
            }
            _requestTick?.Invoke();
        }

        private void TimerTick(TimeSpan time)
        {
            if (Interlocked.CompareExchange(ref _inTick, 1, 0) == 0)
            {
                try
                {
                    // Consume any pending wakeup — this tick will process its work.
                    // Only wakeups arriving during task execution will keep the timer running.
                    // Also drop late ticks that arrive after the timer was stopped.
                    lock (_timerLock)
                    {
                        if (_timerState == TimerState.Idle)
                        {
                            return;
                        }
                        _timerState = TimerState.Running;
                    }

                    lock (_items)
                    {
                        _itemsCopy.Clear();
                        _itemsCopy.AddRange(_items);
                    }

                    var wantsNextTick = false;
                    for (int i = 0; i < _itemsCopy.Count; i++)
                    {
                        wantsNextTick |= _itemsCopy[i].Render();
                    }
                    
                    _itemsCopy.Clear();

                    if (!wantsNextTick)
                    {
                        lock (_timerLock)
                        {
                            if (_timerState == TimerState.Running)
                            {
                                _timerState = TimerState.Idle;
                                _timer.Tick = null;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.TryGet(LogEventLevel.Error, LogArea.Visual)?.Log(this, "Exception in render loop: {Error}", ex);
                }
                finally
                {
                    Interlocked.Exchange(ref _inTick, 0);
                }
            }
        }
    }
}
