using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Openza.Tasks.Tests;

// The app runs a view model on its window thread, one update at a time. xUnit does not: progress posted
// during a sync then runs on several threads at once and changes the view model's collections mid-read.
// "await ui.SwitchTo()" moves the rest of a test onto one thread, as in the app, without a window.
internal sealed class TestUiThread : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

    public TestUiThread()
    {
        new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state);
        }) { IsBackground = true }.Start();
    }

    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

    public Switch SwitchTo() => new(this);

    public void Dispose() => _queue.CompleteAdding();

    public readonly struct Switch(TestUiThread thread) : INotifyCompletion
    {
        public Switch GetAwaiter() => this;
        public bool IsCompleted => false;
        public void OnCompleted(Action continuation) => thread.Post(static state => ((Action)state!)(), continuation);
        public void GetResult() { }
    }
}
