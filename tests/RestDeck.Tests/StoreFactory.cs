using RestDeck.Models;
using RestDeck.Services;

namespace RestDeck.Tests;

/// <summary>Collects scheduled callbacks so tests can run the simulated clock deterministically.</summary>
public sealed class FakeScheduler
{
    readonly Queue<Action> _pending = new();

    public IDisposable Schedule(TimeSpan _, Action callback)
    {
        _pending.Enqueue(callback);
        return new Noop();
    }

    public int RunAll(int max = 100)
    {
        int n = 0;
        while (_pending.Count > 0 && n++ < max) _pending.Dequeue()();
        return n;
    }

    sealed class Noop : IDisposable { public void Dispose() { } }
}

public static class StoreFactory
{
    /// <summary>A started store over an in-memory config and a fake runner; <c>UiPost</c> is null so UI work runs inline.</summary>
    public static (AppStore Store, FakeResticRunner Runner, MemoryConfigStore Config, FakeScheduler Clock) Create(
        AppConfig? config = null, IReadOnlyList<TaskRecord>? tasks = null, Func<DateTimeOffset>? now = null)
    {
        // A headless UI test that ran earlier on this xunit thread leaves its dispatcher bound to the thread, and a
        // State<T> created here would capture it and post (never apply) the writes that jobs make from pool threads.
        AwAUI.UI.Reactive.CurrentThreadDispatcher = null;
        var configStore = new MemoryConfigStore(config, tasks);
        var runner = new FakeResticRunner();
        var clock = new FakeScheduler();
        var store = new AppStore(configStore, runner, now) { Scheduler = clock.Schedule, ClipboardWriter = _ => { } };
        store.Start();
        runner.Calls.Clear(); // Start refreshes every repo; tests see only the calls they trigger
        return (store, runner, configStore, clock);
    }
}
