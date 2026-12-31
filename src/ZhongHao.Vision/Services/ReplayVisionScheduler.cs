using System.Collections.Concurrent;

namespace ZhongHao.Vision.Services;

// Only a sequential offline manifest owns this scheduler. Native image operators
// maintain per-thread buffers. Keep the same worker for all steps and all rows,
// then let it exit when the run stops. No live camera or PLC calls are queued.
internal sealed class ReplayVisionScheduler : TaskScheduler, IDisposable
{
    private readonly BlockingCollection<Task> _queue = new(1);
    private readonly Thread _worker;

    public ReplayVisionScheduler()
    {
        _worker = new Thread(Run) { IsBackground = true, Name = "LocVison offline vision" };
        _worker.Start();
    }

    internal Task<T> ExecuteAsync<T>(Func<T> work, CancellationToken token) =>
        Task.Factory.StartNew(work, token,
            TaskCreationOptions.DenyChildAttach | TaskCreationOptions.HideScheduler, this);

    public override int MaximumConcurrencyLevel => 1;
    protected override IEnumerable<Task> GetScheduledTasks() => _queue.ToArray();
    protected override bool TryExecuteTaskInline(Task task, bool previouslyQueued) => false;
    protected override void QueueTask(Task task)
    {
        // The caller awaits the previous operation before submitting the next.
        if (!_queue.TryAdd(task)) throw new InvalidOperationException("上一项离线检测尚未取出。");
    }

    private void Run()
    {
        foreach (var task in _queue.GetConsumingEnumerable())
            TryExecuteTask(task);
    }

    public void Dispose()
    {
        // Invoked after the last operation is awaited (also on cancel or failure).
        _queue.CompleteAdding();
        _worker.Join();
        _queue.Dispose();
    }
}
