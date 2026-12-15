using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ScrollAccel.Services;

public sealed class SmoothScrollWorker : IDisposable
{
    private const int MaxActiveImpulses = 32;
    private const int GlideFrameIntervalMs = 10;
    private const int MaxWheelChunk = 30000;

    private struct GlideImpulse
    {
        public bool Active;
        public double TotalDelta;
        public double EmittedSoFar;
        public long StartTicks;
        public double DurationSeconds;
        public double EasePower;
    }

    private readonly GlideImpulse[] _impulses = new GlideImpulse[MaxActiveImpulses];
    private readonly object _lock = new();
    private readonly AutoResetEvent _wakeEvent = new(false);
    private readonly Action<int> _injectWheelDelta;
    private readonly Thread _workerThread;
    private readonly long _frequency = Stopwatch.Frequency;

    private double _directRemainder;
    private double _glideRemainder;
    private long _pendingDirectDelta;
    private int _currentDirection;
    private volatile bool _disposed;

    public SmoothScrollWorker(Action<int>? injectWheelDelta = null)
    {
        _injectWheelDelta = injectWheelDelta ?? InjectMouseWheelNative;

        _workerThread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "ScrollAccel.SmoothScrollWorker",
            Priority = ThreadPriority.Normal
        };
        _workerThread.Start();
    }

    public void Submit(
        double targetDelta,
        bool enableSmoothMomentum,
        int glideDurationMs,
        double speedClicksPerSec = 0.0)
    {
        if (_disposed || !double.IsFinite(targetDelta) || Math.Abs(targetDelta) < 0.001)
            return;

        int direction = targetDelta > 0 ? 1 : -1;

        if (!enableSmoothMomentum || glideDurationMs <= 0)
        {
            lock (_lock)
            {
                if (_disposed) return;

                if (_currentDirection != 0 && _currentDirection != direction)
                    _directRemainder = 0;

                ClearImpulsesLocked();
                _currentDirection = direction;
                _directRemainder += targetDelta;
                int emit = (int)Math.Truncate(_directRemainder);
                _directRemainder -= emit;
                if (emit != 0)
                {
                    _pendingDirectDelta += emit;
                    _wakeEvent.Set();
                }
            }
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double safeSpeed = double.IsFinite(speedClicksPerSec) && speedClicksPerSec > 0.0 ? speedClicksPerSec : 0.0;
        double speedNorm = Math.Clamp(safeSpeed / AccelerationEngine.ReferenceMaxSpeedClicksPerSec, 0.0, 1.0);
        double baseDurationSec = Math.Clamp(glideDurationMs, 10, 300) / 1000.0;
        double durationSec = Math.Clamp(baseDurationSec * (0.35 + (0.95 * speedNorm)), 0.015, 0.450);
        double easePower = 1.8 + (2.0 * speedNorm);

        lock (_lock)
        {
            if (_disposed) return;

            if (_currentDirection != 0 && _currentDirection != direction)
            {
                // Cancel opposing momentum immediately on direction reversal
                ClearImpulsesLocked();
            }

            _currentDirection = direction;
            _directRemainder = 0;
            _pendingDirectDelta = 0;

            int slot = FindFreeSlotLocked();
            double carriedRemainder = 0.0;
            if (_impulses[slot].Active)
            {
                carriedRemainder = _impulses[slot].TotalDelta - _impulses[slot].EmittedSoFar;
            }
            _impulses[slot] = new GlideImpulse
            {
                Active = true,
                TotalDelta = targetDelta + carriedRemainder,
                EmittedSoFar = 0.0,
                StartTicks = now,
                DurationSeconds = durationSec,
                EasePower = easePower
            };

            _wakeEvent.Set();
        }
    }

    public void CancelPending()
    {
        lock (_lock)
        {
            ClearImpulsesLocked();
            _directRemainder = 0;
            _pendingDirectDelta = 0;
        }
    }

    private void ClearImpulsesLocked()
    {
        for (int i = 0; i < _impulses.Length; i++)
            _impulses[i].Active = false;
        _glideRemainder = 0;
        _currentDirection = 0;
    }

    private int FindFreeSlotLocked()
    {
        int oldestIndex = 0;
        long oldestTicks = long.MaxValue;

        for (int i = 0; i < _impulses.Length; i++)
        {
            if (!_impulses[i].Active)
                return i;

            if (_impulses[i].StartTicks < oldestTicks)
            {
                oldestTicks = _impulses[i].StartTicks;
                oldestIndex = i;
            }
        }

        // Fold oldest impulse's unemitted remainder into slot 0 so nothing is lost
        return oldestIndex;
    }

    private void WorkerLoop()
    {
        while (!_disposed)
        {
            // Sleep with 0% CPU until an impulse arrives
            _wakeEvent.WaitOne();
            if (_disposed) break;

            bool timerBoosted = false;
            try
            {
                while (!_disposed)
                {
                    int emitDelta = StepImpulses(out bool anyActive);
                    if (emitDelta != 0)
                    {
                        try
                        {
                            _injectWheelDelta(emitDelta);
                        }
                        catch
                        {
                            // Keep worker thread alive even if an injection delegate fails
                        }
                    }

                    if (!anyActive)
                        break;

                    if (!timerBoosted)
                    {
                        try
                        {
                            NativeMethods.timeBeginPeriod(1);
                            timerBoosted = true;
                        }
                        catch
                        {
                            // Ignore if unavailable in test/restricted context
                        }
                    }

                    Thread.Sleep(GlideFrameIntervalMs);
                }
            }
            finally
            {
                if (timerBoosted)
                {
                    try { NativeMethods.timeEndPeriod(1); } catch { }
                }
            }
        }
    }

    private int StepImpulses(out bool anyActive)
    {
        double stepTotal = 0.0;
        anyActive = false;

        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();

            if (_pendingDirectDelta != 0)
            {
                int directEmit = (int)Math.Clamp(_pendingDirectDelta, int.MinValue, int.MaxValue);
                _pendingDirectDelta -= directEmit;
                anyActive = _pendingDirectDelta != 0;
                return directEmit;
            }

            for (int i = 0; i < _impulses.Length; i++)
            {
                ref var imp = ref _impulses[i];
                if (!imp.Active) continue;

                double elapsed = (now - imp.StartTicks) / (double)_frequency;
                double u = Math.Clamp(elapsed / imp.DurationSeconds, 0.0, 1.0);

                // Speed-scaled ease-out: snappy settle at low speed, punchier launch + coast at high speed
                double easePower = imp.EasePower > 0.0 ? imp.EasePower : 3.0;
                double inv = 1.0 - u;
                double eased = 1.0 - Math.Pow(inv, easePower);
                double desired = imp.TotalDelta * eased;
                double delta = desired - imp.EmittedSoFar;

                imp.EmittedSoFar = desired;
                stepTotal += delta;

                if (u >= 1.0)
                    imp.Active = false;
                else
                    anyActive = true;
            }

            _glideRemainder += stepTotal;
            int emit = (int)Math.Truncate(_glideRemainder);
            _glideRemainder -= emit;

            if (!anyActive)
            {
                // Flush remaining >= 0.5 delta cleanly at end of glide
                if (Math.Abs(_glideRemainder) >= 0.5)
                {
                    int tail = (int)Math.Round(_glideRemainder);
                    emit += tail;
                    _glideRemainder -= tail;
                }
                _glideRemainder = 0;
                _currentDirection = 0;
            }

            return emit;
        }
    }

    private static unsafe void InjectMouseWheelNative(int wheelDelta)
    {
        int remaining = wheelDelta;
        while (remaining != 0)
        {
            int chunk = Math.Clamp(remaining, -MaxWheelChunk, MaxWheelChunk);
            remaining -= chunk;

            var input = new NativeMethods.INPUT
            {
                Type = NativeMethods.INPUT_MOUSE,
                Mi = new NativeMethods.MOUSEINPUT
                {
                    Dx = 0,
                    Dy = 0,
                    MouseData = unchecked((uint)chunk),
                    DwFlags = NativeMethods.MOUSEEVENTF_WHEEL,
                    Time = 0,
                    DwExtraInfo = NativeMethods.InjectedEventTag
                }
            };

            NativeMethods.SendInput(1, &input, sizeof(NativeMethods.INPUT));
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ClearImpulsesLocked();
            _directRemainder = 0;
            _pendingDirectDelta = 0;
            _wakeEvent.Set();
        }

        if (_workerThread.IsAlive)
            _workerThread.Join(1000);

        if (!_workerThread.IsAlive)
            _wakeEvent.Dispose();
    }
}
