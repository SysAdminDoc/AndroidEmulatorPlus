using System.Collections.Concurrent;

namespace AndroidEmulatorPlus.Services;

/// <summary>
/// Keeps track of the work that goes on in the background, so closing the app can cancel it and wait for it.
/// Pass <see cref="Stopping"/> to anything that takes a while, and hand every task nobody awaits to <see cref="Track"/>.
/// </summary>
public sealed class AppLifetime
{
    private readonly LogService _log;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<Task, byte> _work = new();

    public AppLifetime(LogService log) => _log = log;

    /// <summary>Canceled when the app starts to close.</summary>
    public CancellationToken Stopping => _stopping.Token;

    /// <summary>A token source for one operation that closing the app cancels too.</summary>
    public CancellationTokenSource Link() => CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);

    /// <summary>Takes over a task nobody awaits. A failure goes to the log.</summary>
    public void Track(Task work)
    {
        var watched = WatchAsync(work);
        _work.TryAdd(watched, 0);
        _ = watched.ContinueWith(t => _work.TryRemove(t, out _), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Cancels the work, then waits until all of it, and the running commands, have finished and cleaned up.
    /// False when something was still busy after <paramref name="limit"/>.
    /// </summary>
    public async Task<bool> StopAsync(IEnumerable<Task> commands, TimeSpan limit)
    {
        // Listed before the cancel, which can end some of them on the spot.
        var running = commands.Where(c => !c.IsCompleted).Select(WatchAsync).ToList();
        await _stopping.CancelAsync();
        var deadline = DateTime.UtcNow + limit;
        // Work that ends can start other work on its way out, so this looks again until there's none left.
        while (running.Concat(_work.Keys).Where(t => !t.IsCompleted).ToList() is { Count: > 0 } left)
        {
            var rest = deadline - DateTime.UtcNow;
            if (rest <= TimeSpan.Zero) return false;
            try { await Task.WhenAll(left).WaitAsync(rest); }
            catch (TimeoutException) { return false; }
        }
        return true;
    }

    private async Task WatchAsync(Task work)
    {
        try { await work.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log.Warning($"A background task failed: {ex.Message}"); }
    }
}
