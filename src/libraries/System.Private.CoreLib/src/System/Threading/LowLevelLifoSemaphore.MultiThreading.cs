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

    private bool WaitSlow(int timeoutMs, out int claimCapStep)
    {
        RuntimeFeature.ThrowIfBlockingIsNotSupported(timeoutMs);
        claimCapStep = 0;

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

                    return WaitAsWaiter(timeoutMs, Stopwatch.GetTimestamp(), refusedByCap: true, out claimCapStep);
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

            long waitStartTick = Stopwatch.GetTimestamp();
            int spinLimitScaled = SpinLimitScaled(out int longSpinLimitScaled);
            long spinLimitTicks = ScaledUsecToTicks(spinLimitScaled);
            long longSpinLimitTicks = ScaledUsecToTicks(longSpinLimitScaled);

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
                        claimCapStep = RecordSpinClaim(waitStartTick, spinLimitScaled);
                        return true;
                    }

                    counts = countsBeforeUpdate;
                }

                if (initialSpins > 0)
                {
                    continue;
                }

                // Past its limit, a spinner that sees no signal goes on for a long spin or leaves. It can leave only if the counts
                // that it decided on have not changed; otherwise it is still a spinner and decides again on the next poll.
                long spinTicks = Stopwatch.GetTimestamp() - waitStartTick;
                if (spinTicks >= spinLimitTicks && counts.SignalCount == 0)
                {
                    if (timeoutMs != 0 && counts.SpinnerCount <= MaxLongSpinners && spinTicks < longSpinLimitTicks)
                    {
                        // One of the last few spinners goes on for a long spin.
                        spinLimitTicks = longSpinLimitTicks;
                    }
                    else if (TryUnregisterSpinner(counts, timeoutMs))
                    {
                        break;
                    }
                }

                if (spinsSinceYield >= SpinsPerYield)
                {
                    spinsSinceYield = 0;
                    Thread.UninterruptibleSleep0();
                }
            }

            // The spin ended without a signal. The spinner cap is charged for the ordinary limit only, also after a long spin.
            RecordSpinRunOut(spinLimitScaled);

            // If the thread has not claimed a signal while spinning since its last wake, this spin started about one wake latency
            // late. Its start is moved back by that much for timing the next signal. Otherwise signals at a fixed rate just beyond
            // the longest spin would appear within its reach and keep the learned duration long, although a spin that starts on
            // time misses them. The cost: if the next signal depends on the thread's own work, as in request/response traffic, a
            // late start does not bring it closer, and gaps less than one wake latency below the ceiling of the learned duration
            // are given up.
            if (t_blockerNode is { _wakeIssuedTimestamp: not 0 })
            {
                waitStartTick -= ScaledUsecToTicks(_wakeLatencyUsecScaled);
            }

            return timeoutMs != 0 && WaitAsWaiter(timeoutMs, waitStartTick, refusedByCap: false, out claimCapStep);
        }

        return WaitNoSpin(timeoutMs);
    }

    // Unregisters a spinner that saw no signal and, unless timeoutMs is 0, registers it as a waiter in the same update. This is a
    // single attempt on the counts that the caller decided on. It fails if they have changed, for instance because a signal has
    // arrived or another spinner has left; the thread is then still a spinner. So no signal counted against this spinner is left
    // without a wake, and spinners that saw the same counts cannot all leave on them.
    private bool TryUnregisterSpinner(Counts counts, int timeoutMs)
    {
        Debug.Assert(counts.SignalCount == 0);

        Counts newCounts = counts;
        newCounts.DecrementSpinnerCount();
        if (timeoutMs != 0)
        {
            newCounts.IncrementWaiterCount();
        }

        return _separated._counts.InterlockedCompareExchange(newCounts, counts) == counts;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int RecordSpinClaim(long spinStartTick, int spinLimitScaled)
    {
        long arrivalTicks = Stopwatch.GetTimestamp() - spinStartTick;
        RecordSpinArrival(arrivalTicks);

        // This signal took no wake, so the thread starts its next spin on time.
        t_blockerNode?._wakeIssuedTimestamp = 0;

        // Cap the charged spin time at spinLimitScaled, the ordinary limit, so off-CPU preemption time is not counted as wasted
        // spinning. The rest of a long spin is not charged either, as the spinner cap only decides which threads start spinning.
        return WastedSpinCapStep(Math.Max(1, Math.Min(ToScaledUsec(arrivalTicks), spinLimitScaled)));
    }

    // Converts scaled microseconds to a Stopwatch interval.
    private static long ScaledUsecToTicks(int scaled) =>
        Stopwatch.Frequency * scaled / (1_000_000L << UsecScaleShift);
}
