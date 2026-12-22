using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BeatRelay.BeatLeader;

namespace BeatRelay.ScoreSaber;

internal sealed class ScoreSaberRequestCache<TKey, TValue> where TKey : notnull
{
    private readonly object sync = new();
    private readonly Dictionary<TKey, (BeatLeaderApiResult<TValue> Result, DateTimeOffset Expires)> completed = new();
    private readonly Dictionary<TKey, Pending> pending = new();
    private readonly int capacity;
    private readonly TimeSpan lifetime;
    private readonly Func<TKey, TValue, bool>? shouldCache;

    public ScoreSaberRequestCache(int capacity, TimeSpan lifetime, Func<TKey, TValue, bool>? shouldCache = null)
    {
        this.capacity = capacity;
        this.lifetime = lifetime;
        this.shouldCache = shouldCache;
    }

    public async Task<BeatLeaderApiResult<TValue>> GetAsync(
        TKey key,
        Func<CancellationToken, Task<BeatLeaderApiResult<TValue>>> load,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Pending request;
        bool start;
        lock (sync)
        {
            if (completed.TryGetValue(key, out var hit) && hit.Expires > DateTimeOffset.UtcNow)
            {
                return hit.Result;
            }

            start = !pending.TryGetValue(key, out request!);
            if (start)
            {
                request = new Pending();
                pending.Add(key, request);
            }
            request.Waiters++;
        }

        if (start)
        {
            _ = LoadAsync(key, request, load);
        }

        try
        {
            if (token.CanBeCanceled && !request.Completion.Task.IsCompleted)
            {
                var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(() => canceled.TrySetResult(true));
                await Task.WhenAny(request.Completion.Task, canceled.Task).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            return await request.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            var abandon = false;
            lock (sync)
            {
                if (--request.Waiters == 0 && pending.TryGetValue(key, out var active) && active == request)
                {
                    pending.Remove(key);
                    abandon = request.Abandoned = true;
                }
            }
            if (abandon)
            {
                request.Cancellation.Cancel();
            }
        }
    }

    private async Task LoadAsync(TKey key, Pending request, Func<CancellationToken, Task<BeatLeaderApiResult<TValue>>> load)
    {
        try
        {
            var result = await load(request.Cancellation.Token).ConfigureAwait(false);
            lock (sync)
            {
                if (pending.TryGetValue(key, out var active) && active == request)
                {
                    pending.Remove(key);
                    if (result.IsSuccess && result.Value is { } value && (shouldCache == null || shouldCache(key, value)))
                    {
                        var now = DateTimeOffset.UtcNow;
                        completed.Remove(key);
                        if (completed.Count >= capacity)
                        {
                            completed.Remove(completed.OrderBy(entry => entry.Value.Expires).First().Key);
                        }
                        completed.Add(key, (result, now + lifetime));
                    }
                }
            }

            request.Completion.TrySetResult(result);
        }
        catch (OperationCanceledException)
        {
            RemovePending(key, request);
            request.Completion.TrySetCanceled();
        }
        catch (Exception exception)
        {
            RemovePending(key, request);
            if (!request.Abandoned)
            {
                request.Completion.TrySetException(exception);
            }
        }
        finally
        {
            // An abandoned request can finish inside Cancellation.Cancel's callbacks.
            if (!request.Abandoned)
            {
                request.Cancellation.Dispose();
            }
        }
    }

    private void RemovePending(TKey key, Pending request)
    {
        lock (sync)
        {
            if (pending.TryGetValue(key, out var active) && active == request)
            {
                pending.Remove(key);
            }
        }
    }

    private sealed class Pending
    {
        public readonly CancellationTokenSource Cancellation = new();
        public readonly TaskCompletionSource<BeatLeaderApiResult<TValue>> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiters;
        public bool Abandoned;
    }
}
