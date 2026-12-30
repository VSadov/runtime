// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace System.Threading;

internal sealed partial class LowLevelLifoSemaphore
{
    // Let a lone spinner poll frequently while spreading out competing polls as more spinners arrive.
    private const uint BackoffSpinsPerSpinner = 8;

    // After the initial spins, the processor is yielded once at least SpinsPerYield spins have accumulated since the last yield.
    private const int SpinsPerYield = 64;

    private bool WaitSlow(int timeoutMs, int otherWorkers, out ClaimFeedback feedback)
    {
        RuntimeFeature.ThrowIfBlockingIsNotSupported(timeoutMs);
        feedback = default;

        if (!Environment.IsSingleProcessor && _maxSpinLimitScaled != 0)
        {
            // Atomically register as a spinner if below the spinner cap (so signals it can claim do not wake a parked waiter),
            // otherwise claim an available signal, or register directly as a waiter when the cap is full (recording the start
            // timestamp so the subsequent wake serves as a cap trial). Below the cap, a pending signal is claimed by the first
            // poll of the spin loop, which records the claim, rather than here: claiming it here would return a thread that
            // just found no work to the work queues sooner, where it competes with the active worker for continuations.
            int spinnerCap = Volatile.Read(ref _spinnerCap) >> SpinnerCapShift;
            Counts counts = _separated._counts.ReadAtomic();
            uint collisionCount = 0;
            while (true)
            {
                Counts newCounts = counts;
                if (counts.SpinnerCount < spinnerCap)
                {
                    newCounts.IncrementSpinnerCount();
                }
                else if (counts.SignalCount != 0)
                {
                    newCounts.DecrementSignalCount();
                }
                else if (timeoutMs != 0)
                {
                    newCounts.IncrementWaiterCount();
                }
                else
                {
                    return false;
                }

                Counts countsBeforeUpdate = _separated._counts.InterlockedCompareExchange(newCounts, counts);
                if (countsBeforeUpdate == counts)
                {
                    if (counts.SpinnerCount < spinnerCap)
                    {
                        counts = newCounts;
                        break;
                    }

                    if (counts.SignalCount != 0)
                    {
                        return true;
                    }

                    WaitContext refused = new()
                    {
                        StartTick = Stopwatch.GetTimestamp(),
                        SpinLimitScaled = SpinLimitScaled(),
                        Reason = ParkReason.CapTrial,
                    };
                    return WaitAsWaiter(timeoutMs, refused, out feedback);
                }

                if (countsBeforeUpdate.SignalCount == 0)
                {
                    Backoff.Exponential(collisionCount++);
                    counts = _separated._counts.ReadAtomic();
                }
                else
                {
                    counts = countsBeforeUpdate;
                }
            }

            WaitContext context = new() { StartTick = Stopwatch.GetTimestamp(), SpinLimitScaled = SpinLimitScaled() };
            long spinLimitTicks = ScaledUsecToTicks(context.SpinLimitScaled);

            // Poll without reading the clock or yielding for InitialSpins, then check the deadline on each subsequent poll
            // and yield once per SpinsPerYield spins. The backoff ceiling follows the spinner count last observed.
            int initialSpins = InitialSpins;
            int spinsSinceYield = 0;
            uint iteration = 0;
            while (true)
            {
                int spins = Backoff.Exponential(iteration++, BackoffSpinsPerSpinner * counts.SpinnerCount);
                initialSpins -= spins;
                spinsSinceYield += spins;

                counts = _separated._counts.ReadAtomic();
                if (counts.SignalCount != 0)
                {
                    Counts newCounts = counts;
                    newCounts.DecrementSignalCount();
                    newCounts.DecrementSpinnerCount();
                    Counts countsBeforeUpdate = _separated._counts.InterlockedCompareExchange(newCounts, counts);
                    if (countsBeforeUpdate == counts)
                    {
                        RecordSpinClaim(in context, out feedback);
                        return true;
                    }

                    counts = countsBeforeUpdate;
                }

                if (initialSpins > 0)
                {
                    continue;
                }

                long spinTicks = Stopwatch.GetTimestamp() - context.StartTick;
                if (spinTicks >= spinLimitTicks)
                {
                    bool? result = UnregisterSpinner(timeoutMs, otherWorkers, spinTicks, ref context, out feedback);
                    if (result.HasValue)
                    {
                        return result.GetValueOrDefault();
                    }

                    // Still registered as a spinner.
                    spinLimitTicks = ScaledUsecToTicks(context.LongSpinLimitScaled);
                }

                if (spinsSinceYield >= SpinsPerYield)
                {
                    spinsSinceYield = 0;
                    Thread.UninterruptibleSleep0();
                }
            }
        }

        return WaitNoSpin(timeoutMs);
    }

    // Atomically unregisters a spinner that reached its limit and either claims a signal that arrived since the last check or
    // registers as a waiter, ensuring no signal counted against this spinner is left without a wake.
    // Returns null, leaving the spinner registered for a long spin, if there is no signal, this thread is one of a few spinners, and
    // the long spin limit has not passed. A thread that was off-CPU for that long could not have had a long spin, so it says nothing
    // about them.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool? UnregisterSpinner(
        int timeoutMs,
        int otherWorkers,
        long spinTicks,
        ref WaitContext context,
        out ClaimFeedback feedback)
    {
        feedback = default;

        // A thread that does not want to block and one that already is in a long spin get none.
        long longSpinLimitTicks = 0;
        if (timeoutMs != 0 && context.LongSpinnerCount == 0)
        {
            context.LongSpinLimitScaled = LongSpinLimitScaled();
            longSpinLimitTicks = ScaledUsecToTicks(context.LongSpinLimitScaled);
        }

        // A lone spinner needs a reason for a long spin: other workers were processing work when it became idle, so more may follow,
        // recent signals have raised the spin limit, and such spins paid off lately. A second spinner is a reason as well, as the work
        // kept more than one busy.
        int width = LongSpinnerWidth();
        bool mayGoOnAlone = otherWorkers > 0 && context.SpinLimitScaled >= SpinLowerLimitScaled() + (_wakeLatencyUsecScaled >> 2);
        int minSpinners = mayGoOnAlone && _loneLongSpinScore >= SpinnerCapOne / 2 ? 1 : 2;

        Counts counts = _separated._counts.ReadAtomic();
        uint collisionCount = 0;
        while (true)
        {
            int spinnerCount = counts.SpinnerCount;
            bool hasTimeLeft = spinTicks < longSpinLimitTicks;
            if (hasTimeLeft && counts.SignalCount == 0 && spinnerCount >= minSpinners && spinnerCount <= width)
            {
                context.LongSpinnerCount = spinnerCount;
                return null;
            }

            Counts newCounts = counts;
            newCounts.DecrementSpinnerCount();
            if (counts.SignalCount != 0)
            {
                newCounts.DecrementSignalCount();
            }
            else if (timeoutMs != 0)
            {
                newCounts.IncrementWaiterCount();
            }

            Counts countsBeforeUpdate = _separated._counts.InterlockedCompareExchange(newCounts, counts);
            if (countsBeforeUpdate == counts)
            {
                if (counts.SignalCount != 0)
                {
                    RecordSpinClaim(in context, out feedback);
                    return true;
                }

                RecordSpinRunOut(context.SpinLimitScaled);
                if (IsLongSpinRecorded(context.LongSpinnerCount))
                {
                    RecordLongSpin(
                        context.LongSpinLimitScaled - context.SpinLimitScaled,
                        dispatchScaled: 0,
                        isLone: context.LongSpinnerCount == 1);
                }

                if (timeoutMs == 0)
                {
                    return false;
                }

                context.Reason = ParkReason.SpinExpired;
                if (hasTimeLeft && spinnerCount == 1 && mayGoOnAlone)
                {
                    // Only the score kept this lone spinner, which had both reason and time to go on, from a long spin.
                    context.Reason = ParkReason.LoneRefused;
                    MoveLoneLongSpinScore(SpinnerCapOne >> LoneLongSpinRetryShift);
                }
                else if (hasTimeLeft && spinnerCount == width + 1 && spinnerCount <= MaxLongSpinnerWidth)
                {
                    context.Reason = ParkReason.WidthTrial;
                }

                return WaitAsWaiter(timeoutMs, context, out feedback);
            }

            if (countsBeforeUpdate.SignalCount == 0)
            {
                Backoff.Exponential(collisionCount++);

                // The backoff or a preemption may have used up the time for a long spin.
                spinTicks = Stopwatch.GetTimestamp() - context.StartTick;
                counts = _separated._counts.ReadAtomic();
            }
            else
            {
                counts = countsBeforeUpdate;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RecordSpinClaim(in WaitContext context, out ClaimFeedback feedback)
    {
        long claimTick = Stopwatch.GetTimestamp();
        int arrivalScaled = ToScaledUsec(claimTick - context.StartTick);
        RecordSpinArrival(arrivalScaled);

        // Cap the charged spin times at the limits so off-CPU preemption time is not counted as wasted spinning.
        feedback = default;
        feedback.CapStep = WastedSpinCapStep(Math.Max(1, Math.Min(arrivalScaled, context.SpinLimitScaled)));
        if (IsLongSpinRecorded(context.LongSpinnerCount))
        {
            feedback.ExtraSpinScaled = Math.Max(1, Math.Min(arrivalScaled, context.LongSpinLimitScaled) - context.SpinLimitScaled);
            feedback.IsLone = context.LongSpinnerCount == 1;
            feedback.ClaimTick = claimTick;
        }
    }

    // The long spins of two spinners are always open to them, so their outcome decides nothing.
    private static bool IsLongSpinRecorded(int longSpinnerCount) =>
        longSpinnerCount == 1 || longSpinnerCount > MinLongSpinnerWidth;

    // Converts scaled microseconds to a Stopwatch interval.
    private static long ScaledUsecToTicks(int scaled) =>
        Stopwatch.Frequency * scaled / (1_000_000L << UsecScaleShift);
}
