using System.Collections.Concurrent;

namespace Tidy;

/// <summary>
/// One background thread for system calls that can hang (icons, files on a server that is gone). Then only this thread waits, never
/// the screens, and everybody who asked gets a substitute answer in time. The same as in Toolbelt.
/// </summary>
public sealed class Worker
{
    readonly BlockingCollection<Action> _jobs = new();
    readonly int _patience;
    long _since;   // when the running job began, 0 = none

    public Worker(string name, int patienceMs)
    {
        _patience = patienceMs;
        new Thread(() =>
        {
            foreach (var job in _jobs.GetConsumingEnumerable())
            {
                Interlocked.Exchange(ref _since, Environment.TickCount64);
                try { job(); } finally { Interlocked.Exchange(ref _since, 0); }
            }
        }) { IsBackground = true, Name = name }.Start();
    }

    /// <summary>A job doesn't come to an end: new ones are answered at once with the substitute instead of queueing up.</summary>
    public bool Stuck => Interlocked.Read(ref _since) is var t && t != 0 && Environment.TickCount64 - t > _patience;

    /// <summary>The answer, or <paramref name="otherwise"/> after an error or when it takes longer than <paramref name="ms"/>.</summary>
    public async Task<T> Ask<T>(Func<T> job, T otherwise, int ms)
    {
        if (Stuck) return otherwise;
        bool late = false;
        var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        // a job nobody waits for any more is not started
        _jobs.Add(() => { try { answer.TrySetResult(Volatile.Read(ref late) ? otherwise : job()); } catch (Exception e) { App.LogError(e); answer.TrySetResult(otherwise); } });
        if (await Task.WhenAny(answer.Task, Task.Delay(ms)).ConfigureAwait(false) == answer.Task) return answer.Task.Result;
        Volatile.Write(ref late, true);
        return otherwise;
    }
}
