namespace AmiaReforged.Core.Services.Sailing;

/// <summary>Awaits every arrival before publishing membership or helm changes.</summary>
public static class ShipTransferTransaction
{
    /// <summary>A cross-area safe jump may land away from an occupied shared spawn.
    /// Same-area movement still needs positional evidence that the queued jump ran.</summary>
    public static bool ArrivalConfirmed(bool destinationAreaMatches, bool sameAreaMove, float distance) =>
        destinationAreaMatches && float.IsFinite(distance) && (!sameAreaMove || distance <= 3f);

    public static async Task<bool> ExecuteAsync(
        IReadOnlyList<(Func<Task> Move, Func<Task> Rollback, Action Validate)> transfers, Action commit,
        Action<Exception>? report = null, Func<Task>? prepareCommit = null, Func<Task>? abortCommit = null)
    {
        int attempted = 0;
        try
        {
            foreach (var transfer in transfers)
            {
                attempted++; // A failed move may already have changed native state.
                await transfer.Move();
            }
            // Earlier participants can disconnect or move while later arrivals are pending.
            foreach (var transfer in transfers) transfer.Validate();
            if (prepareCommit != null) await prepareCommit();
            foreach (var transfer in transfers) transfer.Validate();
            commit();
            return true;
        }
        catch (Exception ex)
        {
            // Record the cause before a compensating native jump can obscure it
            // (or a client/process failure can interrupt rollback).
            report?.Invoke(ex);
            if (abortCommit != null)
                try { await abortCommit(); } catch (Exception abort) { report?.Invoke(abort); }
            // Never teleport participants whose move was not attempted.
            for (int index = attempted - 1; index >= 0; index--)
                try { await transfers[index].Rollback(); } catch (Exception rollback) { report?.Invoke(rollback); }
            return false;
        }
    }

    /// <summary>Queuing an NWN action is not arrival. Always yield at least one engine frame.</summary>
    /// <summary>While a client loads a new area the creature is in no area. If it already stands
    /// at the destination spot, the server has moved it and only the loading screen remains.</summary>
    public static bool LoadingAtDestination(bool inNoArea, float distance) =>
        inNoArea && float.IsFinite(distance) && distance <= 3f;

    public static readonly TimeSpan LoadingTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Returns true on confirmed arrival, false when the player is still loading into the
    /// destination at the loading limit (accepted as arriving: never jump a loading player back).
    /// Throws when the move did not happen at all.</summary>
    public static async Task<bool> AwaitArrivalAsync(Func<Task> nextFrame, Func<bool> arrived,
        Action validate, int maximumFrames = 300, TimeSpan? timeout = null,
        Func<bool>? loading = null, TimeSpan? loadingTimeout = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(10);
        TimeSpan loadingLimit = loadingTimeout ?? LoadingTimeout;
        for (int frame = 0; ; frame++)
        {
            await nextFrame();
            validate();
            if (arrived()) return true;
            // Was: give up after 10 seconds or 300 frames, even mid-load. A slow loading screen then
            // triggered a rollback jump into a client that was still loading.
            if (loading?.Invoke() == true)
            {
                if (clock.Elapsed >= loadingLimit) return false;
                continue;
            }
            if (frame + 1 >= maximumFrames || clock.Elapsed >= limit) break;
        }
        throw new TimeoutException("Transfer did not reach its destination area after engine processing.");
    }
}

/// <summary>Main-thread reservations cover the entire party, including its rollback.</summary>
public sealed class ShipTransferReservations
{
    private readonly HashSet<string> _players = new(StringComparer.Ordinal);
    public bool Contains(string player) => _players.Contains(player);

    public IDisposable? TryReserve(IReadOnlyList<string> players)
    {
        if (players.Distinct(StringComparer.Ordinal).Count() != players.Count || players.Any(_players.Contains)) return null;
        foreach (string player in players) _players.Add(player);
        return new Reservation(_players, players.ToArray());
    }

    private sealed class Reservation(HashSet<string> players, string[] names) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (string name in names) players.Remove(name);
        }
    }
}
