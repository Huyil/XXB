namespace XXB.Windows.Input;

internal sealed class InputActionGate
{
    private readonly object sync = new();
    private int paused;

    internal bool IsPaused => Volatile.Read(ref paused) != 0;

    internal bool TryRun(Action action, bool allowWhenPaused = false)
    {
        lock (sync)
        {
            if (Volatile.Read(ref paused) != 0 && !allowWhenPaused)
                return false;

            action();
            return true;
        }
    }

    internal bool TryRun(Func<bool> action, out bool result, bool allowWhenPaused = false)
    {
        lock (sync)
        {
            if (Volatile.Read(ref paused) != 0 && !allowWhenPaused)
            {
                result = false;
                return false;
            }

            result = action();
            return true;
        }
    }

    internal void Pause(Action releaseInputs)
    {
        Interlocked.Exchange(ref paused, 1);
        try
        {
            // Close first so no new actions start, then release controller state without a lock inversion.
            releaseInputs();
        }
        finally
        {
            lock (sync) { }
        }
    }

    internal void Resume()
    {
        lock (sync)
            Volatile.Write(ref paused, 0);
    }
}
