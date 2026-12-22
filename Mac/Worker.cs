using System.Collections.Concurrent;

namespace Tidy;

/// <summary>
/// One background thread for system calls that can hang (icons, files on a server that is gone). Then only this thread waits, never
/// the screens, and everybody who asked gets a substitute answer in time. A thread that doesn't come back is replaced a few times
/// at most; after that, questions are answered with the substitute at once until one of the lost ones returns.
/// </summary>
public sealed class Worker
{
    sealed class Line { public readonly BlockingCollection<Func<bool>> Jobs = new(); public long Since; public bool Lost; }   // Since: when the running job began, 0 = none

    readonly string _name; readonly int _patience; readonly object _gate = new();
    Line _line; int _spares; bool _doubt; static int _running;

    /// <summary>Some call is still running somewhere: the usual way out of the app could wait for it for ever.</summary>
    public static bool AnyRunning => Volatile.Read(ref _running) > 0;

    public Worker(string name, int patienceMs, int spares = 3) { _name = name; _patience = patienceMs; _spares = spares; _line = Start(); }

    Line Start()
    {
        var line = new Line();
        new Thread(() =>
        {
            foreach (var job in line.Jobs.GetConsumingEnumerable())
            {
                lock (_gate) line.Since = Environment.TickCount64;
                Interlocked.Increment(ref _running); bool ran = job(); Interlocked.Decrement(ref _running);
                lock (_gate) { line.Since = 0; if (ran) _doubt = false; if (line.Lost) _spares++; }   // it was only slow
            }
        }) { IsBackground = true, Name = _name }.Start();
        return line;
    }

    long Waits => _line.Since == 0 ? 0 : Environment.TickCount64 - _line.Since;

    /// <summary>False since a call took too long, until one comes back.</summary>
    public bool Healthy { get { lock (_gate) return !_doubt && Waits <= _patience; } }

    /// <summary>The running job is given up: a new thread takes over what waits behind it. False if there have been too many.</summary>
    bool Replace()
    {
        if (_spares == 0) return false;
        _spares--; var old = _line; old.Lost = true; _line = Start();
        while (old.Jobs.TryTake(out var job)) _line.Jobs.Add(job);
        old.Jobs.CompleteAdding();
        return true;
    }

    /// <summary>The answer, or <paramref name="otherwise"/> after an error or when it takes longer than <paramref name="ms"/>.</summary>
    public async Task<T> Ask<T>(Func<T> job, T otherwise, int ms)
    {
        bool late = false;
        var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (Waits > _patience) { _doubt = true; if (!Replace()) return otherwise; }
            // in doubt only one at a time tries; the others don't wait for the same thing
            if (_doubt && (_line.Since != 0 || _line.Jobs.Count > 0)) return otherwise;
            // a job nobody waits for any more is not started
            _line.Jobs.Add(() =>
            {
                if (Volatile.Read(ref late)) return false;
                try { answer.TrySetResult(job()); } catch (Exception e) { App.LogError(e); answer.TrySetResult(otherwise); }
                return true;
            });
        }
        if (await Task.WhenAny(answer.Task, Task.Delay(ms)).ConfigureAwait(false) == answer.Task) return answer.Task.Result;
        Volatile.Write(ref late, true);
        lock (_gate) if (Waits >= Math.Min(ms, _patience) / 2) _doubt = true;   // not when it only had to queue
        return otherwise;
    }
}
