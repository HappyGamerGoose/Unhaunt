using System.Runtime.ExceptionServices;

namespace Cleaner.Core;

/// <summary>
/// Looks at many things at once and answers in the old order, as if one had been looked at after the other. Only for looking:
/// what changes something, and what decides, stays one after the other.
/// </summary>
public static class InParallel
{
    /// <summary>Enough to keep a drive busy, and never the whole processor.</summary>
    public static int Workers { get; } = Math.Clamp(Environment.ProcessorCount - 2, 2, 8);

    /// <param name="atLeast">Below this many, one thread is quicker.</param>
    public static R[] Map<T, R>(IReadOnlyList<T> items, Func<T, R> look, CancellationToken stop = default, int atLeast = 16)
    {
        var results = new R[items.Count];
        if (items.Count < atLeast)
        {
            for (var i = 0; i < results.Length; i++) { stop.ThrowIfCancellationRequested(); results[i] = look(items[i]); }
            return results;
        }
        var gate = new Lock();
        var (at, error) = (int.MaxValue, (Exception?)null);
        Parallel.For(0, results.Length, new ParallelOptions { MaxDegreeOfParallelism = Workers, CancellationToken = stop }, (i, loop) =>
        {
            try { results[i] = look(items[i]); }
            catch (Exception x)
            {
                lock (gate) if (i < at) (at, error) = (i, x);
                loop.Break(); // everything before it is still looked at, so the first error is the one that counts
            }
        });
        if (error is not null) ExceptionDispatchInfo.Throw(error);
        return results;
    }

    /// <summary>Hands out each answer as soon as it and all before it are there. Nobody waits for work that no thread has begun.</summary>
    public static IEnumerable<R> InOrder<T, R>(IReadOnlyList<T> items, Func<T, R> look, CancellationToken stop = default)
    {
        var slots = new Slot<R>[items.Count];
        for (var i = 0; i < slots.Length; i++) slots[i] = new Slot<R>();
        var next = -1;
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var ended = over.Token;
        void Help()
        {
            for (int i; !ended.IsCancellationRequested && (i = Interlocked.Increment(ref next)) < slots.Length;)
            {
                var at = i;
                if (slots[at].Claim()) slots[at].Fill(() => look(items[at]));
            }
        }
        for (var n = Math.Min(Workers, slots.Length - 1); n > 0; n--) _ = Task.Run(Help, CancellationToken.None);
        try
        {
            for (var i = 0; i < slots.Length; i++)
            {
                stop.ThrowIfCancellationRequested();
                var at = i;
                if (slots[at].Claim()) slots[at].Fill(() => look(items[at]));
                var answer = slots[at].Wait();
                slots[at] = null!; // a long list must not hold every answer until the end
                yield return answer;
            }
        }
        finally { over.Cancel(); }
    }

    /// <summary>One answer, or the error that came instead.</summary>
    public sealed class Slot<R>
    {
        private int _taken;
        private bool _done;
        private R _value = default!;
        private ExceptionDispatchInfo? _error;

        public bool Claim() => Interlocked.Exchange(ref _taken, 1) == 0;

        public void Fill(Func<R> look)
        {
            try { _value = look(); }
            catch (Exception x) { _error = ExceptionDispatchInfo.Capture(x); }
            lock (this) { _done = true; Monitor.PulseAll(this); }
        }

        /// <summary>For the thread that filled it. Nothing when there was an error.</summary>
        public R? Found => _value;

        public R Wait()
        {
            lock (this) while (!_done) Monitor.Wait(this);
            _error?.Throw();
            return _value;
        }
    }
}
