using GameServer.Core.Accounts;
using GameServer.Core.Protocol.Instance;

namespace GameServer.Gateway.Tests;

public class Poe2InventorySavesTests
{
    [Fact]
    public async Task A_waystone_waits_for_the_older_save_and_its_own_acknowledgement_only()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var replies = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource<ControlResponse>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var sent = new TaskCompletionSource<ControlRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<ControlRequest>();
        var writes = new Poe2InventorySaves(7, Poe2InventorySaves.InSession(42, (request, token) =>
        {
            calls.Add(request);
            if (calls.Count == 2) sent.SetResult(request);
            return replies[calls.Count - 1].Task.WaitAsync(token);
        }), Assert.Fail);
        var kept = new SavedItem(1, 0, 0, 123, 1);
        writes.Save([kept, new(1, 1, 0, 456, 1)], []);
        var older = writes.Drain();
        var remaining = new List<SavedItem> { kept };
        var debit = Task.Run(() => writes.CommitWaystone(remaining));
        while (ReferenceEquals(older, writes.Drain())) await Task.Delay(1, timeout.Token);
        remaining.Clear(); // the queued write owns a snapshot
        Assert.False(sent.Task.IsCompleted);
        replies[0].SetResult(new() { Ok = true });
        var request = await sent.Task.WaitAsync(timeout.Token);
        Assert.Equal(("set_items", 7u, 42ul), (request.Op, request.Ticket, request.Session));
        Assert.Equal(kept, Assert.Single(request.Items!));
        Assert.Null(request.Stash);
        Assert.Null(request.GuildStash);
        Assert.Null(request.Progress);

        writes.SaveProgress(100, 10);
        Assert.False(debit.IsCompleted);
        replies[1].SetResult(new() { Ok = true });
        Assert.True(await debit.WaitAsync(timeout.Token));
        Assert.False(writes.Drain().IsCompleted);
        replies[2].SetResult(new() { Ok = true });
        Assert.True(await writes.Drain());
        Assert.Equal(["set_items", "set_items", "set_progress"], calls.Select(c => c.Op));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_uncertain_save_closes_the_session_without_retrying_a_waystone(bool olderSave)
    {
        using var closed = new CancellationTokenSource();
        var reply = new TaskCompletionSource<ControlResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var errors = new List<string>();
        var writes = new Poe2InventorySaves(7, (_, token) =>
        {
            calls++;
            started.SetResult();
            return reply.Task.WaitAsync(token);
        }, error => { errors.Add(error); closed.Cancel(); });
        // Closing the session may need the save queue while activation is waiting.
        using var registration = closed.Token.Register(() => writes.Drain());
        if (olderSave) writes.Save([], []);
        var debit = Task.Run(() => writes.CommitWaystone([]));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        reply.SetException(new IOException("lost acknowledgement"));
        Assert.False(await debit.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(closed.IsCancellationRequested);
        Assert.Equal(nameof(IOException), Assert.Single(errors));
        writes.Save([]);
        Assert.False(await writes.TransferOnceSaved(() => throw new InvalidOperationException("transferred")));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task An_older_cursor_save_must_finish_before_a_stash_deposit_or_transfer()
    {
        var first = new TaskCompletionSource<ControlResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<ControlRequest>();
        var writes = new Poe2InventorySaves(23, (request, _) =>
        {
            calls.Add(request);
            return calls.Count == 1 ? first.Task : Task.FromResult(new ControlResponse { Ok = true });
        }, Assert.Fail);
        var item = new SavedItem(1, 0, 0, 123, 4);
        writes.Save([item]);
        var stash = new List<SavedItem> { item with { InventoryId = 0x800 } };
        writes.Save([], stash);
        stash.Clear();
        writes.Save([], [], [item]);
        var drained = writes.Drain();
        Assert.False(drained.IsCompleted);
        Assert.Null(Assert.Single(calls).Stash);
        first.SetResult(new() { Ok = true });
        Assert.True(await drained);
        Assert.Equal(3, calls.Count);
        Assert.Equal(23u, calls[1].Ticket);
        Assert.Empty(calls[1].Items!);
        Assert.Equal(4, Assert.Single(calls[1].Stash!).Stack);
        Assert.Empty(calls[2].Stash!);
        Assert.Equal(item, Assert.Single(calls[2].GuildStash!));
    }

    [Fact]
    public async Task A_failed_stash_write_stops_dependent_inventory_writes()
    {
        int count = 0;
        var errors = new List<string>();
        var writes = new Poe2InventorySaves(1, (_, _) =>
        {
            count++;
            return Task.FromResult(new ControlResponse { Ok = false, Error = "rejected" });
        }, errors.Add);
        writes.Save([], []);
        writes.Save([]);
        Assert.False(await writes.Drain());
        Assert.Equal(1, count);
        Assert.Equal("rejected", Assert.Single(errors));
    }

    // The first write takes an item out of the personal stash, the queued one puts it in the guild stash. Sending the
    // second after a lost first would leave the item in both.
    [Theory]
    [InlineData("cancelled", nameof(TaskCanceledException))]
    [InlineData("faulted", nameof(IOException))]
    [InlineData("rejected", "rejected")]
    public async Task A_failed_first_write_stops_the_queued_guild_deposit_and_the_area_transfer(string failure, string reported)
    {
        var first = new TaskCompletionSource<ControlResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<ControlRequest>();
        var errors = new List<string>();
        var writes = new Poe2InventorySaves(7, (request, _) =>
        {
            calls.Add(request);
            return calls.Count == 1 ? first.Task : Task.FromResult(new ControlResponse { Ok = true });
        }, errors.Add);
        var item = new SavedItem(1, 0, 0, 123, 4);
        writes.Save([item], []);
        writes.Save([], guild: [item]);
        bool transferred = false;
        var transfer = writes.TransferOnceSaved(() => { transferred = true; return Task.CompletedTask; });
        Assert.False(transfer.IsCompleted);
        Assert.Empty(errors);

        if (failure == "cancelled") first.SetCanceled();
        else if (failure == "faulted") first.SetException(new IOException("connection lost"));
        else first.SetResult(new() { Ok = false, Error = "rejected" });

        Assert.False(await transfer);
        Assert.False(transferred);
        Assert.False(await writes.Drain());
        Assert.Null(Assert.Single(calls).GuildStash);
        Assert.Equal(reported, Assert.Single(errors));

        // The queue stays stopped: a change made while the session closes is not written either.
        writes.Save([item]);
        Assert.False(await writes.Drain());
        Assert.Single(calls);
        Assert.Single(errors);
    }

    // Auth stores what arrives last. The first swap's answer is held back while the player swaps again and moves an item.
    [Fact]
    public async Task The_last_weapon_set_is_stored_after_a_delayed_earlier_one_and_before_the_area_transfer()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steps = new List<string>();
        int stored = -1;
        var writes = new Poe2InventorySaves(7, async (request, _) =>
        {
            steps.Add(request.Op == "set_weapon_set" ? $"set {request.WeaponSet}" : request.Op);
            Assert.Equal(7u, request.Ticket);
            if (steps.Count == 1) await first.Task;
            if (request.Op == "set_weapon_set") stored = request.WeaponSet;
            return new() { Ok = true };
        }, Assert.Fail);
        writes.SaveWeaponSet(1, Assert.Fail);
        writes.Save([]);
        writes.SaveWeaponSet(0, Assert.Fail);
        var transfer = writes.TransferOnceSaved(() => { steps.Add($"transfer with set {stored}"); return Task.CompletedTask; });
        Assert.Equal(["set 1"], steps);
        Assert.False(transfer.IsCompleted);

        first.SetResult();

        Assert.True(await transfer);
        Assert.Equal(["set 1", "set_items", "set 0", "transfer with set 0"], steps);
    }

    [Theory]
    [InlineData(false, "rejected")]
    [InlineData(true, nameof(IOException))]
    public async Task A_lost_weapon_set_is_reported_and_the_later_writes_go_on(bool throws, string reported)
    {
        var calls = new List<ControlRequest>();
        var lost = new List<string>();
        var writes = new Poe2InventorySaves(7, (request, _) =>
        {
            calls.Add(request);
            if (calls.Count > 1) return Task.FromResult(new ControlResponse { Ok = true });
            return throws ? throw new IOException("connection lost") : Task.FromResult(new ControlResponse { Ok = false, Error = "rejected" });
        }, Assert.Fail);
        writes.SaveWeaponSet(1, lost.Add);
        writes.Save([]);
        writes.SaveWeaponSet(0, lost.Add);

        Assert.True(await writes.Drain());
        Assert.Equal(reported, Assert.Single(lost));
        Assert.Equal(["set_weapon_set", "set_items", "set_weapon_set"], calls.Select(c => c.Op));
        Assert.Equal(0, calls[^1].WeaponSet);
    }

    [Fact]
    public async Task A_weapon_set_is_not_written_after_a_lost_inventory_write()
    {
        var calls = new List<ControlRequest>();
        var errors = new List<string>();
        var writes = new Poe2InventorySaves(7, (request, _) =>
        {
            calls.Add(request);
            return Task.FromResult(new ControlResponse { Ok = false, Error = "rejected" });
        }, errors.Add);
        writes.Save([]);
        writes.SaveWeaponSet(1, Assert.Fail);

        Assert.False(await writes.Drain());
        Assert.Equal("set_items", Assert.Single(calls).Op);
        Assert.Equal("rejected", Assert.Single(errors));
    }

    [Fact]
    public async Task A_send_that_throws_before_returning_a_task_is_one_reported_failure()
    {
        int count = 0;
        var errors = new List<string>();
        var writes = new Poe2InventorySaves(7, (_, _) =>
        {
            count++;
            throw new InvalidOperationException("no request sent");
        }, errors.Add);
        writes.Save([], []);
        writes.Save([], guild: []);
        Assert.False(await writes.TransferOnceSaved(() => throw new InvalidOperationException("transferred")));
        Assert.Equal(1, count);
        Assert.Equal(nameof(InvalidOperationException), Assert.Single(errors));
    }

    [Fact]
    public async Task Every_queued_snapshot_is_saved_in_order_before_the_area_transfer()
    {
        var replies = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource<ControlResponse>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var started = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource<ControlRequest>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var steps = new List<string>();
        var writes = new Poe2InventorySaves(7, async (request, _) =>
        {
            int i = steps.Count(s => s.StartsWith("send"));
            steps.Add($"send {i}");
            started[i].SetResult(request);
            var reply = await replies[i].Task;
            steps.Add($"saved {i}");
            return reply;
        }, Assert.Fail);
        var item = new SavedItem(1, 0, 0, 123, 4);
        writes.Save([], [item]);
        writes.Save([item], []);
        writes.Save([], guild: [item]);
        var transfer = writes.TransferOnceSaved(() => { steps.Add("transfer"); return Task.CompletedTask; });

        var sent = new List<ControlRequest>();
        for (int i = 0; i < 3; i++)
        {
            sent.Add(await started[i].Task.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.False(transfer.IsCompleted);
            replies[i].SetResult(new() { Ok = true });
        }

        Assert.True(await transfer);
        Assert.Equal(["send 0", "saved 0", "send 1", "saved 1", "send 2", "saved 2", "transfer"], steps);
        Assert.Equal(item, Assert.Single(sent[0].Stash!));
        Assert.Equal(item, Assert.Single(sent[1].Items!));
        Assert.Empty(sent[1].Stash!);
        Assert.Empty(sent[2].Items!);
        Assert.Null(sent[2].Stash);
        Assert.Equal(item, Assert.Single(sent[2].GuildStash!));
    }

    [Fact]
    public async Task A_trade_waits_for_the_older_gold_balance_and_a_lost_trade_stops_the_newer_one()
    {
        var replies = Enumerable.Range(0, 2)
            .Select(_ => new TaskCompletionSource<ControlResponse>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var sent = new TaskCompletionSource<ControlRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<ControlRequest>();
        var errors = new List<string>();
        var writes = new Poe2InventorySaves(7, (request, _) =>
        {
            calls.Add(request);
            if (calls.Count == 2) sent.SetResult(request);
            return replies[calls.Count - 1].Task;
        }, errors.Add);
        var item = new SavedItem(1, 0, 0, 123, 1);
        writes.SaveProgress(150, 100);                  // a kill
        writes.SaveTrade([item], new(150, 60));         // a purchase for 40 gold
        writes.SaveProgress(160, 60);                   // the next kill
        Assert.Equal(("set_progress", 7u, 150u, 100u), (calls.Single().Op, calls[0].Ticket, calls[0].Experience, calls[0].Gold));

        replies[0].SetResult(new() { Ok = true });
        var trade = await sent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(("set_items", 7u, new SavedProgress(150, 60)), (trade.Op, trade.Ticket, trade.Progress));
        Assert.Equal(item, Assert.Single(trade.Items!));
        Assert.Null(trade.Stash);

        replies[1].SetResult(new() { Ok = false, Error = "rejected" });
        Assert.False(await writes.Drain());
        Assert.Equal(2, calls.Count);                   // 60 gold was never saved without the item
        Assert.Equal("rejected", Assert.Single(errors));
    }
}
