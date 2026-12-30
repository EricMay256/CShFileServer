namespace TestProject.FileSystem;

/// <summary>
/// At most N recursive searches at once, across all clients. A search waits for a slot; a client that gives up while
/// waiting (navigates away, types another letter) cancels its wait and never touches the disk.
/// </summary>
public sealed class SearchThrottle(int maxConcurrent)
{
    private readonly SemaphoreSlim _slots = new(maxConcurrent, maxConcurrent);

    /// <summary>Waits for a slot; dispose the result to free it.</summary>
    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _slots.WaitAsync(ct);
        return new Slot(_slots);
    }

    private sealed class Slot(SemaphoreSlim slots) : IDisposable
    {
        private int _freed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _freed, 1) == 0) slots.Release();
        }
    }
}
