using GameServer.Core.Accounts;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;

/// <summary>One resolved ticket. The Gateway's per-character Atlas outlives this connection and doubles as
/// the pending snapshot. Auth merges completions atomically, so retries can also handle lost replies.</summary>
internal sealed class Poe2AtlasSaves(uint ticket, Guid owner, string name,
    Func<ControlRequest, CancellationToken, Task<ControlResponse>> send, Action<string> failed)
{
    readonly object _gate = new();
    Task<bool> _write = Task.FromResult(true);
    public string Key => owner.ToString("N");

    public async Task<bool> Reconnect(SavedAtlasPoe2? saved)
    {
        uint seed = saved is { Seed: not 0 } ? saved.Seed : Poe2Atlas.SeedFor(name);
        var state = Poe2Endgame.StateOf(Key, new(seed, saved?.Completed ?? []));
        if (state is null || (saved is not null && !state.Reconcile(seed, saved.Completed)))
        {
            failed("Atlas unavailable or saved seed changed");
            return false;
        }
        var latest = Poe2Endgame.Save(state);
        // The hub is complete even for a character that has never had a save.
        if (latest.Completed.Except(saved?.Completed ?? [0]).Any()) Save(latest);
        return await Drain();
    }

    public void Save(SavedAtlasPoe2 snapshot)
    {
        lock (_gate) _write = WriteAfter(_write, snapshot);
    }

    public Task<bool> Drain()
    {
        lock (_gate) return _write;
    }

    async Task<bool> WriteAfter(Task<bool> previous, SavedAtlasPoe2 snapshot)
    {
        if (!await previous) return false;
        string error = "missing or mismatched Atlas acknowledgement";
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var state = Poe2Endgame.StateOf(Key);
            if (state is null || !state.Reconcile(snapshot.Seed, snapshot.Completed))
            {
                error = "Atlas seed changed";
                break;
            }
            var current = Poe2Endgame.Save(state);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var reply = await send(new ControlRequest
                {
                    Op = "set_atlas", Ticket = ticket, AtlasCharacterId = owner, Atlas = current
                }, timeout.Token);
                if (reply.Ok && reply.CharacterId == owner && reply.Atlas is { } stored
                    && !current.Completed.Except(stored.Completed).Any() && state.Reconcile(stored.Seed, stored.Completed))
                    return true;
                if (reply.Error is { } reason) error = reason;
            }
            catch (Exception ex) { error = ex.GetType().Name; }
        }
        failed($"Atlas save pending for {name} until reconnect ({error})");
        return false;
    }
}
