namespace AnyFS.Sources.Jmap;

/// <summary>
/// Work over items, so many at a time: what <c>Parallel.ForEachAsync</c> does, without System.Threading.Tasks.Parallel,
/// which the trimmed host does not carry (anyfs plugin check). The first failure cancels the rest and is thrown.
/// </summary>
internal static class Bounded
{
    public static async Task ForEachAsync<T>(IEnumerable<T> items, int atATime, CancellationToken ct, Func<T, CancellationToken, ValueTask> work)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(atATime);
        var running = new List<Task>();
        foreach (var item in items)
        {
            await gate.WaitAsync(linked.Token).ConfigureAwait(false);
            running.Add(RunAsync(item));
        }

        await Task.WhenAll(running).ConfigureAwait(false);

        async Task RunAsync(T item)
        {
            try
            {
                await work(item, linked.Token).ConfigureAwait(false);
            }
            catch
            {
                await linked.CancelAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
