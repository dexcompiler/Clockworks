using System.Runtime.CompilerServices;
using Xunit;
using Clockworks.Instrumentation;

namespace Clockworks.Tests;

public sealed class SimulatedTimeProviderTests
{
    private sealed class Box { public int Value; }

    [Fact]
    public void One_shot_timer_fires_after_advance()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var box = new Box();
        using var timer = tp.CreateTimer(static s => Interlocked.Increment(ref ((Box)s!).Value), box, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);

        tp.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(0, box.Value);

        tp.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, box.Value);
    }

    [Fact]
    public void Periodic_timer_coalesces_on_large_jumps()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var box = new Box();
        using var timer = tp.CreateTimer(static s => Interlocked.Increment(ref ((Box)s!).Value), box, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        tp.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(1, box.Value);

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, box.Value);
    }

    [Fact]
    public void Timeout_helper_is_time_provider_driven()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        using var cts = Timeouts.CreateTimeout(tp, TimeSpan.FromSeconds(5));

        Assert.False(cts.IsCancellationRequested);
        tp.Advance(TimeSpan.FromSeconds(6));
        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public void Timer_change_reschedules_due_time()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var box = new Box();
        using var timer = tp.CreateTimer(static s => Interlocked.Increment(ref ((Box)s!).Value), box, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);

        tp.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(0, box.Value);

        Assert.True(timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan));

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, box.Value);
    }

    [Fact]
    public void Timer_dispose_prevents_firing()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var box = new Box();
        var timer = tp.CreateTimer(static s => Interlocked.Increment(ref ((Box)s!).Value), box, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

        timer.Dispose();

        tp.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(0, box.Value);
    }

    [Fact]
    public void Multiple_timers_fire_in_due_time_order()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var list = new List<int>();
        using var t1 = tp.CreateTimer(static s => ((List<int>)s!).Add(1), list, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        using var t2 = tp.CreateTimer(static s => ((List<int>)s!).Add(2), list, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

        tp.Advance(TimeSpan.FromSeconds(3));

        Assert.Equal([2, 1], list);
    }

    [Fact]
    public void Timers_with_same_due_time_fire_in_creation_order()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var list = new List<int>();
        using var t1 = tp.CreateTimer(static s => ((List<int>)s!).Add(1), list, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        using var t2 = tp.CreateTimer(static s => ((List<int>)s!).Add(2), list, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

        tp.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal([1, 2], list);
    }

    [Fact]
    public void SetUtcNow_does_not_affect_scheduler_timeouts()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        using var cts = Timeouts.CreateTimeout(tp, TimeSpan.FromSeconds(5));

        // Move wall time far into the future without advancing scheduler time.
        tp.SetUtcNow(DateTimeOffset.UnixEpoch.AddYears(50));
        Assert.False(cts.IsCancellationRequested);

        // Still only scheduler time advance should trigger cancellation.
        tp.Advance(TimeSpan.FromSeconds(6));
        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public void Periodic_timer_can_be_stopped_via_change_infinite_due_time()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var box = new Box();
        using var timer = tp.CreateTimer(static s => Interlocked.Increment(ref ((Box)s!).Value), box, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, box.Value);

        Assert.True(timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));

        tp.Advance(TimeSpan.FromSeconds(100));
        Assert.Equal(1, box.Value);
    }

    [Fact]
    public void Periodic_timer_dispose_stops_future_fires()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var box = new Box();
        var timer = tp.CreateTimer(static s => Interlocked.Increment(ref ((Box)s!).Value), box, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, box.Value);

        timer.Dispose();

        tp.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(1, box.Value);
    }

    [Fact]
    public void Periodic_timer_callback_can_dispose_its_original_schedule()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var interval = TimeSpan.FromSeconds(1);
        var calls = 0;
        ITimer? timer = null;
        using var owned = timer = tp.CreateTimer(_ =>
        {
            timer!.Dispose();
            calls++;
        }, null, interval, interval);

        tp.Advance(interval);
        Assert.Equal(1, calls);
        tp.Advance(interval);
        Assert.Equal(1, calls);
        Assert.False(timer.Change(interval, interval));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Timer_callback_can_change_its_schedule_then_dispose_itself(bool periodic)
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var box = new Box();
        ITimer? timer = null;
        timer = tp.CreateTimer(_ =>
        {
            Assert.True(timer!.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan));
            timer.Dispose();
            box.Value++;
        }, state: null, TimeSpan.FromSeconds(1), periodic ? TimeSpan.FromSeconds(1) : Timeout.InfiniteTimeSpan);

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, box.Value);

        tp.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(1, box.Value);
        Assert.False(timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
    }

    [Fact]
    public void Timer_change_returns_false_after_dispose()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var timer = tp.CreateTimer(static _ => { }, state: null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        timer.Dispose();

        Assert.False(timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan));
    }

    [Fact]
    public void Timer_can_change_from_one_shot_to_periodic()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var box = new Box();
        using var timer = tp.CreateTimer(static s => Interlocked.Increment(ref ((Box)s!).Value), box, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);

        Assert.True(timer.Change(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)));

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, box.Value);

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, box.Value);
    }

    [Fact]
    public void Timer_can_change_from_periodic_to_one_shot()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var box = new Box();
        using var timer = tp.CreateTimer(static s => Interlocked.Increment(ref ((Box)s!).Value), box, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, box.Value);

        Assert.True(timer.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan));

        tp.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(1, box.Value);

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, box.Value);

        tp.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(2, box.Value);
    }

    [Fact]
    public void SimulatedTimeProvider_records_basic_statistics()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        tp.Statistics.Reset();

        var box = new Box();
        using var timer = tp.CreateTimer(static s => Interlocked.Increment(ref ((Box)s!).Value), box, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

        Assert.Equal(1, tp.Statistics.TimersCreated);
        Assert.Equal(1, tp.Statistics.QueueEnqueues);

        tp.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(1, tp.Statistics.AdvanceCalls);
        Assert.Equal(TimeSpan.FromSeconds(1).Ticks, tp.Statistics.AdvanceTicks);
        Assert.Equal(1, tp.Statistics.CallbacksFired);
        Assert.Equal(0, tp.Statistics.TimersDisposed);
        timer.Dispose();
        timer.Dispose();
        Assert.Equal(1, tp.Statistics.TimersDisposed);
    }

    [Fact]
    public void Timeouts_statistics_are_recorded()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var stats = new TimeoutStatistics();

        using var cts = Timeouts.CreateTimeout(tp, TimeSpan.FromSeconds(5), stats);
        Assert.Equal(1, stats.Created);
        Assert.Equal(0, stats.Fired);

        tp.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(1, stats.Fired);
        Assert.Equal(1, stats.Disposed);
    }

    [Fact]
    public void Periodic_timer_coalesces_and_schedules_next_tick_from_now()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var list = new List<long>();
        using var timer = tp.CreateTimer(_ => list.Add(tp.GetUtcNow().ToUnixTimeMilliseconds()), state: null,
            dueTime: TimeSpan.FromSeconds(1), period: TimeSpan.FromSeconds(1));

        tp.Advance(TimeSpan.FromSeconds(10));
        Assert.Single(list);

        var first = list[0];

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, list.Count);
        Assert.Equal(first + 1000, list[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Timer_callback_can_change_itself(bool periodic)
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        ITimer? timer = null;
        var list = new List<int>();

        using var owned = timer = tp.CreateTimer(_ =>
        {
            list.Add(1);
            if (list.Count == 1)
            {
                Assert.True(timer!.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan));
            }
        }, state: null, dueTime: TimeSpan.FromSeconds(1), period: periodic ? TimeSpan.FromSeconds(1) : Timeout.InfiniteTimeSpan);

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([1], list);
        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([1], list);
        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([1, 1], list);
        tp.Advance(TimeSpan.FromDays(1));
        Assert.Equal([1, 1], list);
    }

    [Fact]
    public void Timer_callback_can_make_another_timer_due_and_it_fires_on_next_advance()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        var list = new List<int>();

        ITimer? t2 = null;
        t2 = tp.CreateTimer(_ => list.Add(2), state: null, dueTime: TimeSpan.FromSeconds(100), period: Timeout.InfiniteTimeSpan);

        using var t1 = tp.CreateTimer(_ =>
        {
            list.Add(1);
            Assert.True(t2.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
        }, state: null, dueTime: TimeSpan.FromSeconds(1), period: Timeout.InfiniteTimeSpan);

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([1], list);

        tp.Advance(TimeSpan.Zero);
        Assert.Equal([1, 2], list);
    }

    [Fact]
    public void Changing_the_earliest_timer_later_does_not_hide_a_due_timer()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var fired = new List<string>();

        using var a = tp.CreateTimer(_ => fired.Add("a"), state: null, dueTime: TimeSpan.FromSeconds(10), period: Timeout.InfiniteTimeSpan);
        using var b = tp.CreateTimer(_ => fired.Add("b"), state: null, dueTime: TimeSpan.FromSeconds(20), period: Timeout.InfiniteTimeSpan);

        Assert.True(a.Change(TimeSpan.FromSeconds(25), Timeout.InfiniteTimeSpan));

        tp.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(["b"], fired);

        tp.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(["b", "a"], fired);
    }

    [Fact]
    public void Stopping_the_earliest_timer_does_not_block_later_timers()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var fired = new List<string>();

        using var a = tp.CreateTimer(_ => fired.Add("a"), state: null, dueTime: TimeSpan.FromSeconds(10), period: Timeout.InfiniteTimeSpan);
        using var b = tp.CreateTimer(_ => fired.Add("b"), state: null, dueTime: TimeSpan.FromSeconds(20), period: Timeout.InfiniteTimeSpan);

        Assert.True(a.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));

        tp.Advance(TimeSpan.FromDays(1));
        Assert.Equal(["b"], fired);
    }

    [Fact]
    public void CancelAfter_on_a_provider_source_does_not_hide_a_due_delay()
    {
        var tp = SimulatedTimeProvider.FromEpoch();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1), tp);
        var delay = Task.Delay(TimeSpan.FromSeconds(2), tp);

        // CancelAfter reschedules the source's timer through ITimer.Change.
        cts.CancelAfter(TimeSpan.FromSeconds(5));

        tp.Advance(TimeSpan.FromSeconds(3));
        Assert.True(delay.IsCompletedSuccessfully);
        Assert.False(cts.IsCancellationRequested);

        tp.Advance(TimeSpan.FromSeconds(2));
        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public void TryReset_with_a_custom_provider_timer_leaves_pending_cancellation_intact()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1), tp);

        // .NET 10 only resets sources backed by its own timer or by no timer at all.
        Assert.False(cts.TryReset());
        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.True(cts.IsCancellationRequested);
        Assert.False(cts.TryReset());
    }

    [Fact]
    public async Task WaitAsync_times_out_at_its_simulated_deadline()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = pending.Task.WaitAsync(TimeSpan.FromSeconds(2), tp);

        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.False(wait.IsCompleted);
        tp.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<TimeoutException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(wait.IsFaulted);
        Assert.False(pending.Task.IsCompleted);
    }

    [Fact]
    public async Task PeriodicTimer_period_change_replaces_the_pending_tick()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), tp);
        var tick = timer.WaitForNextTickAsync();
        timer.Period = TimeSpan.FromSeconds(3);

        tp.Advance(TimeSpan.FromSeconds(2));
        Assert.False(tick.IsCompleted);
        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.True(tick.IsCompletedSuccessfully);
        Assert.True(await tick);

        var next = timer.WaitForNextTickAsync();
        timer.Dispose();
        Assert.False(await next);
    }

    [Fact]
    public void Timer_disposed_by_an_earlier_callback_in_the_same_advance_does_not_fire()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var fired = new List<string>();

        ITimer? second = null;
        using var first = tp.CreateTimer(_ =>
        {
            fired.Add("first");
            second!.Dispose();
        }, state: null, dueTime: TimeSpan.FromSeconds(1), period: Timeout.InfiniteTimeSpan);
        second = tp.CreateTimer(_ => fired.Add("second"), state: null, dueTime: TimeSpan.FromSeconds(2), period: Timeout.InfiniteTimeSpan);

        tp.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(["first"], fired);
    }

    [Fact]
    public void Timer_rescheduled_by_an_earlier_callback_in_the_same_advance_fires_at_its_new_due_time()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var fired = new List<string>();

        ITimer? second = null;
        using var first = tp.CreateTimer(_ =>
        {
            fired.Add("first");
            Assert.True(second!.Change(TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan));
        }, state: null, dueTime: TimeSpan.FromSeconds(1), period: Timeout.InfiniteTimeSpan);
        using var secondTimer = second = tp.CreateTimer(_ => fired.Add("second"), state: null, dueTime: TimeSpan.FromSeconds(2), period: Timeout.InfiniteTimeSpan);

        tp.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(["first"], fired);

        tp.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(["first", "second"], fired);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("far-future")]
    public void Rescheduled_timers_do_not_accumulate_behind_a_live_periodic_timer(string firstSchedule)
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        using var heartbeat = tp.CreateTimer(static _ => { }, state: null, dueTime: TimeSpan.FromSeconds(1), period: TimeSpan.FromSeconds(1));

        var payloads = ArmFireAndDispose(tp, 1_000, firstSchedule == "disabled" ? Timeout.InfiniteTimeSpan : TimeSpan.FromDays(1));
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // At most the heartbeat and one armed timer are live at a time, so the queue never needs more than
        // twice that, and no fired, disposed timer keeps its state reachable.
        Assert.InRange(tp.Statistics.MaxQueueLength, 1, 4);
        Assert.DoesNotContain(payloads, payload => payload.IsAlive);
        GC.KeepAlive(heartbeat);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ArmFireAndDispose(SimulatedTimeProvider tp, int count, TimeSpan firstDueTime)
    {
        var payloads = new WeakReference[count];
        for (var i = 0; i < count; i++)
        {
            var payload = new byte[1024];
            payloads[i] = new WeakReference(payload);
            using var timer = tp.CreateTimer(static _ => { }, payload, firstDueTime, Timeout.InfiniteTimeSpan);
            Assert.True(timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan));
            tp.Advance(TimeSpan.FromSeconds(1));
        }

        return payloads;
    }

    [Theory]
    [InlineData("disposed")]
    [InlineData("fired")]
    [InlineData("created-disabled")]
    [InlineData("disabled-pending")]
    [InlineData("disabled-after-fire")]
    public void An_unreferenced_inactive_timer_is_collectible_even_with_stale_entries(string ending)
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var live = new ITimer[4];
        for (var i = 0; i < live.Length; i++)
        {
            live[i] = tp.CreateTimer(static _ => { }, state: null, dueTime: TimeSpan.FromHours(1), period: Timeout.InfiniteTimeSpan);
        }

        // The live timers outnumber any stale entries, which are due after them, so the queue keeps those entries.
        var (timer, callbackTarget, state) = ArmAndFinish(tp, ending);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(timer.IsAlive);
        Assert.False(callbackTarget.IsAlive);
        Assert.False(state.IsAlive);
        GC.KeepAlive(tp);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Timer, WeakReference CallbackTarget, WeakReference State) ArmAndFinish(
        SimulatedTimeProvider tp, string ending)
    {
        var state = new object();
        var callbackTarget = new CallbackTarget();
        var dueTime = ending == "created-disabled" ? Timeout.InfiniteTimeSpan : TimeSpan.FromHours(2);
        var timer = tp.CreateTimer(callbackTarget.Invoke, state, dueTime, Timeout.InfiniteTimeSpan);
        if (ending == "disposed")
        {
            timer.Dispose();
        }
        else if (ending is "fired" or "disabled-after-fire")
        {
            Assert.True(timer.Change(TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan));
            tp.Advance(TimeSpan.FromMilliseconds(1));
        }

        if (ending is "disabled-pending" or "disabled-after-fire")
        {
            Assert.True(timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));
        }

        return (new WeakReference(timer), new WeakReference(callbackTarget), new WeakReference(state));
    }

    [Fact]
    public void Disabled_timers_do_not_fire_at_the_maximum_scheduler_timestamp()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var disabledCalls = 0;
        var finiteCalls = 0;
        using var createdDisabled = tp.CreateTimer(_ => disabledCalls++, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        using var disabledByChange = tp.CreateTimer(_ => disabledCalls++, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        Assert.True(disabledByChange.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));
        using var atMaximum = tp.CreateTimer(_ => finiteCalls++, null, TimeSpan.MaxValue, Timeout.InfiniteTimeSpan);

        var remaining = long.MaxValue;
        while (remaining > 0)
        {
            tp.SetUtcNow(DateTimeOffset.MinValue);
            var by = Math.Min(remaining, DateTimeOffset.MaxValue.Ticks);
            tp.Advance(TimeSpan.FromTicks(by));
            remaining -= by;
        }

        Assert.Equal(long.MaxValue, tp.GetTimestamp());
        Assert.Equal(1, finiteCalls);
        Assert.Equal(0, disabledCalls);
    }

    [Fact]
    public void A_throwing_callback_consumes_due_one_shot_occurrences_without_disposing_the_timers()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var fired = new List<string>();

        using var throwing = tp.CreateTimer(_ =>
        {
            if (fired.Count == 0)
            {
                throw new InvalidOperationException("callback failed");
            }

            fired.Add("throwing");
        }, state: null, dueTime: TimeSpan.FromSeconds(1), period: Timeout.InfiniteTimeSpan);
        using var later = tp.CreateTimer(_ => fired.Add("later"), state: null, dueTime: TimeSpan.FromSeconds(2), period: Timeout.InfiniteTimeSpan);
        using var periodic = tp.CreateTimer(_ => fired.Add("periodic"), state: null, dueTime: TimeSpan.FromSeconds(2), period: TimeSpan.FromSeconds(5));

        Assert.Throws<InvalidOperationException>(() => tp.Advance(TimeSpan.FromSeconds(2)));

        Assert.Empty(fired);
        tp.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(["periodic"], fired);
        Assert.True(throwing.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan));
        Assert.True(later.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan));
        tp.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["periodic", "throwing", "later"], fired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fired_one_shot_can_be_rearmed_repeatedly_and_then_disposed(bool asyncDispose)
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var count = new Box();
        var timer = tp.CreateTimer(static state => ((Box)state!).Value++, count, TimeSpan.Zero, TimeSpan.Zero);
        Assert.Equal(0, count.Value);
        tp.Advance(TimeSpan.Zero);
        Assert.Equal(1, count.Value);

        for (var i = 1; i <= 3; i++)
        {
            Assert.True(timer.Change(TimeSpan.FromDays(60), Timeout.InfiniteTimeSpan));
            tp.Advance(TimeSpan.FromDays(59));
            Assert.Equal(i, count.Value);
            tp.Advance(TimeSpan.FromDays(306));
            Assert.Equal(i + 1, count.Value);
            tp.Advance(TimeSpan.FromDays(365));
            Assert.Equal(i + 1, count.Value);
        }

        Assert.True(timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));
        tp.Advance(TimeSpan.FromDays(365));
        Assert.Equal(4, count.Value);
        Assert.True(timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
        Assert.Equal(4, count.Value);
        tp.Advance(TimeSpan.Zero);
        Assert.Equal(5, count.Value);

        Assert.Equal(0, tp.Statistics.TimersDisposed);
        if (asyncDispose)
        {
            await timer.DisposeAsync();
            Assert.Equal(1, tp.Statistics.TimersDisposed);
            await timer.DisposeAsync();
            timer.Dispose();
        }
        else
        {
            timer.Dispose();
            Assert.Equal(1, tp.Statistics.TimersDisposed);
            timer.Dispose();
            await timer.DisposeAsync();
        }

        Assert.Equal(1, tp.Statistics.TimersDisposed);
        Assert.False(timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
        tp.Advance(TimeSpan.Zero);
        Assert.Equal(5, count.Value);
    }

    [Fact]
    public void Fired_one_shot_can_become_periodic_and_dispose_itself()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var count = 0;
        var step = TimeSpan.FromMilliseconds(1);
        ITimer? timer = null;
        using var owned = timer = tp.CreateTimer(_ =>
        {
            if (++count == 3)
            {
                timer!.Dispose();
            }
        }, null, step, Timeout.InfiniteTimeSpan);

        tp.Advance(step);
        Assert.Equal(1, count);
        Assert.True(timer.Change(step, step));
        tp.Advance(step);
        Assert.Equal(2, count);
        tp.Advance(step);
        Assert.Equal(3, count);
        Assert.False(timer.Change(step, step));
        tp.Advance(step);
        Assert.Equal(3, count);
    }

    [Fact]
    public void Fired_timer_keeps_callback_and_state_until_disposed()
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var (timer, callbackTarget, state) = FireAndKeepTimer(tp);
        GC.Collect();
        Assert.True(callbackTarget.IsAlive);
        Assert.True(state.IsAlive);

        timer.Dispose();
        GC.Collect();
        Assert.False(callbackTarget.IsAlive);
        Assert.False(state.IsAlive);
        GC.KeepAlive(timer);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ITimer Timer, WeakReference CallbackTarget, WeakReference State) FireAndKeepTimer(SimulatedTimeProvider tp)
    {
        var callbackTarget = new CallbackTarget();
        var state = new object();
        var timer = tp.CreateTimer(callbackTarget.Invoke, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        tp.Advance(TimeSpan.Zero);
        return (timer, new WeakReference(callbackTarget), new WeakReference(state));
    }

    private sealed class CallbackTarget
    {
        private int _calls;

        public void Invoke(object? state)
        {
            _calls++;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_change_and_dispose_invalidate_occurrences_already_collected_by_advance(bool disable)
    {
        var tp = SimulatedTimeProvider.FromEpoch();
        var limit = TimeSpan.FromSeconds(10);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var blocker = tp.CreateTimer(_ =>
        {
            entered.SetResult();
            Assert.True(release.Wait(limit));
        }, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        var changed = new Box();
        var disposed = new Box();
        using var first = tp.CreateTimer(static state => ((Box)state!).Value++, changed, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        using var second = tp.CreateTimer(static state => ((Box)state!).Value++, disposed, TimeSpan.Zero, Timeout.InfiniteTimeSpan);

        var advance = Task.Run(() => tp.Advance(TimeSpan.Zero));
        try
        {
            await entered.Task.WaitAsync(limit);
            var dueTime = disable ? Timeout.InfiniteTimeSpan : TimeSpan.Zero;
            var change = Task.Run(() => first.Change(dueTime, Timeout.InfiniteTimeSpan));
            var dispose = Task.Run(second.Dispose);
            await Task.WhenAll(change, dispose).WaitAsync(limit);
            Assert.True(await change);
        }
        finally
        {
            release.Set();
            await advance.WaitAsync(limit);
        }

        Assert.Equal(0, changed.Value);
        Assert.Equal(0, disposed.Value);
        tp.Advance(TimeSpan.Zero);
        Assert.Equal(disable ? 0 : 1, changed.Value);
        Assert.Equal(0, disposed.Value);
    }
}
