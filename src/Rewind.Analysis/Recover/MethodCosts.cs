using System.Collections.Concurrent;
using System.Diagnostics;

namespace Rewind.Analysis.Recover;

/// <summary>
/// REWIND_METHOD_COSTS=&lt;file&gt;: what each method costs to recover, to find the few that cost most of the time or the
/// memory. The file gets a line for each method that took a second or allocated a gigabyte, and every five seconds the
/// methods being worked on for longer than that - one that never ends is only seen there.
/// </summary>
internal sealed class MethodCosts : IDisposable
{
    private sealed class Current
    {
        public int Method = -1, Thread;
        public long Began, Allocated;
    }

    private readonly StreamWriter _file;
    private readonly Func<int, string>? _name;
    private readonly ConcurrentDictionary<int, Current> _current = new();
    private readonly Timer _timer;
    private readonly long _start = Stopwatch.GetTimestamp();

    private MethodCosts(string path, Func<int, string>? name)
    {
        _file = new StreamWriter(path) { AutoFlush = true };
        _name = name;
        _timer = new Timer(_ => Look(), null, 5000, 5000);
    }

    public static MethodCosts? Start(Func<int, string>? name) =>
        Environment.GetEnvironmentVariable("REWIND_METHOD_COSTS") is { Length: > 0 } path ? new MethodCosts(path, name) : null;

    private string Name(int method) => _name?.Invoke(method) ?? "#" + method;
    private static double Seconds(long ticks) => ticks / (double)Stopwatch.Frequency;

    public void Begin(int method)
    {
        Current c = _current.GetOrAdd(Environment.CurrentManagedThreadId, id => new Current { Thread = id });
        (c.Began, c.Allocated) = (Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());
        c.Method = method;
    }

    public void End()
    {
        Current c = _current[Environment.CurrentManagedThreadId];
        double seconds = Seconds(Stopwatch.GetTimestamp() - c.Began), gigabytes = (GC.GetAllocatedBytesForCurrentThread() - c.Allocated) / 1e9;
        int method = c.Method;
        c.Method = -1;
        if (seconds >= 1 || gigabytes >= 1)
            lock (_file) _file.WriteLine($"done\t{Seconds(Stopwatch.GetTimestamp() - _start):F0}\t{seconds:F1}\t{gigabytes:F2}\t{Name(method)}");
    }

    private void Look()
    {
        lock (_file)
        {
            GCMemoryInfo memory = GC.GetGCMemoryInfo();
            _file.WriteLine($"heap\t{Seconds(Stopwatch.GetTimestamp() - _start):F0}\t{GC.GetTotalMemory(false) / 1e9:F2}\t{memory.HeapSizeBytes / 1e9:F2}\tload {memory.MemoryLoadBytes / 1e9:F1} of {memory.TotalAvailableMemoryBytes / 1e9:F1}");
            foreach (Current c in _current.Values)
                if (c.Method is >= 0 and var method && Seconds(Stopwatch.GetTimestamp() - c.Began) is >= 5 and var seconds)
                    _file.WriteLine($"busy\t{Seconds(Stopwatch.GetTimestamp() - _start):F0}\t{seconds:F0}\t\t{Name(method)}");
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_file) _file.Dispose();
    }
}
