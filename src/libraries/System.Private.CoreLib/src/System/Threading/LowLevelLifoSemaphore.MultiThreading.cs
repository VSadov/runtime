// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace System.Threading;

internal sealed partial class LowLevelLifoSemaphore
{
    // Before each poll a spinner backs off for a random number of spins in [1, limit], where limit doubles with each poll
    // (1, 2, 4, ...) up to the observed spinner count.
    // MinSpinsPerIteration is the floor on limit used by the commented-out alternative in WaitSlow.
    private const int MinSpinsPerIteration = 16;

    // After the initial spins, the processor is yielded once at least SpinsPerYield spins have accumulated since the last yield.
    private const int SpinsPerYield = 64;

    private bool WaitSlow(int timeoutMs, out int claimCapStep)
    {
        RuntimeFeature.ThrowIfBlockingIsNotSupported(timeoutMs);
        claimCapStep = 0;

        int spinLimitScaled = Environment.IsSingleProcessor ? 0 : SpinLimitScaled();
        if (spinLimitScaled > 0)
        {
            // Count the thread as a spinner so signals it can claim do not wake a parked waiter. If registration exceeds the
            // spinner cap, skip spinning and record the refusal timestamp so the subsequent park serves as a cap trial.
            // observedCounts tracks the latest counts observed by this thread, which include this thread as a spinner.
            Counts observedCounts = _separated._counts.InterlockedIncrementSpinnerCount();
            bool refusedByCap = IsBeyondSpinnerCap(observedCounts);
            long waitStartTick = Stopwatch.GetTimestamp();

            if (!refusedByCap)
            {
                long spinLimitTicks = ScaledUsecToTicks(spinLimitScaled);

                // Poll without reading the clock or yielding for InitialSpins, then check the deadline on each subsequent poll
                // and yield once per SpinsPerYield spins.
                int initialSpins = InitialSpins;
                int spinsSinceYield = 0;
                uint iteration = 0;
                while (true)
                {
                    int limit = observedCounts.SpinnerCount;
                    // limit = Math.Max(limit, MinSpinsPerIteration);
                    limit = (int)Math.Min(1u << (int)Math.Min(iteration, 30u), (uint)limit);

                    int spins = Backoff.Random(iteration++, limit);
                    initialSpins -= spins;
                    spinsSinceYield += spins;

                    Counts counts = _separated._counts.ReadAtomic();
                    if (counts.SignalCount != 0)
                    {
                        Counts newCounts = counts;
                        newCounts.DecrementSignalCount();
                        newCounts.DecrementSpinnerCount();
                        observedCounts = _separated._counts.InterlockedCompareExchange(newCounts, counts);
                        if (observedCounts == counts)
                        {
                            claimCapStep = RecordSpinClaim(waitStartTick, spinLimitScaled);
                            return true;
                        }
                    }
                    else
                    {
                        observedCounts = counts;
                    }

                    if (initialSpins > 0)
                    {
                        continue;
                    }

                    if (Stopwatch.GetTimestamp() - waitStartTick >= spinLimitTicks)
                    {
                        break;
                    }

                    if (spinsSinceYield >= SpinsPerYield)
                    {
                        spinsSinceYield = 0;
                        Thread.UninterruptibleSleep0();
                    }
                }
            }

            // Atomically unregister as a spinner and either claim a signal that arrived since the last check or register as a
            // waiter, ensuring no signal counted against this spinner is left without a wake.
            uint collisionCount = 0;
            while (true)
            {
                Counts counts = _separated._counts;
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
                        if (!refusedByCap)
                        {
                            claimCapStep = RecordSpinClaim(waitStartTick, spinLimitScaled);
                        }

                        return true;
                    }

                    if (!refusedByCap)
                    {
                        RecordSpinRunOut(spinLimitScaled);
                    }

                    if (timeoutMs == 0)
                    {
                        return false;
                    }

                    return WaitAsWaiter(timeoutMs, waitStartTick, refusedByCap, out claimCapStep);
                }

                Backoff.Exponential(collisionCount++);
            }
        }

        return WaitNoSpin(timeoutMs);
    }

    private int RecordSpinClaim(long spinStartTick, int spinLimitScaled)
    {
        long arrivalTicks = Stopwatch.GetTimestamp() - spinStartTick;
        RecordSpinArrival(arrivalTicks);

        // Cap the charged spin time at spinLimitScaled so off-CPU preemption time is not counted as wasted spinning.
        return WastedSpinCapStep(Math.Max(1, Math.Min(ToScaledUsec(arrivalTicks), spinLimitScaled)));
    }

    // Converts scaled microseconds to a Stopwatch interval.
    private static long ScaledUsecToTicks(int scaled) =>
        Stopwatch.Frequency * scaled / (1_000_000L << UsecScaleShift);
}
