// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Internal;

namespace System.Threading
{
    /// <summary>
    /// A LIFO semaphore.
    /// Waits on this semaphore are uninterruptible.
    /// </summary>
    internal sealed partial class LowLevelLifoSemaphore
    {
        // Spinning before parking is governed by five decoupled components:
        //
        // 1. Wake latency estimator (_wakeLatencyUsecScaled):
        //    Tracks an exponential moving average of the time from issuing an OS wake to the woken thread resuming execution
        //    (see RecordWakeLatency). Individual samples are clipped at MaxWakeLatencySampleUsec so scheduler preemptions or
        //    run-queue saturation do not distort the estimate of idle-core wake latency, independent of UnfairSemaphoreSpinLimit.
        //
        // 2. Spin duration controller (_dynamicSpinLimitScaled):
        //    Adapts the per-spin deadline within [SpinLowerLimitScaled, SpinUpperLimitScaled], bounded above by both the
        //    configured absolute ceiling (UnfairSemaphoreSpinLimit, default DefaultMaxSpinLimitUsec; 0 disables spinning) and
        //    SpinUpperLimitWakeFactor times the estimated wake latency (beyond which spinning costs more than parking and waking),
        //    and bounded below by max(MinSpinLimitUsec, W / 2^SpinLowerLimitWakeShift). Signal arrivals in the upper half of the
        //    active spin limit up to the cut-off step the estimate up by a fraction of the wake latency they would save; arrivals
        //    at or past the cut-off step it down by the same fraction of the wasted spin (see RecordSpinArrival). The first
        //    InitialSpins spins do not read the clock or yield; subsequent polls check the deadline and yield once per
        //    SpinsPerYield spins.
        //
        // 3. Concurrent spinner cap (_spinnerCap):
        //    Limits how many threads spin simultaneously; threads arriving when SpinnerCount has reached the cap register
        //    directly as waiters without spinning. A refused thread acts as a trial for raising the cap: if an uncapped wake
        //    arrives before the current spin limit and its first dispatch finds work, the cap steps up by one spinner less the
        //    spin cost that catch would have incurred (see TrialCapStep). Conversely, a spin that times out or claims a signal
        //    whose dispatch finds no work steps the cap down by the wasted spin shared across the cap (see WastedSpinCapStep
        //    and RecordClaimOutcome).
        //
        // 4. Long spinner width (_longSpinnerWidth):
        //    Parked workers are woken one after another, so a burst of work that needs several of them waits for several wakes. To
        //    have workers ready for the next burst, a spinner that reaches its spin limit goes on for a long spin if no more
        //    threads than this width spin (see UnregisterSpinner). That ends at LongSpinLimitWakeFactor times the estimated wake
        //    latency or at the configured absolute ceiling. The width adapts within [MinLongSpinnerWidth, MaxLongSpinnerWidth] to
        //    whether the long spins of more than MinLongSpinnerWidth spinners pay off: each moves it up if it was short compared to
        //    the work that its first dispatch found, and down otherwise (see RecordLongSpin). A thread that parks because it is one
        //    spinner too many acts as a trial, which moves the width by the long spin that would have claimed its signal.
        //
        // 5. Lone long spin score (_loneLongSpinScore):
        //    The long spins of a lone spinner have to pay off as well, or it would waste them on work that comes at intervals
        //    longer than they last. One that finds work saves a wake, which is worth LoneLongSpinWakeFactor times the typical wake
        //    latency of lone spinners (_loneWakeLatencyUsecScaled). Each moves this score up if it took less than it was worth, and
        //    down otherwise. From half of the full score on, a lone spinner with a reason to expect more work gets a long spin (see
        //    UnregisterSpinner). Below that, each one that is refused steps the score up a little, which leads to another attempt.
        //    The score starts at 0, so that the first lone spinners measure that latency.
        //    Only wakes of refused lone spinners count for it, and it follows their median. The moving average would not do: when
        //    long spins catch most of the work, the wakes that remain are those of threads that slept long and take longer to
        //    wake. The average then rises, which would make these long spins look worthwhile whatever they cost.
        //
        // Times are represented in scaled microseconds (microseconds << UsecScaleShift) to preserve fractional steps.
        private const int UsecScaleShift = 3;

        // Wake latency estimator constants.
        private const int DefaultInitialWakeLatencyUsec = 35;
        private const int MaxWakeLatencySampleUsec = 64;
        private const int MaxWakeLatencySampleScaled = MaxWakeLatencySampleUsec << UsecScaleShift;
        private const int WakeLatencyAverageShift = 3;

        // Spin duration controller constants.
        private const int DefaultMaxSpinLimitUsec = 250;
        private const int MinSpinLimitUsec = 4;
        private const int MinSpinLimitScaled = MinSpinLimitUsec << UsecScaleShift;
        private const int SpinLowerLimitWakeShift = 2;
        private const int SpinUpperLimitWakeFactor = 4;
        private const int DynamicSpinLimitStepShift = 4;

        // Long spinner width and lone long spin score constants. A long spin that finds work is worth 1/2^LongSpinDispatchShareShift
        // of the time of the dispatch that follows it, but no more than SpinUpperLimitWakeFactor times the estimated wake latency.
        // To a lone spinner it is worth LoneLongSpinWakeFactor times the typical wake latency of lone spinners, which moves by
        // 1/2^LoneWakeLatencyStepShift with each wake that counts. A refused lone spinner gets 1/2^LoneLongSpinRetryShift of the
        // full score.
        private const int LongSpinLimitWakeFactor = 16;
        private const int MinLongSpinnerWidth = 2;
        private const int MaxLongSpinnerWidth = 8;
        private const int LongSpinDispatchShareShift = 1;
        private const int LoneLongSpinWakeFactor = 6;
        private const int LoneLongSpinRetryShift = 8;
        private const int LoneWakeLatencyStepShift = 4;

        // The first InitialSpins spins poll without reading the clock or yielding (~2.5-3.5 us, within MinSpinLimitUsec).
        private const int InitialSpins = 64;

        // Spinner cap constants (fixed-point with SpinnerCapOne representing 1.0 spinner; 1/2^SpinnerCapStepShift spinner per W).
        private const int SpinnerCapShift = 16;
        private const int SpinnerCapOne = 1 << SpinnerCapShift;
        private const int SpinnerCapStepShift = 4;

        // The cooldown roughly serves as detection that the thread did not spend time being blocked.
        // If it woke in under 4 microseconds, it was likely a fast/trivial wake without blocking.
        private const int DefaultWakeCooldown = 4;

        private CacheLineSeparatedCounts _separated;

        // The absolute spin ceiling (UnfairSemaphoreSpinLimit) in scaled microseconds, at least 0.
        private readonly int _maxSpinLimitScaled;
        private readonly short _threadWakeCooldownUsec;
        private readonly Action _onWait;

        // Moving average of wake latency, adaptive spin duration, and fixed-point spinner cap (at least SpinnerCapOne).
        // Updated without locking; benign races only make an estimate slightly stale.
        private int _wakeLatencyUsecScaled;
        private int _dynamicSpinLimitScaled = MinSpinLimitScaled;
        private int _spinnerCap;

        // Fixed-point number of spinners up to which one may go on for a long spin, in the units of _spinnerCap and updated like it.
        private int _longSpinnerWidth;

        // Whether the long spins of lone spinners paid off lately, from 0 to SpinnerCapOne; they are open to them from half of that.
        private int _loneLongSpinScore;

        // Typical (median) wake latency of lone spinners that parked because this score refused them a long spin.
        private int _loneWakeLatencyUsecScaled;

        // What the first dispatch after a wait decides about the spinner cap and about long spins (see RecordClaimOutcome).
        internal struct ClaimFeedback
        {
            // Spinner-cap step, or 0.
            internal int CapStep;

            // How long this thread spun beyond its spin limit as a lone spinner or as one of more than MinLongSpinnerWidth, or
            // would have had to for its signal if the width had let it, or 0 if none of this applies.
            internal int ExtraSpinScaled;

            // Whether ExtraSpinScaled is about a lone spinner.
            internal bool IsLone;

            // Timestamp of the claim when ExtraSpinScaled is set.
            internal long ClaimTick;

            internal readonly bool IsPending => (CapStep | ExtraSpinScaled) != 0;
        }

        // When we need to block threads we use a linked list of per-thread blockers.
        // When we need to wake a worker, we pop the topmost blocker and release it.
        private sealed class LifoBlockerNode
        {
            internal LifoBlockerNode? _next;
            internal LowLevelThreadBlocker _blocker = new LowLevelThreadBlocker();

            // Timestamp when WakeOneCore issued the wake for this node, or 0 if none.
            internal long _wakeIssuedTimestamp;

            // Timestamp when the preceding spin started or when the spinner cap refused spinning, or 0 if neither preceded parking.
            internal long _waitStartTimestamp;

            // True when _waitStartTimestamp records a spinner-cap refusal rather than a completed spin.
            internal bool _refusedByCap;

            // True if another waiter was pushed above this node before it was woken; LIFO wakes mean earlier signals went to the
            // newer waiter, so this node's wake time does not bound when the first signal arrived.
            internal bool _covered;

            // The spin limit at which this thread parked because it was one spinner too many for a long spin, or 0.
            internal int _trialSpinLimitScaled;

            // Computed on wake for an uncovered node that serves as a trial: the step of the spinner cap if _refusedByCap, otherwise the
            // extra spin time that would have caught the signal. 0 if there is nothing to report.
            internal int _trialResult;

            ~LifoBlockerNode()
            {
                _blocker.Dispose();
            }
        }

        [ThreadStatic]
        private static LifoBlockerNode? t_blockerNode;

        private readonly LowLevelLock _blockerStackLock = new LowLevelLock();
        private LifoBlockerNode? _blockerStack;

        // Sometimes due to races we may see nonzero waiter count, but no blockers to wake.
        // That happens if threads that added themselves to waiter count, have not yet blocked themselves.
        // In such case we increment _racingUnblocks and the waiter will simply
        // decrement the counter and return without blocking.
        private int _racingUnblocks;

        // If a _blockerStackLock is locked by other thread, like someone is inserting itself into blocker list,
        // we cannot proceed with a wake, but we do not want to wait while releasing, thus we do it in two-stages:
        // - we register an intent to wake, then
        // - try waking and if _blockerStackLock is locked the waking becomes
        //   a responsibility of the thread that holds the lock.
        // The main goal here is that the threads who release other threads do not get themselves blocked as
        // the releasers are the hot threads that do the actual work (as opposed to threads who are parking/unparking).
        private int _pendingWake;

        public LowLevelLifoSemaphore(Action onWait)
        {
            _separated = default;
            _onWait = onWait;

            short maxSpinLimitUsec = AppContextConfigHelper.GetInt16ComPlusOrDotNetConfig(
                "System.Threading.ThreadPool.UnfairSemaphoreSpinLimit",
                "ThreadPool_UnfairSemaphoreSpinLimit",
                DefaultMaxSpinLimitUsec,
                false);
            _maxSpinLimitScaled = Math.Max(0, (int)maxSpinLimitUsec) << UsecScaleShift;

            _wakeLatencyUsecScaled = DefaultInitialWakeLatencyUsec << UsecScaleShift;
            _loneWakeLatencyUsecScaled = _wakeLatencyUsecScaled;

            _threadWakeCooldownUsec = AppContextConfigHelper.GetInt16ComPlusOrDotNetConfig(
                "System.Threading.ThreadPool.UnfairSemaphoreWakeCooldown",
                "ThreadPool_UnfairSemaphoreWakeCooldown",
                DefaultWakeCooldown,
                false);

            // The spinner cap starts at one spinner; the trials of the threads that it refuses raise it to what spinning is worth.
            // The long spinner width starts at its minimum for the same reason.
            _spinnerCap = SpinnerCapOne;
            _longSpinnerWidth = MinLongSpinnerWidth << SpinnerCapShift;
        }

        // otherWorkers is the number of workers that were still processing work when the caller stopped doing so.
        public bool Wait(int timeoutMs, int otherWorkers, out ClaimFeedback feedback)
        {
            Debug.Assert(timeoutMs >= -1);

            // Try one-shot acquire first
            Counts counts = _separated._counts;
            if (counts.SignalCount != 0)
            {
                Counts newCounts = counts;
                newCounts.DecrementSignalCount();
                Counts countsBeforeUpdate = _separated._counts.InterlockedCompareExchange(newCounts, counts);
                if (countsBeforeUpdate == counts)
                {
                    // we've consumed a signal
                    feedback = default;
                    return true;
                }
            }

            return WaitSlow(timeoutMs, otherWorkers, out feedback);
        }

        public bool WaitNoSpin(int timeoutMs)
        {
            if (timeoutMs == 0)
            {
                return false;
            }

            Counts counts = _separated._counts.InterlockedIncrementWaiterCount();

            // If there are pending signals, we may end in a condition that requires
            // waking a waiter.
            // Perhaps the current thread will be such waiter, but we should still
            // go through wait/wake routine (vs. just claiming the signal) as the
            // caller wants to park the thread.
            MaybeWakeWaiter(counts);

            return WaitAsWaiter(
                timeoutMs, waitStartTimestamp: 0, refusedByCap: false, refusedAlone: false, trialSpinLimitScaled: 0, out _);
        }

        // If we have signals and have waiters, we need to make sure at least one is waking.
        // We wake one waiter at a time. If it finds a signal it will wake another worker, unless other workers consume
        // the additional signals first.

        // It is generally unusual to have > 1 signal. That only happens when the count of desired workers had a forced change.
        // In any case, we would prefer that extra signals be consumed by active workers, but must guarantee that signals
        // are consumed eventually thus we release waiters one by one.
        //
        // A spinning thread claims a signal within a few microseconds, so a waiter is woken only for the signals beyond one per
        // spinner. A spinner that stops spinning claims a signal or becomes a waiter in the same update, so the signals it was
        // counted for are not left without a wake.
        private static bool HasWaitersToWake(Counts counts) =>
            counts.CountOfWaitersSignaledToWake == 0 &&
            counts.SignalCount > counts.SpinnerCount &&
            counts.WaiterCount > 0;

        private void MaybeWakeWaiter(Counts counts)
        {
            if (!HasWaitersToWake(counts))
            {
                // No waiters to wake. This is the most common case.
                return;
            }

            MaybeWakeWaiterSlow(counts);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void MaybeWakeWaiterSlow(Counts counts)
        {
            Debug.Assert(HasWaitersToWake(counts));

            uint collisionCount = 0;
            do
            {
                Counts newCounts = counts;
                newCounts.AddCountOfWaitersSignaledToWake(1);
                Debug.Assert(newCounts.CountOfWaitersSignaledToWake == 1);
                Counts countsBeforeUpdate = _separated._counts.InterlockedCompareExchange(newCounts, counts);
                if (countsBeforeUpdate == counts)
                {
                    WakeOne();
                    break;
                }

                if (!HasWaitersToWake(countsBeforeUpdate))
                    break;

                // CAS collision, but still have waiters to wake, try again.
                Backoff.Exponential(collisionCount++);
                counts = _separated._counts.ReadAtomic();
            }
            while (HasWaitersToWake(counts));
        }

        private bool WaitAsWaiter(
            int timeoutMs,
            long waitStartTimestamp,
            bool refusedByCap,
            bool refusedAlone,
            int trialSpinLimitScaled,
            out ClaimFeedback feedback)
        {
            Debug.Assert(timeoutMs > 0 || timeoutMs == -1);

            _onWait();

            while (true)
            {
                long waitStartTick = Stopwatch.GetTimestamp();

                // In the context of this semaphore the purpose of timeoutMs is just to age out
                // workers that have not been woken for very long time.
                // We do not need to reduce the timeout after spurious wakes as that will only result
                // in workers that are woken spuriously to eventually exit and be replaced by new workers.
                if (!Block(timeoutMs, waitStartTimestamp, refusedByCap, refusedAlone, trialSpinLimitScaled, out feedback))
                {
                    // Unregister the waiter, but do not decrement wake count, the thread did not observe a wake.
                    _separated._counts.InterlockedDecrementWaiterCount();
                    return false;
                }

                // A re-park after a spurious wake no longer directly follows the initial spin or cap refusal.
                waitStartTimestamp = 0;
                refusedByCap = false;
                refusedAlone = false;
                trialSpinLimitScaled = 0;

                // The thread could not obtain work for quite a while. We will require a 4 usec
                // cooldown before reintroducing the thread. The sleep/wake transition typically
                // takes care of the wait, but the blocker has fast wake paths and the underlying
                // OS API may have trivial/spinning wake paths as well and fast wakeups can happen
                // and are hard to avoid completely.
                // So, if a fast wake happened when parking was desired, we hold up the thread a bit
                // before releasing.
                long cooldown = Stopwatch.Frequency * _threadWakeCooldownUsec / 1000000;
                while (Stopwatch.GetTimestamp() - waitStartTick < cooldown)
                {
                    Thread.UninterruptibleSleep0();
                    Thread.SpinWait(1);
                }

                uint collisionCount = 0;
                while (true)
                {
                    Counts counts = _separated._counts;
                    Counts newCounts = counts;

                    Debug.Assert(counts.WaiterCount != 0);

                    // we consumed a wake, decrement the count
                    Debug.Assert(counts.CountOfWaitersSignaledToWake == 1);
                    newCounts.DecrementCountOfWaitersSignaledToWake();

                    // If there is a signal, try claiming it and stop waiting.
                    if (newCounts.SignalCount != 0)
                    {
                        newCounts.DecrementSignalCount();
                        newCounts.DecrementWaiterCount();
                    }

                    Counts countsBeforeUpdate = _separated._counts.InterlockedCompareExchange(newCounts, counts);
                    if (countsBeforeUpdate == counts)
                    {
                        if (counts.SignalCount != 0)
                        {
                            // success

                            // If there are remaining signals, wake another waiter to ensure signals are eventually consumed.
                            // In a saturated pool there may be little new semaphore traffic, and we'd otherwise keep
                            // sleeping workers counted as running for too long.
                            MaybeWakeWaiter(newCounts);

                            if (feedback.ExtraSpinScaled != 0)
                            {
                                feedback.ClaimTick = Stopwatch.GetTimestamp();
                            }

                            return true;
                        }

                        // We've consumed a wake, but there was no signal.
                        // The semaphore is unfair and spurious/stolen wakes can happen.
                        // We will have to wait again.
                        break;
                    }

                    // CAS collision, try again.
                    Backoff.Exponential(collisionCount++);
                }
            }
        }

        public void Signal()
        {
            // Increment signal count. This enables one-shot acquire.
            Counts counts = _separated._counts.InterlockedIncrementSignalCount();
            MaybeWakeWaiter(counts);
        }

        private bool Block(
            int timeoutMs,
            long waitStartTimestamp,
            bool refusedByCap,
            bool refusedAlone,
            int trialSpinLimitScaled,
            out ClaimFeedback feedback)
        {
            Debug.Assert(timeoutMs >= -1);
            feedback = default;

            LifoBlockerNode? blockerNode = t_blockerNode;
            if (blockerNode is null)
            {
                try
                {
                    t_blockerNode = blockerNode = new LifoBlockerNode();
                }
                catch (OutOfMemoryException)
                {
                    // Treat OOM as a timeout.
                    // The thread will try to exit.
                    return false;
                }
            }

            _blockerStackLock.Acquire();
            if (_racingUnblocks != 0)
            {
                Debug.Assert(_blockerStack is null);
                Debug.Assert(_racingUnblocks > 0);
                _racingUnblocks--;
                blockerNode = null;
            }
            else
            {
                // Published under _blockerStackLock for the thread that pops this node in WakeOneCore.
                blockerNode._waitStartTimestamp = waitStartTimestamp;
                blockerNode._refusedByCap = refusedByCap;
                blockerNode._trialSpinLimitScaled = trialSpinLimitScaled;
                blockerNode._covered = false;
                if (_blockerStack is not null)
                {
                    _blockerStack._covered = true;
                }

                blockerNode._next = _blockerStack;
                _blockerStack = blockerNode;
            }

            _blockerStackLock.Release();

            // LowLevelLock release is a full fence thus ordinary read of _pendingWake is ok
            if (_pendingWake > 0)
                WakeOneCore();

            if (blockerNode is not null)
            {
#if TARGET_WINDOWS
                // Disable the priority boost that Windows would normally apply
                // when this thread is unblocked. The semaphore is used to park workers.
                // A transient priority boost on wake provides no benefit here and can
                // result in woken thread preempting already working threads.
                // GetCurrentThread() returns a pseudo-handle (-2) that is valid
                // only on the calling thread and does not need to be closed.
                Interop.Kernel32.SetThreadPriorityBoost(Interop.Kernel32.GetCurrentThread(), bDisablePriorityBoost: true);
#endif

                try
                {
                    while (!blockerNode._blocker.TimedWait(timeoutMs))
                    {
                        if (TryRemove(blockerNode))
                        {
                            return false;
                        }

                        // We timed out, but our waiter is already popped. Someone is waking
                        // our blocker. This is a very rare case.
                        // We can't leave or the wake could be lost, so let's wait again.
                        // The blocker is likely woken already, but give it some extra time,
                        // just so we do not keep coming here again.
                        timeoutMs = 10;
                    }

                    RecordWakeLatency(blockerNode, refusedAlone);

                    int trialResult = blockerNode._trialResult;
                    blockerNode._trialResult = 0;
                    feedback.CapStep = refusedByCap ? trialResult : 0;
                    feedback.ExtraSpinScaled = refusedByCap ? 0 : trialResult;
                }
                finally
                {
#if TARGET_WINDOWS
                    // restore the default.
                    Interop.Kernel32.SetThreadPriorityBoost(Interop.Kernel32.GetCurrentThread(), bDisablePriorityBoost: false);
#endif
                }
            }

            return true;
        }

        private void WakeOne()
        {
            // Use Interlocked. This assignment must happen before trying to acquire the _blockerStackLock
            int origWake = Interlocked.Exchange(ref _pendingWake, 1);
            Debug.Assert(origWake == 0);
            WakeOneCore();
        }

        // Turn any pending wakes into actual thread wakes, but use TryAcquire to acquire the _blockerStackLock.
        // If someone acquires _blockerStackLock, it becomes its responsibility to check for pending wakes after
        // releasing and call here if needed.
        private void WakeOneCore()
        {
            while (true)
            {
                if (!_blockerStackLock.TryAcquire())
                {
                    // The lock holder will pick up _pendingWake on release.
                    // NOTE: both setting _pendingWake and releasing the lock are done via full fence atomic
                    // operations, thus the holder is guaranteed to observe the wake that it is blocking.
                    return;
                }

                if (_pendingWake == 0)
                {
                    _blockerStackLock.Release();

                    // Loop: handle any wakes that arrived while we were holding the lock
                    //       it is highly unlikely, but not impossible.
                    //
                    // LowLevelLock release is a full fence thus ordinary read of _pendingWake is ok
                    if (_pendingWake != 0)
                        continue;

                    // no pending wakes
                    return;
                }

                // We use only one pending wake at a time and this is the only place when we clear it.
                // We are also holding the _blockerStackLock and whoever we are unparking cannot acknowledge
                // the wake while we are holding the lock.
                // Until the wake is acknowledged _pendingWake cannot be changed by any thread except the current.
                // Therefore we can use an ordinary --
                Debug.Assert(_pendingWake == 1);
                _pendingWake--;

                LifoBlockerNode? top = _blockerStack;
                if (top is not null)
                {
                    _blockerStack = top._next;
                    top._next = null;
                }
                else
                {
                    _racingUnblocks++;
                    Debug.Assert(_racingUnblocks != ushort.MaxValue);
                }

                // No new wakes can be pended while we are holding the lock for the purpose of
                // clearing an existing pending wake.
                // Thus we do not check _pendingWake after releasing the lock in this case.
                Debug.Assert(_pendingWake == 0);
                _blockerStackLock.Release();

                if (top is not null)
                {
                    if (_maxSpinLimitScaled == 0)
                    {
                        top._blocker.WakeOne();
                    }
                    else
                    {
                        // Read pre-park fields and publish wake metadata before releasing the blocker, as the woken thread
                        // may immediately reuse the node for a subsequent park.
                        long now = Stopwatch.GetTimestamp();
                        long waitStart = top._waitStartTimestamp;
                        bool refusedByCap = top._refusedByCap;
                        bool covered = top._covered;
                        int trialSpinLimitScaled = top._trialSpinLimitScaled;

                        int trialResult = 0;
                        if (refusedByCap && !covered)
                        {
                            trialResult = TrialCapStep(now - waitStart);
                        }
                        else if (trialSpinLimitScaled != 0 && !covered)
                        {
                            int arrivalScaled = ToScaledUsec(now - waitStart);
                            int longSpinLimitScaled = LongSpinLimitScaled();
                            if (arrivalScaled < longSpinLimitScaled)
                            {
                                trialResult = Math.Max(1, arrivalScaled - trialSpinLimitScaled);
                            }
                            else
                            {
                                // A long spin would have run out before this wake.
                                RecordLongSpin(longSpinLimitScaled - trialSpinLimitScaled, dispatchScaled: 0, isLone: false);
                            }
                        }

                        top._trialResult = trialResult;
                        top._wakeIssuedTimestamp = now;
                        top._blocker.WakeOne();

                        if (waitStart != 0 && !refusedByCap)
                        {
                            RecordSpinArrival(now - waitStart, covered);
                        }
                    }
                }

                return;
            }
        }

        // Used when waiter times out
        private bool TryRemove(LifoBlockerNode node)
        {
            bool removed = false;
            _blockerStackLock.Acquire();

            LifoBlockerNode? current = _blockerStack;
            if (current == node)
            {
                _blockerStack = node._next;
                node._next = null;
                removed = true;
            }
            else
            {
                while (current is not null)
                {
                    if (current._next == node)
                    {
                        current._next = node._next;
                        node._next = null;
                        removed = true;
                        break;
                    }

                    current = current._next;
                }
            }

            _blockerStackLock.Release();

            // LowLevelLock release is a full fence thus ordinary read of _pendingWake is ok
            if (_pendingWake > 0)
                WakeOneCore();

            return removed;
        }

        // --- Wake latency estimation ---

        // Updates the moving average of wake latency when a thread returns from an OS wake. Samples are clipped at
        // MaxWakeLatencySampleScaled so scheduler preemptions do not skew the estimate of idle-core wake cost.
        // The wake of a lone spinner that was refused a long spin also moves the typical wake latency of lone spinners.
        private void RecordWakeLatency(LifoBlockerNode node, bool refusedAlone)
        {
            long issued = node._wakeIssuedTimestamp;
            if (issued == 0)
            {
                return;
            }

            node._wakeIssuedTimestamp = 0;

            int sampleScaled = Math.Min(ToScaledUsec(Stopwatch.GetTimestamp() - issued), MaxWakeLatencySampleScaled);
            int scaled = _wakeLatencyUsecScaled;
            _wakeLatencyUsecScaled = scaled - (scaled >> WakeLatencyAverageShift) + (sampleScaled >> WakeLatencyAverageShift);

            if (refusedAlone)
            {
                // Steps of the same size up and down settle at the median, which a few long wakes hardly move.
                int typical = _loneWakeLatencyUsecScaled;
                int step = Math.Max(1, typical >> LoneWakeLatencyStepShift);
                _loneWakeLatencyUsecScaled = sampleScaled > typical ? typical + step : Math.Max(0, typical - step);
            }
        }

        // Converts a Stopwatch interval to scaled microseconds, clamping at one second to prevent 64-bit multiplication overflow.
        private static int ToScaledUsec(long ticks) =>
            (int)(Math.Clamp(ticks, 0, Stopwatch.Frequency) * (1_000_000L << UsecScaleShift) / Stopwatch.Frequency);

        // --- Spin duration control ---

        // Floor of the adaptive spin duration: max(MinSpinLimitUsec, W / 2^SpinLowerLimitWakeShift), capped at _maxSpinLimitScaled.
        // Keeping the floor proportional to W prevents request-response workloads from collapsing into a sticky low-spin state
        // when missed spins add wake latency to subsequent inter-arrival times.
        private int SpinLowerLimitScaled() =>
            Math.Min(_maxSpinLimitScaled, Math.Max(MinSpinLimitScaled, _wakeLatencyUsecScaled >> SpinLowerLimitWakeShift));

        // Cut-off of pointless spinning: SpinUpperLimitWakeFactor * W, capped at _maxSpinLimitScaled.
        private int SpinUpperLimitScaled() =>
            Math.Min(_maxSpinLimitScaled, _wakeLatencyUsecScaled * SpinUpperLimitWakeFactor);

        // Active spin limit for a spin starting now, or 0 when spinning is disabled.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int SpinLimitScaled() =>
            _maxSpinLimitScaled == 0 ? 0 : Math.Max(SpinLowerLimitScaled(), Math.Min(_dynamicSpinLimitScaled, SpinUpperLimitScaled()));

        // Updates _dynamicSpinLimitScaled from the time between spin start and signal arrival (claim time for a successful spin,
        // or wake-issue time for a spin that timed out and parked). Arrivals in (limit / 2, upper) step up by W / 16; arrivals
        // at or past upper step down by limit / 16 unless the parked node was covered by a newer LIFO waiter (which consumed any
        // intermediate signals, so this node's wake time does not bound when the first signal arrived).
        private void RecordSpinArrival(long arrivalTicks, bool covered = false)
        {
            int arrival = ToScaledUsec(arrivalTicks);
            int lower = SpinLowerLimitScaled();
            int upper = Math.Max(lower, SpinUpperLimitScaled());
            int limit = Math.Clamp(_dynamicSpinLimitScaled, lower, upper);

            int newLimit;
            if (arrival >= upper)
            {
                if (covered)
                {
                    return;
                }

                newLimit = Math.Max(lower, limit - Math.Max(1, limit >> DynamicSpinLimitStepShift));
            }
            else if (arrival > limit / 2)
            {
                newLimit = Math.Min(upper, limit + Math.Max(1, _wakeLatencyUsecScaled >> DynamicSpinLimitStepShift));
            }
            else
            {
                return;
            }

            if (newLimit != _dynamicSpinLimitScaled)
            {
                _dynamicSpinLimitScaled = newLimit;
            }
        }

        // --- Concurrent spinner cap control ---

        // Applies the deferred spinner-cap adjustment once the worker's first dispatch after claiming a signal completes:
        // a cap-refused trial that found work steps the cap up (capStep > 0); a spin claim that found no work steps it down (capStep < 0).
        // The outcome of a long spin or of a trial for one moves the long spinner width or, for a lone spinner, the lone long spin score.
        internal void RecordClaimOutcome(in ClaimFeedback feedback, bool empty)
        {
            if (feedback.CapStep > 0 ? !empty : empty)
            {
                MoveSpinnerCap(feedback.CapStep);
            }

            if (feedback.ExtraSpinScaled != 0)
            {
                RecordLongSpin(
                    feedback.ExtraSpinScaled,
                    dispatchScaled: empty ? 0 : ToScaledUsec(Stopwatch.GetTimestamp() - feedback.ClaimTick),
                    feedback.IsLone);
            }
        }

        private void RecordSpinRunOut(int spinLimitScaled) => MoveSpinnerCap(WastedSpinCapStep(spinLimitScaled));

        private int CapStepWakeLatencyScaled() => Math.Max(1 << UsecScaleShift, _wakeLatencyUsecScaled);

        // Negative cap step for wastedScaled of unproductive spinning, shared across the current integer cap.
        private int WastedSpinCapStep(int wastedScaled)
        {
            long divisor = (long)CapStepWakeLatencyScaled() * Math.Max(1, _spinnerCap >> SpinnerCapShift);
            return -(int)Math.Clamp((long)wastedScaled * (SpinnerCapOne >> SpinnerCapStepShift) / divisor, 1, int.MaxValue);
        }

        // Positive cap step when an uncovered cap-refused thread is woken within the current spin limit: one spinner (SpinnerCapOne)
        // discounted by the spin cost (1/2^SpinnerCapStepShift spinner per W) that catching the signal by spinning would have spent.
        private int TrialCapStep(long arrivalTicks)
        {
            int arrival = ToScaledUsec(arrivalTicks);
            if (arrival >= SpinLimitScaled())
            {
                return 0;
            }

            int spinCost = (int)((long)arrival * (SpinnerCapOne >> SpinnerCapStepShift) / CapStepWakeLatencyScaled());
            return Math.Max(0, SpinnerCapOne - spinCost);
        }

        private void MoveSpinnerCap(int capStep)
        {
            int cap = _spinnerCap;
            int newCap = (int)Math.Clamp((long)cap + capStep, SpinnerCapOne, int.MaxValue);
            if (newCap != cap)
            {
                _spinnerCap = newCap;
            }
        }

        // --- Long spinner width control ---

        // Long spin limit, measured like the spin limit from the start of the spin.
        private int LongSpinLimitScaled() =>
            Math.Min(_maxSpinLimitScaled, _wakeLatencyUsecScaled * LongSpinLimitWakeFactor);

        // How many threads may spin, the asking one included, for it to go on for a long spin.
        private int LongSpinnerWidth() => (_longSpinnerWidth + SpinnerCapOne / 2) >> SpinnerCapShift;

        // Moves the width after a long spin of one of more than MinLongSpinnerWidth spinners, or after a wait that shows how it would
        // have gone, and the score of the lone spinners after a long spin of one of them. dispatchScaled is the time of the dispatch
        // that the spin led to, 0 if that found no work or if there was none. Finding work is worth a fixed number of wakes to a lone
        // spinner, since the signal would have needed one otherwise. To the others it is worth a share of the dispatch, but no more
        // than the longest regular spin, so that one long or blocking work item does not pay for many long spins. The step is
        // 1/2^SpinnerCapStepShift spinner per wake latency that the spin was shorter or longer than this.
        private void RecordLongSpin(int extraSpinScaled, int dispatchScaled, bool isLone)
        {
            int wakeLatencyScaled = isLone
                ? Math.Max(1 << UsecScaleShift, _loneWakeLatencyUsecScaled)
                : CapStepWakeLatencyScaled();
            int worthScaled = isLone
                ? (dispatchScaled != 0 ? wakeLatencyScaled * LoneLongSpinWakeFactor : 0)
                : Math.Min(dispatchScaled >> LongSpinDispatchShareShift, wakeLatencyScaled * SpinUpperLimitWakeFactor);
            int step = (worthScaled - Math.Max(0, extraSpinScaled)) * (SpinnerCapOne >> SpinnerCapStepShift) / wakeLatencyScaled;
            if (isLone)
            {
                MoveLoneLongSpinScore(step);
                return;
            }

            int width = _longSpinnerWidth;
            int newWidth = Math.Clamp(width + step, MinLongSpinnerWidth << SpinnerCapShift, MaxLongSpinnerWidth << SpinnerCapShift);
            if (newWidth != width)
            {
                _longSpinnerWidth = newWidth;
            }
        }

        private void MoveLoneLongSpinScore(int step)
        {
            int score = _loneLongSpinScore;
            int newScore = Math.Clamp(score + step, 0, SpinnerCapOne);
            if (newScore != score)
            {
                _loneLongSpinScore = newScore;
            }
        }

        private struct Counts : IEquatable<Counts>
        {
            private const byte SignalCountShift = 0;
            private const byte WaiterCountShift = 16;
            private const byte CountOfWaitersSignaledToWakeShift = 32;
            private const byte SpinnerCountShift = 48;

            private ulong _data;

            private Counts(ulong data) => _data = data;

            private ushort GetUInt16Value(byte shift) => (ushort)(_data >> shift);

            public ushort SignalCount
            {
                get => GetUInt16Value(SignalCountShift);
            }

            public Counts InterlockedIncrementSignalCount()
            {
                var countsAfterUpdate = new Counts(Interlocked.Add(ref _data, 1ul << SignalCountShift));
                Debug.Assert(countsAfterUpdate.SignalCount != ushort.MaxValue); // overflow check
                return countsAfterUpdate;
            }

            public void DecrementSignalCount()
            {
                Debug.Assert(SignalCount != 0);
                _data -= (ulong)1 << SignalCountShift;
            }

            public ushort WaiterCount
            {
                get => GetUInt16Value(WaiterCountShift);
            }

            public void DecrementWaiterCount()
            {
                Debug.Assert(WaiterCount != 0);
                _data -= (ulong)1 << WaiterCountShift;
            }

            public void IncrementWaiterCount()
            {
                _data += (ulong)1 << WaiterCountShift;
                Debug.Assert(WaiterCount != 0);
            }

            public void InterlockedDecrementWaiterCount()
            {
                var countsAfterUpdate = new Counts(Interlocked.Add(ref _data, unchecked((ulong)-1) << WaiterCountShift));
                Debug.Assert(countsAfterUpdate.WaiterCount != ushort.MaxValue); // underflow check
            }

            public Counts InterlockedIncrementWaiterCount()
            {
                var countsAfterUpdate = new Counts(Interlocked.Add(ref _data, unchecked((ulong)1) << WaiterCountShift));
                Debug.Assert(countsAfterUpdate.WaiterCount != ushort.MaxValue); // overflow check
                return countsAfterUpdate;
            }

            public ushort CountOfWaitersSignaledToWake
            {
                get => GetUInt16Value(CountOfWaitersSignaledToWakeShift);
            }

            public void AddCountOfWaitersSignaledToWake(uint value)
            {
                _data += (ulong)value << CountOfWaitersSignaledToWakeShift;
                var countsAfterUpdate = new Counts(_data);
                Debug.Assert(countsAfterUpdate.CountOfWaitersSignaledToWake != ushort.MaxValue); // overflow check
            }

            public void DecrementCountOfWaitersSignaledToWake()
            {
                Debug.Assert(CountOfWaitersSignaledToWake != 0);
                _data -= (ulong)1 << CountOfWaitersSignaledToWakeShift;
            }

            public ushort SpinnerCount
            {
                get => GetUInt16Value(SpinnerCountShift);
            }

            public void DecrementSpinnerCount()
            {
                Debug.Assert(SpinnerCount != 0);
                _data -= (ulong)1 << SpinnerCountShift;
            }

            public void IncrementSpinnerCount()
            {
                _data += (ulong)1 << SpinnerCountShift;
                Debug.Assert(SpinnerCount != 0);
            }

            // A plain read of the 64-bit field can tear on 32-bit platforms.
            public readonly Counts ReadAtomic() =>
#if TARGET_64BIT
                new Counts(_data);
#else
                new Counts(Volatile.Read(in _data));
#endif

            public Counts InterlockedCompareExchange(Counts newCounts, Counts oldCounts) =>
                new Counts(Interlocked.CompareExchange(ref _data, newCounts._data, oldCounts._data));

            public static bool operator ==(Counts lhs, Counts rhs) => lhs.Equals(rhs);
            public static bool operator !=(Counts lhs, Counts rhs) => !lhs.Equals(rhs);

            public override bool Equals([NotNullWhen(true)] object? obj) => obj is Counts other && Equals(other);
            public bool Equals(Counts other) => _data == other._data;
            public override int GetHashCode() => (int)_data + (int)(_data >> 32);
        }

        [StructLayout(LayoutKind.Explicit, Size = 2 * PaddingHelpers.CACHE_LINE_SIZE)]
        private struct CacheLineSeparatedCounts
        {
            // SAFETY: Overlaps no other field.
            [FieldOffset(PaddingHelpers.CACHE_LINE_SIZE)]
            public safe Counts _counts;
        }
    }
}
