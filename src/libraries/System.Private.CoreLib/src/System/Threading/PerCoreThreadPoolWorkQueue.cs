// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Internal;
using System.Numerics;

using DispatchResult = System.Threading.IThreadPoolWorkQueue.DispatchResult;
using WorkQueueUnused = System.Collections.Concurrent.ConcurrentQueue<object>;



namespace System.Threading
{
    /// <summary>
    /// A thread pool work queue implementation that uses per-core segmented FIFO and work-stealing queues.
    /// </summary>
    internal sealed class PerCoreThreadPoolWorkQueue : IThreadPoolWorkQueue
    {
        internal abstract class WorkQueueBase
        {
            // This implementation provides an unbounded, multi-producer multi-consumer queue
            // that supports the standard Enqueue/Dequeue operations.
            // It is composed of a linked list of bounded ring buffers, each of which has an enqueue
            // and a dequeue index, isolated from each other to minimize false sharing.  As long as
            // the number of elements in the queue remains less than the size of the current
            // buffer (Segment), no additional allocations are required for enqueued items.  When
            // the number of items exceeds the size of the current segment, the current segment is
            // "frozen" to prevent further enqueues, and a new segment is linked from it and set
            // as the new tail segment for subsequent enqueues.  As old segments are consumed by
            // dequeues, the dequeue reference is updated to point to the segment that dequeuers should
            // try next.

            /// <summary>
            /// Initial length of the segments used in the queue.
            /// </summary>
            internal const int InitialSegmentLength = 32;

            /// <summary>
            /// Maximum length of the segments used in the queue.  This is a somewhat arbitrary limit:
            /// larger means that as long as we don't exceed the size, we avoid allocating more segments,
            /// but if we do exceed it, then the segment becomes garbage.
            /// </summary>
            internal const int MaxSegmentLength = 1024 * 1024;

            /// <summary>
            /// Lock used to protect cross-segment operations"/>
            /// and any operations that need to get a consistent view of them.
            /// </summary>
            internal readonly object _addSegmentLock = new object();

            // The index of the current queue in a group of similar queues.
            internal readonly uint _queueIndex;

            [StructLayout(LayoutKind.Explicit, Size = Internal.PaddingHelpers.CACHE_LINE_SIZE * 3)]
            internal struct PaddedQueueEnds
            {
                [FieldOffset(Internal.PaddingHelpers.CACHE_LINE_SIZE * 1)]
                public int Dequeue;
                [FieldOffset(Internal.PaddingHelpers.CACHE_LINE_SIZE * 2)]
                public int Enqueue;
                [FieldOffset(Internal.PaddingHelpers.CACHE_LINE_SIZE * 2 + sizeof(int))]
                public uint EnqueueEpoch;
                [FieldOffset(Internal.PaddingHelpers.CACHE_LINE_SIZE * 2 + sizeof(int) * 2)]
                public int TailSinglePos;
            }

            internal WorkQueueBase(int index)
            {
                _queueIndex = (uint)index;
            }

            internal class QueueSegmentBase
            {
                /// <summary>The array of items in this queue.  Each slot contains the item in that slot and its "sequence number".</summary>
                internal readonly Slot[] _slots;

                /// <summary>Mask for quickly accessing a position within the queue's array.</summary>
                internal readonly int _slotsMask;

                /// <summary>The queue end positions, with padding to help avoid false sharing contention.</summary>
                internal PaddedQueueEnds _queueEnds; // mutable struct: do not make this readonly

                /// <summary>Indicates whether the segment has been marked such that no additional items may be enqueued.</summary>
                internal bool _frozenForEnqueues;

                /// <summary>Creates the segment.</summary>
                /// <param name="length">
                /// The maximum number of elements the segment can contain.  Must be a power of 2.
                /// </param>
                internal QueueSegmentBase(int length)
                {
                    // Validate the length
                    Debug.Assert(length >= 2, $"Must be >= 2, got {length}");
                    Debug.Assert((length & (length - 1)) == 0, $"Must be a power of 2, got {length}");

                    // Initialize the slots and the mask.  The mask is used as a way of quickly doing "% _slots.Length",
                    // instead letting us do "& _slotsMask".
                    var slots = new Slot[length];
                    _slotsMask = length - 1;

                    // Initialize the sequence number for each slot.  The sequence number provides a ticket that
                    // allows dequeuers to know whether they can dequeue and enqueuers to know whether they can
                    // enqueue.  An enqueuer at position N can enqueue when the sequence number is N, and a dequeuer
                    // for position N can dequeue when the sequence number is N + 1.  When an enqueuer is done writing
                    // at position N, it sets the sequence number to N + 1 so that a dequeuer will be able to dequeue,
                    // and when a dequeuer is done dequeueing at position N, it sets the sequence number to N + _slots.Length,
                    // so that when an enqueuer loops around the slots, it'll find that the sequence number at
                    // position N is N.  This also means that when an enqueuer finds that at position N the sequence
                    // number is < N, there is still a value in that slot, i.e. the segment is full, and when a
                    // dequeuer finds that the value in a slot is < N + 1, there is nothing currently available to
                    // dequeue. (It is possible for multiple enqueuers to enqueue concurrently, writing into
                    // subsequent slots, and to have the first enqueuer take longer, so that the slots for 1, 2, 3, etc.
                    // may have values, but the 0th slot may still be filled... in that case, TryDequeue will
                    // return false.)
                    for (int i = 0; i < slots.Length; i++)
                    {
                        slots[i].SequenceNumber = i;
                    }

                    _queueEnds.TailSinglePos = -1;
                    _slots = slots;
                }

                // The state of a slot as a difference between SequenceNumber of a slot and its index.
                //   0: - empty slot
                //   1: - full slot
                //   _slots.Length: - becomes Empty when enqueue position wraps around the segment.
                internal const int Empty = 0;
                internal const int Full = 1;

                /// <summary>Represents a slot in the queue.</summary>
                [DebuggerDisplay("Item = {Item}, SequenceNumber = {SequenceNumber}")]
                [StructLayout(LayoutKind.Auto)]
                internal struct Slot
                {
                    /// <summary>The item.</summary>
                    internal object? Item;
                    /// <summary>The sequence number for this slot, used to synchronize between enqueuers and dequeuers.</summary>
                    internal int SequenceNumber;
#if TARGET_64BIT
                    private const uint IsWorkerSingleFlag = 0x8000_0000u;
                    internal const uint TimestampMask = 0x7FFF_FFFFu;

                    // Takes space that would otherwise be alignment padding, so the slot does not get bigger.
                    // Top bit marks single-item worker FIFO enqueues; low 31 bits store wait-time timestamp.
                    private uint _enqueueInfo;
#endif

                    internal readonly bool IsWorkerSingle
                    {
                        [MethodImpl(MethodImplOptions.AggressiveInlining)]
                        get
                        {
#if TARGET_64BIT
                            return (_enqueueInfo & IsWorkerSingleFlag) != 0;
#else
                            return false;
#endif
                        }
                    }

                    [MethodImpl(MethodImplOptions.AggressiveInlining)]
                    internal void SetEnqueueInfo(uint enqueueTimestamp, bool isWorkerSingle)
                    {
#if TARGET_64BIT
                        _enqueueInfo = (isWorkerSingle ? IsWorkerSingleFlag : 0u) | (WaitTimeTracking.IsEnabled ? (enqueueTimestamp & TimestampMask) : 0u);
#endif
                    }

                    /// <summary>
                    /// When the item was enqueued (see <see cref="WaitTimeTracking.GetTimestamp"/>), or 0 when wait time tracking
                    /// is disabled. Like <see cref="Item"/>, it must be written before the slot is published and read before
                    /// the slot is released.
                    /// </summary>
                    internal uint EnqueueTimestamp
                    {
                        [MethodImpl(MethodImplOptions.AggressiveInlining)]
                        readonly get
                        {
#if TARGET_64BIT
                            return WaitTimeTracking.IsEnabled ? (_enqueueInfo & TimestampMask) : 0;
#else
                            return 0;
#endif
                        }
                        [MethodImpl(MethodImplOptions.AggressiveInlining)]
                        set
                        {
#if TARGET_64BIT
                            if (WaitTimeTracking.IsEnabled)
                            {
                                _enqueueInfo = value & TimestampMask;
                            }
#endif
                        }
                    }
                }

                internal ref Slot this[int i]
                {
                    [MethodImpl(MethodImplOptions.AggressiveInlining)]
                    get
                    {
                        return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_slots), i & _slotsMask);
                    }
                }

                /// <summary>Gets the "freeze offset" for this segment.</summary>
                internal int FreezeOffset => _slots.Length * 2;

                // typical use is for debugging
                // Also, EnqueueAtHighPriority uses this to find the shortest, approximately, fifo queue.
                internal int Count
                {
                    get
                    {
                        // If the queue is not quiescent, races are unavoidable and the result is approximation.
                        // Read the dequeue first, so that overestimating is more likely than underestimating.
                        int deq = Volatile.Read(ref _queueEnds.Dequeue);
                        int count = _queueEnds.Enqueue - deq;

                        // A frozen segment has its Enqueue inflated by FreezeOffset. We cannot just mask the count, since
                        // that would make a completely full segment appear empty.
                        if (count >= FreezeOffset)
                        {
                            count -= FreezeOffset;
                        }

                        return Math.Clamp(count, 0, _slots.Length);
                    }
                }

                // for debugging
                internal IEnumerable<object> GetQueuedWorkItems()
                {
                    Slot[] slots = _slots;
                    for (int i = 0; i < slots.Length; i++)
                    {
                        object? item = slots[i].Item;
                        if (item != null)
                        {
                            yield return item;
                        }
                    }
                }
            }
        }

        /// This flavor of the queue only supports Enqueue and Dequeue and that allows for some simplifications.
        /// We use multiple queues like this to implement a "global queue" - so that multiple enqueuer threads
        /// would not compete for the same queue.
        ///
        /// For a single queue the fifo order mostly holds, but is not guaranteed as concurrent dequeue operations
        /// do not necessarily finish in the same order as they start. The combined "global" queue guarantees
        /// even less. However, the dequeuing strategy tries to be fair, thus no single item should be
        /// arbitrarily delayed while other items make progress.
        /// Basically the "global" queue provides overall fairness at some cost to the throughput.
        [DebuggerDisplay("Count = {Count}")]
        internal sealed class FifoWorkQueue : WorkQueueBase
        {
            /// <summary>The current enqueue segment.</summary>
            internal QueueSegment _enqSegment;
            /// <summary>The current dequeue segment.</summary>
            internal QueueSegment _deqSegment;

            /// <summary>
            /// Initializes a new instance of the <see cref="FifoWorkQueue"/> class.
            /// </summary>
            internal FifoWorkQueue(int index)
                : base(index)
            {
                _enqSegment = _deqSegment = new QueueSegment(InitialSegmentLength);
            }

            // for debugging
            internal int Count
            {
                get
                {
                    int count = 0;
                    for (QueueSegment? s = _deqSegment; s != null; s = s._nextSegment)
                    {
                        count += s.Count;
                    }
                    return count;
                }
            }

            // for debugging
            internal IEnumerable<object> GetQueuedWorkItems()
            {
                for (QueueSegment? s = _deqSegment; s != null; s = s._nextSegment)
                {
                    foreach (object item in s.GetQueuedWorkItems())
                    {
                        yield return item;
                    }
                }
            }

            /// <summary>
            /// Adds an object to the top of the queue
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal void Enqueue(object item, bool isWorkerSingle = false)
            {
                // try enqueuing. Should normally succeed unless we need a new segment.
                if (!_enqSegment.TryEnqueue(item, isWorkerSingle))
                {
                    // If we're unable to enqueue, this segment will never take enqueues again.
                    // we need to take a slow path that will try adding a new segment.
                    EnqueueSlow(item, isWorkerSingle);
                }
            }

            /// <summary>
            /// Slow path for enqueue, adding a new segment if necessary.
            /// </summary>
            private void EnqueueSlow(object item, bool isWorkerSingle)
            {
                while (true)
                {
                    QueueSegment currentSegment = _enqSegment;
                    if (currentSegment.TryEnqueue(item, isWorkerSingle))
                    {
                        return;
                    }

                    // take the lock to add a new segment
                    // we can make this optimistically lock free, but it is a rare code path
                    // and we do not want stampeding enqueuers allocating a lot of new segments when only one will win.
                    lock (_addSegmentLock)
                    {
                        if (currentSegment == _enqSegment)
                        {
                            // Make sure that no more items could be added to the current segment.
                            // NB: there may be some strugglers still finishing up out-of-order enqueues
                            //     TryDequeue knows how to deal with that.
                            currentSegment.EnsureFrozenForEnqueues();

                            // We determine the new segment's length based on the old length.
                            // In general, we double the size of the segment, to make it less likely
                            // that we'll need to grow again.
                            int nextSize = Math.Min(currentSegment._slots.Length * 2, MaxSegmentLength);
                            var newEnq = new QueueSegment(nextSize);

                            // Hook up the new enqueue segment.
                            // Release _nextSegment so that retiring dequeuers acquiring it observe EnsureFrozenForEnqueues,
                            // and release _enqSegment so that lock-free enqueuers using newEnq observe _nextSegment.
                            Volatile.Write(ref currentSegment._nextSegment, newEnq);
                            Volatile.Write(ref _enqSegment, newEnq);
                        }
                    }
                }
            }

            /// <summary>
            /// Removes an object at the bottom of the queue
            /// Returns null if the queue is empty.
            /// </summary>
            internal object? TryDequeue(ref bool missedSteal)
            {
                var currentSegment = _deqSegment;

                // The caller's missedSteal may already be set - by an earlier queue in the same scan, or deliberately
                // by the dispatch loop. That must not prevent us from moving past a drained segment, so the decision
                // to take the slow path is based only on what happened with this queue.
                bool localMissedSteal = false;
                object? result = currentSegment.TryDequeue(ref localMissedSteal);

                if (result == null &&
                    !localMissedSteal &&
                    currentSegment._nextSegment != null)
                {
                    // slow path that fixes up segments
                    result = TryDequeueSlow(currentSegment, ref localMissedSteal);
                }

                missedSteal |= localMissedSteal;
                return result;
            }

            /// <summary>
            /// Slow path for Dequeue, removing frozen segments as needed.
            /// </summary>
            private object? TryDequeueSlow(QueueSegment currentSegment, ref bool missedSteal)
            {
                object? result;
                QueueSegment? nextSegment = Volatile.Read(ref currentSegment._nextSegment);
                while (true)
                {
                    // At this point we know that this segment has been frozen for additional enqueues. But between
                    // the time that we ran TryDequeue and checked for a next segment,
                    // another item could have been added.  Try to dequeue one more time
                    // to confirm that the segment is indeed empty.
                    // Acquire _nextSegment before this final check so that we observe EnsureFrozenForEnqueues.
                    Debug.Assert(nextSegment != null);
                    result = currentSegment.TryDequeueThoroughly();
                    if (result != null)
                    {
                        return result;
                    }

                    // Current segment is frozen (nothing more can be added) and empty (nothing is in it).
                    // Update _deqSegment to point to the next segment in the list, assuming no one's beat us to it.
                    if (currentSegment == _deqSegment)
                    {
                        Interlocked.CompareExchange(ref _deqSegment, nextSegment, currentSegment);
                    }

                    currentSegment = _deqSegment;

                    // Try to take.  If we're successful, we're done.
                    result = currentSegment.TryDequeue(ref missedSteal);
                    if (result != null)
                    {
                        return result;
                    }

                    // Check to see whether this segment is the last. If it is, we can consider
                    // this to be a moment-in-time when the queue is empty.
                    nextSegment = Volatile.Read(ref currentSegment._nextSegment);
                    if (nextSegment == null)
                    {
                        return null;
                    }
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal bool MayHaveItems()
            {
                QueueSegment seg = Volatile.Read(ref _deqSegment);
                int deq = Volatile.Read(ref seg._queueEnds.Dequeue);
                return Volatile.Read(ref seg._queueEnds.Enqueue) != deq ||
                    Volatile.Read(ref seg._nextSegment) is not null;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal object? PeekLoneWorkerItem(out QueueSegment segment, out int position)
            {
                segment = _deqSegment;
                position = Volatile.Read(ref segment._queueEnds.Dequeue);
                if (!Volatile.Read(ref segment._frozenForEnqueues) &&
                    Volatile.Read(ref segment[position].SequenceNumber) == position + QueueSegmentBase.Full &&
                    Volatile.Read(ref segment._queueEnds.Enqueue) == position + 1 &&
                    segment._nextSegment is null)
                {
                    bool isWorkerSingle = segment[position].IsWorkerSingle;
                    object? item = segment[position].Item;
                    if (isWorkerSingle && item is not null && Volatile.Read(ref segment._queueEnds.Dequeue) == position)
                    {
                        return item;
                    }
                }

                return null;
            }

            internal LoneItemState CheckLoneItem(QueueSegment segment, int position, object item)
            {
                if (_deqSegment != segment || segment._nextSegment is not null || Volatile.Read(ref segment._frozenForEnqueues))
                {
                    return LoneItemState.Changed;
                }

                int curDeq = Volatile.Read(ref segment._queueEnds.Dequeue);
                int curEnq = Volatile.Read(ref segment._queueEnds.Enqueue);
                if (curDeq == position)
                {
                    if (Volatile.Read(ref segment[position].SequenceNumber) == position + QueueSegmentBase.Full &&
                        segment[position].Item == item)
                    {
                        return curEnq == position + 1 ? LoneItemState.Unchanged : LoneItemState.Changed;
                    }

                    return LoneItemState.Busy;
                }

                if (curEnq - curDeq <= 0)
                {
                    return LoneItemState.TakenByOwner;
                }

                if (curEnq == curDeq + 1 &&
                    Volatile.Read(ref segment[curDeq].SequenceNumber) == curDeq + QueueSegmentBase.Full &&
                    segment[curDeq].IsWorkerSingle &&
                    Volatile.Read(ref segment._queueEnds.Dequeue) == curDeq)
                {
                    return LoneItemState.TakenByOwner;
                }

                return LoneItemState.Changed;
            }

            /// <summary>
            /// Provides a multi-producer, multi-consumer thread-safe bounded segment.  When the queue is full,
            /// enqueues fail and return false.  When the queue is empty, dequeues fail and return null.
            /// These segments are linked together to form the unbounded queue.
            /// </summary>
            [DebuggerDisplay("Count = {Count}")]
            internal sealed class QueueSegment : QueueSegmentBase
            {
                /// <summary>The segment following this one in the queue, or null if this segment is the last in the queue.</summary>
                internal QueueSegment? _nextSegment;

                /// <summary>Creates the segment.</summary>
                /// <param name="length">
                /// The maximum number of elements the segment can contain.  Must be a power of 2.
                /// </param>
                internal QueueSegment(int length) : base(length)
                {
                }

                /// <summary>
                /// Tries to dequeue an element from the queue.
                /// Returns null if the segment is empty.
                /// </summary>
                internal object? TryDequeueThoroughly()
                {
                    // Loop in case of contention...
                    SpinWait sw = default;
                    while (true)
                    {
                        int position = _queueEnds.Dequeue;
                        ref Slot slot = ref this[position];

                        // Read the sequence number for the slot.
                        // Should read before reading Item, but we read Item after CAS, so ordinary read is ok.
                        int diff = slot.SequenceNumber - position;

                        // Check if the slot is considered Full in the current generation.
                        if (diff == Full)
                        {
                            // Attempt to acquire the slot for Dequeuing.
                            if (Interlocked.CompareExchange(ref _queueEnds.Dequeue, position + 1, position) == position)
                            {
                                var item = slot.Item;
                                uint enqueueTimestamp = slot.EnqueueTimestamp;
                                slot.Item = null;

                                // make the slot appear empty in the next generation
                                Volatile.Write(ref slot.SequenceNumber, position + 1 + _slotsMask);
                                WaitTimeTracking.RecordGlobal(enqueueTimestamp);
                                return item;
                            }

                            // lost a race to another dequeuer
                        }
                        else if (diff < Full)
                        {
                            // The sequence number was less than what we needed, which means we cannot return this item.
                            // Check if we have reached Enqueue and return null indicating the segment is in empty state.
                            // Read _frozenForEnqueues before Enqueue: a set flag guarantees that Enqueue includes FreezeOffset.
                            bool frozen = Volatile.Read(ref _frozenForEnqueues);
                            int currentEnqueue = _queueEnds.Enqueue;
                            if (currentEnqueue == position || (frozen && currentEnqueue == position + FreezeOffset))
                            {
                                return null;
                            }

                            // The enqueuer went ahead and took a slot, but it has not finished filling the value.
                            // We cannot return `null` since the segment is not empty, so we must retry.
                        }

                        // Or we have a stale dequeue value. Another dequeuer was quicker than us.
                        // We should retry with a new dequeue.
                        sw.SpinOnce(sleep1Threshold: -1);
                    }
                }

                /// <summary>
                /// Tries to dequeue an element from the queue with bounded contention retries.
                /// - Returns an item, if successful.
                /// - Returns null if the segment is empty.
                /// - Returns null + sets missedSteal if contention is high or an in-flight enqueue has not
                ///   finished writing its slot yet, so the caller can try other queues and ensure a follow-up scan.
                /// </summary>
                internal object? TryDequeue(ref bool missedSteal)
                {
                    int retriesLeft = 4;
                    while (true)
                    {
                        int position = _queueEnds.Dequeue;
                        ref Slot slot = ref this[position];

                        // Read the sequence number for the slot.
                        // Should read before reading Item, but we read Item after CAS, so ordinary read is ok.
                        int sequenceNumber = slot.SequenceNumber;
                        int diff = sequenceNumber - position;

                        // Check if the slot is considered Full in the current generation.
                        if (diff == Full)
                        {
                            // Attempt to acquire the slot for Dequeuing.
                            if (Interlocked.CompareExchange(ref _queueEnds.Dequeue, position + 1, position) == position)
                            {
                                var item = slot.Item;
                                uint enqueueTimestamp = slot.EnqueueTimestamp;
                                slot.Item = null;

                                // make the slot appear empty in the next generation
                                Volatile.Write(ref slot.SequenceNumber, position + 1 + _slotsMask);
                                WaitTimeTracking.RecordGlobal(enqueueTimestamp);
                                return item;
                            }

                            // Lost a race to another dequeuer; Dequeue has advanced.
                        }
                        else if (diff < Full)
                        {
                            // The slot is not marked Full yet. Check whether the segment is empty or an enqueuer is mid-write.
                            // Read _frozenForEnqueues before Enqueue: a set flag guarantees that Enqueue includes FreezeOffset.
                            bool frozen = Volatile.Read(ref _frozenForEnqueues);
                            int currentEnqueue = _queueEnds.Enqueue;
                            if (currentEnqueue == position || (frozen && currentEnqueue == position + FreezeOffset))
                            {
                                return null;
                            }

                            if (retriesLeft == 0)
                            {
                                missedSteal = true;
                                return null;
                            }

                            retriesLeft--;
                            Thread.SpinWait(1);
                            continue;
                        }

                        // Another dequeuer advanced Dequeue. Retry a bounded number of times before moving on to another queue.
                        if (retriesLeft == 0)
                        {
                            missedSteal = true;
                            return null;
                        }

                        retriesLeft--;
                    }
                }

                /// <summary>
                /// Attempts to enqueue the item.
                /// If successful, the item will be stored in the queue and true will be returned;
                /// otherwise, the item won't be stored, the segment will be frozen and false will be returned.
                /// </summary>
                public bool TryEnqueue(object item, bool isWorkerSingle = false)
                {
                    uint enqueueTimestamp = WaitTimeTracking.GetEnqueueTimestamp();
                    while (true)
                    {
                        int position = _queueEnds.Enqueue;
                        ref Slot slot = ref this[position];

                        // Read the sequence number for the enqueue position.
                        // Should read before writing Item, but our write is after CAS, so ordinary read is ok.
                        int sequenceNumber = slot.SequenceNumber;

                        // The slot is empty and ready for us to enqueue into it if its sequence number matches the slot.
                        if (sequenceNumber == position)
                        {
                            // Reserve the slot for Enqueuing.
                            // The CAS orders _queueEnds.Enqueue before EnsureWorkerRequested()'s request-flag check;
                            // if a dequeuer observes the advanced Enqueue before the Full release below, TryDequeue
                            // retries briefly and sets missedSteal so another scan is requested.
                            if (Interlocked.CompareExchange(ref _queueEnds.Enqueue, position + 1, position) == position)
                            {
                                slot.Item = item;
                                slot.SetEnqueueInfo(enqueueTimestamp, isWorkerSingle);
                                Volatile.Write(ref slot.SequenceNumber, position + Full);
                                return true;
                            }
                        }
                        else if (sequenceNumber - position < 0)
                        {
                            // The sequence number was less than what we needed, which means we have caught up with previous generation
                            // Technically it's possible that we have dequeuers in progress and spaces are or about to be available.
                            // We still would be better off with a new segment.
                            return false;
                        }

                        // Lost a race to another enqueue. Need to retry.
                        // No need to wait though. Either the current or the other thread use "wrong" queue.
                        // Waiting would not help with that.
                    }
                }

                internal void EnsureFrozenForEnqueues()
                {
                    // flag used to ensure we don't increase the enqueue more than once
                    if (!_frozenForEnqueues)
                    {
                        // Increase the enqueue by FreezeOffset atomically before setting the flag,
                        // so that readers observing _frozenForEnqueues also observe FreezeOffset in Enqueue.
                        // Enqueuing will be impossible after that; dequeuers would need to dequeue 2 generations to catch up, and they can't.
                        Interlocked.Add(ref _queueEnds.Enqueue, FreezeOffset);
                        Volatile.Write(ref _frozenForEnqueues, true);
                    }
                }
            }
        }

        /// <summary>
        /// A flavor of the queue that is similar to the fifo queue, but also supports Pop, Remove and Move operations.
        /// - Pop is used to implement Busy-Leaves scheduling strategy.
        /// - Remove is used when the caller finds it beneficial to execute a workitem "inline" after it has been scheduled.
        ///   (such as waiting on a task completion).
        /// - Move is used to rebalance queues if one is found to be "rich" by stealing 1/2 of its queue.
        ///   (a divide-and-conquer mitigation for contention among thieves if a few queues contain most of tasks)
        ///
        /// We create multiple such "local" queues and associate with CPU cores.
        /// </summary>
        [DebuggerDisplay("Count = {Count}")]
        internal sealed class WorkStealingQueue : WorkQueueBase
        {
            /// <summary>
            /// When a segment has more than this, we steal half of its slots.
            /// Intuitively, moving too few items is not profitable due to per-move overhead.
            /// The number is somewhat arbitrary chosen, considering extra complexity of the move vs. steal.
            /// The benchmarks show that it is not critical for this number to be precise.
            /// </summary>
            internal const int MoveThreshold = 32;

            /// <summary>The current enqueue segment.</summary>
            internal QueueSegment _enqSegment;
            /// <summary>The current dequeue segment.</summary>
            internal QueueSegment _deqSegment;

            /// <summary>
            /// Wait time statistics flushed by the threads that dispatch on this queue's core.
            /// Null when wait time tracking is disabled.
            /// </summary>
            internal readonly WaitTimeTracking.Accumulator? _waitTimes;

            /// <summary>
            /// Initializes a new instance of the <see cref="WorkStealingQueue"/> class.
            /// </summary>
            internal WorkStealingQueue(int index)
                  : base(index)
            {
                if (WaitTimeTracking.IsEnabled)
                {
                    _waitTimes = new WaitTimeTracking.Accumulator();
                }

                _enqSegment = _deqSegment = new QueueSegment(InitialSegmentLength);
            }

            // for debugging
            internal int Count
            {
                get
                {
                    int count = 0;
                    for (QueueSegment? s = _deqSegment; s != null; s = s._nextSegment)
                    {
                        count += s.Count;
                    }
                    return count;
                }
            }

            // for debugging
            internal IEnumerable<object> GetQueuedWorkItems()
            {
                for (QueueSegment? s = _deqSegment; s != null; s = s._nextSegment)
                {
                    foreach (object item in s.GetQueuedWorkItems())
                    {
                        yield return item;
                    }
                }
            }

            /// <summary>
            /// Adds an object to the top of the queue
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal void Enqueue(object item, bool isSingle = false)
            {
                // try enqueuing. Should normally succeed unless we need a new segment.
                if (!_enqSegment.TryEnqueue(item, isSingle))
                {
                    // If we're unable to enqueue, this segment is full.
                    // we need to take a slow path that will try adding a new segment.
                    EnqueueSlow(item, isSingle);
                }
            }

            /// <summary>
            /// Slow path for Enqueue, adding a new segment if necessary.
            /// </summary>
            private void EnqueueSlow(object item, bool isSingle)
            {
                QueueSegment currentSegment = _enqSegment;
                while (true)
                {
                    if (currentSegment.TryEnqueue(item, isSingle))
                    {
                        return;
                    }
                    currentSegment = EnsureNextSegment(currentSegment);
                }
            }

            private QueueSegment EnsureNextSegment(QueueSegment currentSegment)
            {
                QueueSegment? nextSegment = currentSegment._nextSegment;
                if (nextSegment != null)
                {
                    return nextSegment;
                }

                // take the lock to add a new segment
                // we can make this optimistically lock free, but it is a rare code path
                // and we do not want stampeding enqueuers allocating a lot of new segments when only one will win.
                lock (_addSegmentLock)
                {
                    nextSegment = currentSegment._nextSegment;
                    if (nextSegment == null)
                    {
                        // We determine the new segment's length based on the old length.
                        // In general, we double the size of the segment, to make it less likely
                        // that we'll need to grow again.
                        int nextSize = Math.Min(currentSegment._slots.Length * 2, MaxSegmentLength);
                        nextSegment = new QueueSegment(nextSize);

                        // Hook up the new enqueue segment.
                        // Release _nextSegment so that retiring thieves acquiring it observe the frozen state,
                        // and release _enqSegment so that lock-free enqueuers using nextSegment observe _nextSegment.
                        Volatile.Write(ref currentSegment._nextSegment, nextSegment);
                        Volatile.Write(ref _enqSegment, nextSegment);
                    }
                }

                return nextSegment;
            }

            /// <summary>
            /// Removes the oldest element from the queue
            /// Returns null if the queue is empty or if there is a contention.
            /// missedSteal is set to true if attempt failed due to contention while the queue may be not empty.
            /// </summary>
            internal object? TrySteal(PerCoreThreadPoolWorkQueue? workQueue, int localWsqIndex, ref WorkStealingQueue? localWsQueue, ref bool missedSteal)
            {
                QueueSegment currentSegment = _deqSegment;
                object? result = currentSegment.TrySteal(workQueue, localWsqIndex, ref localWsQueue, ref missedSteal);

                // Note: we check the next segment even if we had a missed steal as that
                // helps with retiring the current segment.
                if (result == null && currentSegment._nextSegment != null)
                {
                    return TryStealSlow(workQueue, localWsqIndex, ref localWsQueue, currentSegment, ref missedSteal);
                }

                return result;
            }

            /// <summary>
            /// Tries to dequeue an item, removing frozen segments as needed.
            /// </summary>
            private object? TryStealSlow(PerCoreThreadPoolWorkQueue? workQueue, int localWsqIndex, ref WorkStealingQueue? localWsQueue, QueueSegment currentSegment, ref bool missedSteal)
            {
                object? result;
                QueueSegment? nextSegment = Volatile.Read(ref currentSegment._nextSegment);
                while (true)
                {
                    // At this point we know that this segment has been frozen for additional enqueues.
                    // But between the time that we ran TrySteal and checked for a next segment,
                    // another item could have been added.  Try to dequeue one more time
                    // to confirm that the segment is indeed empty.
                    // Acquire _nextSegment before this final check so that we observe the frozen state.
                    Debug.Assert(nextSegment != null);

                    // we must know for sure the segment is quiescent and empty before removing it
                    bool localMissedSteal = false;
                    result = currentSegment.TrySteal(workQueue, localWsqIndex, ref localWsQueue, ref localMissedSteal);
                    if (result != null)
                    {
                        return result;
                    }

                    // Getting a missing steal makes us unsure if the segment has items or not.
                    // We cannot continue. We could either spin through steals,
                    // or just declare a missing steal to the caller. We do the latter.
                    if (localMissedSteal)
                    {
                        missedSteal = localMissedSteal;
                        return null;
                    }

                    // Current segment is frozen (nothing more can be added) and empty (nothing is in it).
                    // Update _deqSegment to point to the next segment in the list, assuming no one's beat us to it.
                    if (currentSegment == _deqSegment)
                    {
                        Interlocked.CompareExchange(ref _deqSegment, nextSegment, currentSegment);
                    }

                    currentSegment = _deqSegment;

                    // Try to dequeue.  If we're successful, we're done.
                    result = currentSegment.TrySteal(workQueue, localWsqIndex, ref localWsQueue, ref missedSteal);
                    if (result != null)
                    {
                        return result;
                    }

                    // Check to see whether this segment is the last. If it is, we can consider
                    // this to be a moment-in-time when the queue is empty.
                    nextSegment = Volatile.Read(ref currentSegment._nextSegment);
                    if (nextSegment == null)
                    {
                        return null;
                    }
                }
            }

            /// <summary>
            /// Pops the newest item from the queue.
            /// Returns null if there is nothing to pop.
            /// </summary>
            internal object? TryPop() => _enqSegment.TryPop();

            internal bool CanPop => _enqSegment.CanPop;

            /// <summary>
            /// Performs a search for the given item in the queue and removes the item if found.
            /// Returns true if item was indeed removed.
            /// Returns false if item was not found or was taken by another worker.
            /// </summary>
            internal bool TryRemove(Task callback)
            {
                QueueSegment enqSegment = _enqSegment;
                if (enqSegment.TryRemove(callback))
                {
                    return true;
                }

                // Walk to the end of the segment chain, skipping enqSegment rather than stopping at it:
                // an enqueuer can follow _nextSegment into a new segment before _enqSegment is updated.
                for (QueueSegment? segment = _deqSegment; segment != null; segment = segment._nextSegment)
                {
                    if (segment != enqSegment && segment.TryRemove(callback))
                    {
                        return true;
                    }
                }

                return false;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal object? PeekLoneItem(out QueueSegment segment, out int position, out uint epoch)
            {
                segment = _deqSegment;
                return segment.PeekLoneItem(out position, out epoch);
            }

            internal LoneItemState CheckLoneItem(QueueSegment segment, int position, uint epoch, object item)
            {
                return _deqSegment == segment && segment._nextSegment is null
                    ? segment.CheckLoneItem(position, epoch, item)
                    : LoneItemState.Changed;
            }

            /// <summary>
            /// Provides a multi-producer, multi-consumer thread-safe bounded segment.  When the queue is full,
            /// enqueues fail and return false.  When the queue is empty, attempts to fetch an item fail and return null.
            /// These segments are linked together to form the unbounded queue.
            ///
            /// The main difference from the implementation in fifo queue is support for Pop so that a worker could select
            /// the most recent workitem. Among other benefits, like improving locality of workitem execution, the approach
            /// is critical to minimizing the number of workitems that exist at any given time (i.e. the max queue size),
            /// because a recently enqueued workitem is more likely to be a "leaf" workitem, vs. a workitem that might
            /// decompose itself into multiple workitems.
            ///
            /// Supporting Pop leads to additional complexity compared to fifo segments.
            /// In particular the enqueue index may move both forward and backward and therefore we cannot rely on atomic
            /// update of the enqueue index as a way of acquiring access to an Enqueue/Pop slot.
            /// Since all operation (Steal, Enqueue, Pop, etc.) we need coordination scheme that would work for all
            /// operations when the segment contains one element.
            ///
            /// We resolve these issues by observing the following rules:
            /// - In an empty segment dequeue and enqueue ends point to the same slot. This is also the initial state.
            /// - The enqueue end is never behind the dequeue end.
            /// - Slots in "Full" state form a contiguous range.
            /// - When the previous slot (p - 1) is "Full", Pop and Enqueue coordinate access to the enqueue end by atomically moving p - 1
            ///   to "Change" (Full + Change), preventing Pop from rewinding Enqueue while an item is appended.
            /// - When p - 1 is empty in the next generation and Dequeue == p (an empty segment), Enqueue never modifies p - 1; instead it
            ///   atomically moves slot p itself from "Empty" to "Change" and revalidates both ends. Because Dequeue is monotonic, Dequeue == p
            ///   guarantees no full-predecessor Enqueue at p is still active, and leaving empty p - 1 untouched avoids stale rollbacks on a
            ///   slot that becomes a target slot one wraparound later.
            /// - Steal operation must acquire access to the dequeue slot by atomically moving it to the "Dequeue" state.
            ///   Setting the slot to the next state can be done via regular write. After the Dequeue is complete and dequeue end is moved forward.
            ///
            /// - Move uses the same empty-start rule to claim the first destination slot dstStart as "Change" and revalidates Enqueue == Dequeue == dstStart.
            ///   It keeps dstStart in "Change" while filling and publishing subsequent destination slots (bounded by destination capacity), and claims
            ///   source slots one at a time via CAS from "Full" to empty in the next generation. On commit, it publishes destination Enqueue first and
            ///   then marks dstStart "Full" (or restores dstStart to "Empty" if nothing was copied).
            /// - Remove gets exclusive access to the slot that it removes by setting "Change" on it.
            /// - The enqueue and dequeue ends are updated only when corresponding slots are reserved for changing.
            /// - Contention races where a reservation fails validation are rare and handled by restoring the reserved slot's prior state and backing off.
            ///
            /// </summary>
            [DebuggerDisplay("Count = {Count}")]
            internal sealed class QueueSegment : QueueSegmentBase
            {
                /// <summary>The segment following this one in the queue, or null if this segment is the last in the queue.</summary>
                internal QueueSegment? _nextSegment;

                /// <summary>
                /// Another state of the slot in addition to Empty and Full.
                /// "Change" means that the slot is reserved for possible modifications.
                /// The state is used for mutual communication between Enqueue/Pop/Remove.
                /// NB: Enqueue reserves the slot "to the left" of the slot that is targeted by Enqueue.
                ///     This ensures that "Full" slots occupy a contiguous range (not a requirement and is not true for the fifo flavor of the queue)
                /// "Dequeue" has roughly the same purpose as "Change", but only used on the dequeuing end of the queue.
                /// This allows us to detect cases where pop has reached the dequeuing end of the segment.
                /// It is distinct from Full + Change (3), which Enqueue sets on a full prev slot.
                /// </summary>
                private const int Change = 2;
                private const int Dequeue = 4;

                /// <summary>Creates the segment.</summary>
                /// <param name="length">
                /// The maximum number of elements the segment can contain.  Must be a power of 2.
                /// </param>
                internal QueueSegment(int length) : base(length) { }

                /// <summary>
                /// Attempts to enqueue the item.
                /// If successful, the item will be stored in the queue and true will be returned.
                /// Returns false if the segment has no space.
                /// </summary>
                internal bool TryEnqueue(object item, bool isSingle = false)
                {
                    uint enqueueTimestamp = WaitTimeTracking.GetEnqueueTimestamp();

                    // Loop in a case if we need to try again.
                    // Contention is rare here, since this is "our" queue, but we may accidentally share
                    // or have interference from stealing.
                    SpinWait sw = default;
                    while (true)
                    {
                        int position = _queueEnds.Enqueue;
                        ref Slot prevSlot = ref this[position - 1];
                        int prevSequenceNumber = prevSlot.SequenceNumber;

                        if (prevSequenceNumber == position)
                        {
                            // prevSlot (position - 1) is Full in the current generation.
                            // Lock prevSlot so no one can steal past it, pop it, or enqueue into the same position.
                            if (Interlocked.CompareExchange(ref prevSlot.SequenceNumber, position + Change, position) == position)
                            {
                                // Confirm that enqueue did not change while we were locking the slot.
                                // Read with acquire semantics so the target slot is not probed ahead of tail validation.
                                if (Volatile.Read(ref _queueEnds.Enqueue) == position)
                                {
                                    ref Slot slot = ref this[position];
                                    int sequenceNumber = slot.SequenceNumber;
                                    if (sequenceNumber == position)
                                    {
                                        // No empty-start producer or move can touch slot while Dequeue < position, and prevSlot is locked.
                                        // Mark slot as Changing before advancing Enqueue so the next Enqueue cannot lock it as prevSlot yet.
                                        slot.SequenceNumber = position + Change;

                                        // Update Enqueue before marking the slot as Full; the CAS above orders this store
                                        // after the claim and the Full release below publishes it (readers seeing Enqueue early spin).
                                        _queueEnds.Enqueue = position + 1;
                                        _queueEnds.EnqueueEpoch++;
                                        _queueEnds.TailSinglePos = ~position;

                                        // Fill the slot (must be done before the slot is marked as Full, ordering with above writes is unimportant)
                                        slot.Item = item;
                                        slot.EnqueueTimestamp = enqueueTimestamp;

                                        // Mark the slot as Full in the current generation.
                                        // the slot can be used immediately by other threads.
                                        Volatile.Write(ref slot.SequenceNumber, position + Full);

                                        // Unlock the prev slot
                                        // (must be after marking current as Full, can't allow both current and prev slots be Empty while write is in progress).
                                        Volatile.Write(ref prevSlot.SequenceNumber, position);
                                        return true;
                                    }

                                    // Not empty. Did we catch with the prev generation, meaning the segment is full?
                                    if (position - sequenceNumber > 0)
                                    {
                                        // Set Enqueue to throw off anyone else trying to enqueue or pop, unless we have already done that.
                                        // Release _frozenForEnqueues so readers observing it also observe FreezeOffset in Enqueue.
                                        _queueEnds.Enqueue = position + FreezeOffset;
                                        Volatile.Write(ref _frozenForEnqueues, true);
                                    }
                                    else
                                    {
                                        // A rare race. A slot is being popped, Enqueue has moved back already, but the slot is still not empty.
                                    }
                                }

                                // Enqueue changed, the segment became full, or the target slot is still finishing a pop.
                                // Nobody else can modify prevSlot while we hold Full + Change, so a release write restores it.
                                Volatile.Write(ref prevSlot.SequenceNumber, position);
                            }
                        }
                        else if (prevSequenceNumber == position + _slotsMask && _queueEnds.Dequeue == position)
                        {
                            // Empty-start: prevSlot is empty in the next generation and Dequeue has reached position,
                            // so no full-predecessor producer for position can still exist. Never reserve an empty prevSlot
                            // (which one generation later becomes a target slot); claim the target slot itself instead.
                            ref Slot slot = ref this[position];
                            if (slot.SequenceNumber == position &&
                                Interlocked.CompareExchange(ref slot.SequenceNumber, position + Change, position) == position)
                            {
                                if (_queueEnds.Enqueue == position && _queueEnds.Dequeue == position)
                                {
                                    // Ordered after the CAS above and published by the Full release below.
                                    _queueEnds.Enqueue = position + 1;
                                    _queueEnds.EnqueueEpoch++;
                                    _queueEnds.TailSinglePos = isSingle ? position : ~position;

                                    slot.Item = item;
                                    slot.EnqueueTimestamp = enqueueTimestamp;

                                    Volatile.Write(ref slot.SequenceNumber, position + Full);
                                    return true;
                                }

                                Volatile.Write(ref slot.SequenceNumber, position);
                            }
                        }

                        if (Volatile.Read(ref _frozenForEnqueues))
                        {
                            return false;
                        }

                        // Contention, we should try again after a delay
                        sw.SpinOnce(sleep1Threshold: -1);
                    }
                }

                internal bool CanPop
                {
                    get
                    {
                        int position = _queueEnds.Enqueue - 1;
                        ref Slot slot = ref this[position];

                        // Read the sequence number for the slot.
                        int sequenceNumber = slot.SequenceNumber;

                        // Check if the slot is considered Full in the current generation (other likely state - Empty).
                        return (sequenceNumber == position + Full);
                    }
                }

                // Returns the most recently added item, if there is one and we can pop it.
                // Returns null if we should start stealing instead.
                internal object? TryPop()
                {
                    // Retry in cases like contention or finding a removed item.
                    // Contention is rare here, since this is "our" queue, but we may accidentally share
                    // or have interference from stealing.
                    SpinWait sw = default;
                    while (true)
                    {
                        int position = _queueEnds.Enqueue - 1;
                        ref Slot slot = ref this[position];

                        // Read the sequence number for the slot.
                        int sequenceNumber = slot.SequenceNumber;

                        // Check if the slot is considered Full in the current generation
                        int diff = sequenceNumber - position;
                        if (diff == Full)
                        {
                            // lock the slot.
                            diff = Interlocked.CompareExchange(ref slot.SequenceNumber, position + Change, sequenceNumber) - position;
                            if (diff == Full)
                            {
                                // Confirm that enqueue did not change while we were locking the slot.
                                if (_queueEnds.Enqueue == sequenceNumber)
                                {
                                    // Update Enqueue before marking slot empty.
                                    // if enqueue update happens later than that, someone may enqueue into a wrong slot.
                                    // The order of updating Enqueue vs. taking the item is irrelevant.
                                    // We update the Enqueue first - with everything equal, there is a tiny chance there
                                    // is a concurrent Pop and it may be able to succeed as soon as Enqueue is updated.
                                    _queueEnds.Enqueue = position;

                                    var item = slot.Item;
                                    uint enqueueTimestamp = slot.EnqueueTimestamp;
                                    slot.Item = null;

                                    // make the slot appear empty in the current generation, this unlocks the slot
                                    Volatile.Write(ref slot.SequenceNumber, position);
                                    if (item == null)
                                    {
                                        // item was Removed
                                        // this is not a lost race though, so continue.
                                        continue;
                                    }

                                    WaitTimeTracking.RecordLocal(enqueueTimestamp);
                                    return item;
                                }

                                // enqueue changed, we locked a wrong slot
                                // Unlock the slot through CAS in case slot was Moved, in such case the new state should win.
                                Interlocked.CompareExchange(ref slot.SequenceNumber, sequenceNumber, position + Change);
                            }
                        }

                        // If the slot is empty (in the next generation) or in Dequeue state,
                        // then we have reached the dequeuing end of the segment.
                        // Note: "Move" may not take all the elements that it wanted, so segment is not definitely empty,
                        //       but it is still a good enough indication that we should start stealing.
                        if (diff >= 1 + _slotsMask || diff == Dequeue || Volatile.Read(ref _frozenForEnqueues) ||
                            (diff == Change && _queueEnds.Dequeue == position))
                        {
                            return null;
                        }

                        // Contention, we should try again after a delay
                        sw.SpinOnce(sleep1Threshold: -1);
                    }
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal object? PeekLoneItem(out int position, out uint epoch)
                {
                    position = Volatile.Read(ref _queueEnds.Dequeue);
                    if (_queueEnds.TailSinglePos == position &&
                        Volatile.Read(ref this[position].SequenceNumber) == position + Full &&
                        Volatile.Read(ref _queueEnds.Enqueue) == position + 1)
                    {
                        epoch = Volatile.Read(ref _queueEnds.EnqueueEpoch);
                        object? item = this[position].Item;
                        if (item is not null && Volatile.Read(ref _queueEnds.Dequeue) == position)
                        {
                            return item;
                        }
                    }

                    epoch = 0;
                    return null;
                }

                internal LoneItemState CheckLoneItem(int position, uint epoch, object item)
                {
                    if (Volatile.Read(ref _frozenForEnqueues))
                    {
                        return LoneItemState.Changed;
                    }

                    if (Volatile.Read(ref _queueEnds.Dequeue) != position)
                    {
                        return LoneItemState.Stolen;
                    }

                    if (Volatile.Read(ref _queueEnds.EnqueueEpoch) != epoch)
                    {
                        int curEnq = Volatile.Read(ref _queueEnds.Enqueue);
                        if (curEnq - position <= 1)
                        {
                            return LoneItemState.TakenByOwner;
                        }

                        return ReferenceEquals(this[position].Item, item)
                            ? LoneItemState.Changed
                            : LoneItemState.OwnerReplaced;
                    }

                    ref Slot slot = ref this[position];
                    int diff = Volatile.Read(ref slot.SequenceNumber) - position;
                    if (diff == Full)
                    {
                        if (Volatile.Read(ref _queueEnds.Enqueue) != position + 1)
                        {
                            return LoneItemState.Changed;
                        }

                        if (slot.Item == item)
                        {
                            return LoneItemState.Unchanged;
                        }

                        return Volatile.Read(ref _queueEnds.Dequeue) == position ? LoneItemState.TakenByOwner : LoneItemState.Stolen;
                    }

                    if (diff == Empty)
                    {
                        return LoneItemState.TakenByOwner;
                    }

                    return diff == 1 + _slotsMask ? LoneItemState.Stolen : LoneItemState.Busy;
                }

                /// <summary>
                /// Tries to dequeue an element from the queue.
                /// "missedSteal" is set to true when we find the segment in a state where we cannot take an element and
                /// cannot claim the segment is empty.
                /// That generally happens when another thread did or is doing modifications and we do not see all the changes.
                /// We could spin here until we see a consistent state, but it makes more sense to service other queues.
                /// </summary>
                internal object? TrySteal(PerCoreThreadPoolWorkQueue? workQueue, int localWsqIndex, ref WorkStealingQueue? localWsQueue, ref bool missedSteal)
                {
                    while (true)
                    {
                        int position = _queueEnds.Dequeue;

                        // Empty active segments have equal ends; signed ordering is invalid across rollover.
                        if (missedSteal && position == _queueEnds.Enqueue)
                        {
                            return null;
                        }

                        // The emptiness criteria for steal is finding dequeue end pointing to a
                        // slot that is empty in current generation (thus all subsequent slots are empty), and
                        // prev is empty in the new generation. We need to check the prev slot before checking the current.
                        // NB: while slots that are prev to dequeue end cannot become Full,they can be locked if
                        //     the current slot is being filled up. In such case we cannot consider the current slot as empty.
                        // NB: equal ends do not show that the segment is empty. Enqueue may have been read before an enqueue
                        //     advanced it, and the prev slot after that enqueue unlocked it. Since the prev slot is read with
                        //     acquire semantics, the current slot read after it shows the item of such an enqueue.
                        if (!missedSteal)
                        {
                            missedSteal = Volatile.Read(ref this[position - 1].SequenceNumber) != (position + _slotsMask);
                        }

                        // Read the sequence number for the slot.
                        ref Slot slot = ref this[position];
                        int sequenceNumber = slot.SequenceNumber;

                        // Check if the slot is considered Full in the current generation.
                        int diff = sequenceNumber - position;
                        if (diff == Full)
                        {
                            // Reserve the slot for dequeuing.
                            diff = Interlocked.CompareExchange(ref slot.SequenceNumber, position + Dequeue, sequenceNumber) - position;
                            if (diff == Full)
                            {
                                // dequeue moves only forward. we cannot be ahead.
                                Debug.Assert(position == _queueEnds.Dequeue);

                                object? item;
                                uint enqueueTimestamp;
                                bool copiedAny = false;

                                // if we have a local queue (it is likely that we have it and that it is empty),
                                // and if the queue we are stealing from is "rich", try stealing half its items.
                                var enqPos = _queueEnds.Enqueue;
                                WorkStealingQueue? dstQueue = null;
                                if (enqPos - position >= MoveThreshold)
                                {
                                    dstQueue = localWsQueue ?? workQueue?.EnsureWorkStealingQueue(localWsqIndex);
                                    localWsQueue = dstQueue;
                                }

                                if (dstQueue is null ||
                                    // "this" is a sentinel for a failed Move attempt
                                    (item = TryMoveTo(dstQueue._enqSegment, position, enqPos, out enqueueTimestamp, out copiedAny)) == this)
                                {
                                    // Move did not work out, so just take the item that we have reserved.
                                    _queueEnds.Dequeue = position + 1;
                                    item = slot.Item;
                                    enqueueTimestamp = slot.EnqueueTimestamp;
                                    slot.Item = null;
                                }

                                // Unlock the slot for enqueuing by making it empty in the next generation.
                                // Done before EnsureWorkerRequested so a wrapping producer on this segment does not see
                                // the old reservation and freeze the segment while worker notification runs.
                                Volatile.Write(ref slot.SequenceNumber, position + 1 + _slotsMask);

                                if (copiedAny)
                                {
                                    Debug.Assert(dstQueue is not null);
                                    workQueue?.MarkWsqActive(dstQueue);
                                    // The moved items are now in a queue that a worker may have already scanned and found empty,
                                    // and no thread request was made for them. Make sure some worker will check the queues again.
                                    // No extra full fence is needed: firstDstSlot was claimed via CAS, so a concurrent scan of
                                    // the destination sees at least Change (which sets missedSteal) or Full.
                                    ThreadPool.EnsureWorkerRequested();
                                }

                                if (item == null)
                                {
                                    // the item was removed, so we have nothing to return. This is not a lost race though, so must try again.
                                    continue;
                                }

                                WaitTimeTracking.RecordLocal(enqueueTimestamp);
                                return item;
                            }
                        }

                        if (diff != Empty)
                        {
                            if (_queueEnds.Dequeue != position)
                            {
                                continue;
                            }

                            if (diff == Dequeue)
                            {
                                int count = Volatile.Read(ref _queueEnds.Enqueue) - position;
                                if (count >= FreezeOffset)
                                {
                                    count -= FreezeOffset;
                                }

                                if (count >= 2)
                                {
                                    for (int s = 0; s < 4; s++)
                                    {
                                        Thread.SpinWait(1);
                                        if (Volatile.Read(ref _queueEnds.Dequeue) != position)
                                        {
                                            goto NextAttempt;
                                        }
                                    }
                                }
                            }

                            missedSteal = true;
                        }

                        return null;

                    NextAttempt:
                        ;
                    }
                }

                /// <summary>
                /// Moves up to half of the items, starting at <paramref name="deqPosition"/>, to the <paramref name="other"/> segment,
                /// except for the last one, which is returned along with its <paramref name="enqueueTimestamp"/>.
                /// Returns "this" if the move did not happen.
                /// </summary>
                internal object? TryMoveTo(QueueSegment other, int deqPosition, int enqPosition, out uint enqueueTimestamp, out bool copiedAny)
                {
                    enqueueTimestamp = 0;
                    copiedAny = false;

                    // Mask the count in case the segment is frozen and enqueue is inflated.
                    // Recheck after masking. The outer check does not mask for simplicity.
                    int count = (enqPosition - deqPosition) & _slotsMask;
                    if (count < MoveThreshold || other == this)
                    {
                        return this;
                    }

                    // Reserve the first empty slot of the destination using the same empty-start rule as TryEnqueue:
                    // prevSlot must be empty in the next generation and Dequeue must have reached dstStart before the CAS.
                    int dstStart = other._queueEnds.Enqueue;
                    if (other[dstStart - 1].SequenceNumber != dstStart + other._slotsMask ||
                        other._queueEnds.Dequeue != dstStart)
                    {
                        return this;
                    }

                    ref Slot firstDstSlot = ref other[dstStart];
                    if (firstDstSlot.SequenceNumber != dstStart ||
                        Interlocked.CompareExchange(ref firstDstSlot.SequenceNumber, dstStart + Change, dstStart) != dstStart)
                    {
                        return this;
                    }

                    // The CAS above orders both cursor reads after the reservation, and the first source-slot CAS in the loop
                    // orders subsequent destination-slot probes after this check.
                    if (other._queueEnds.Enqueue != dstStart ||
                        other._queueEnds.Dequeue != dstStart)
                    {
                        Volatile.Write(ref firstDstSlot.SequenceNumber, dstStart);
                        return this;
                    }

                    int src = deqPosition;
                    int dst = dstStart;
                    int sourceCapacity = _slotsMask + 1;
                    int maxCopies = Math.Min(count / 2 - 1, other._slotsMask + 1);
                    ref Slot current = ref this[src]; // Already claimed by TrySteal.

                    // Keep one claimed item in hand to return. Copy it only after successfully claiming its successor.
                    // Bound by other's capacity so the batch never wraps back onto firstDstSlot.
                    for (int remaining = maxCopies; remaining > 0; remaining--)
                    {
                        ref Slot to = ref other[dst];
                        int nextPos = src + 1;
                        ref Slot next = ref this[nextPos];
                        int full = nextPos + Full;

                        // firstDstSlot (dst == dstStart) is already held in Change; later slots must be Empty, which requires
                        // no CAS because holding firstDstSlot in Change keeps other's Dequeue and Enqueue pinned at dstStart.
                        // The successor is claimed with a CAS from Full so concurrent Pop/Enqueue/Remove reservations win.
                        // Marking the successor empty in the next generation before its item is copied is fine: the slot can
                        // only be reused by an enqueue that wraps around past the dequeue slot, which TrySteal keeps reserved
                        // until the move is complete.
                        if ((dst != dstStart && to.SequenceNumber != dst) ||
                            Interlocked.CompareExchange(ref next.SequenceNumber, nextPos + sourceCapacity, full) != full)
                        {
                            break;
                        }

                        to.Item = current.Item;
                        // moved items keep their enqueue time
                        to.EnqueueTimestamp = current.EnqueueTimestamp;
                        if (dst != dstStart)
                        {
                            // Keep firstDstSlot in Change until commit; interior slots can be marked Full now because
                            // neither thieves nor poppers can reach them until Enqueue and firstDstSlot are published.
                            Volatile.Write(ref to.SequenceNumber, dst + Full);
                        }
                        current.Item = null;

                        current = ref next;
                        src = nextPos;
                        dst++;
                    }

                    // If nothing was copied, this is just the original source-head item.
                    object? result = current.Item;
                    enqueueTimestamp = current.EnqueueTimestamp;
                    current.Item = null;

                    // As in TrySteal, the dequeue end can be advanced with a plain write: none of the slots below it can be reused
                    // until TrySteal unlocks the dequeue slot, after the last item has been taken.
                    _queueEnds.Dequeue = src + 1;

                    if (dst != dstStart)
                    {
                        // Publish the destination tail first, then release firstDstSlot as Full.
                        // Never write other._queueEnds.Enqueue after publishing firstDstSlot, as Pop or Enqueue may immediately change it.
                        other._queueEnds.EnqueueEpoch++;
                        other._queueEnds.TailSinglePos = ~dstStart;
                        Volatile.Write(ref other._queueEnds.Enqueue, dst);
                        Volatile.Write(ref firstDstSlot.SequenceNumber, dstStart + Full);
                        copiedAny = true;
                    }
                    else
                    {
                        Volatile.Write(ref firstDstSlot.SequenceNumber, dstStart);
                    }

                    return result;
                }

                /// <summary>
                /// Searches for the given callback and removes it.
                /// Returns "true" if actually removed the item.
                /// </summary>
                internal bool TryRemove(Task callback)
                {
                    // A frozen segment has its Enqueue inflated by FreezeOffset. Scan from the actual end, so that positions
                    // match the sequence numbers of the slots. Dequeue is read after Enqueue, so it cannot make an unfrozen
                    // segment appear frozen.
                    int enqueue = Volatile.Read(ref _queueEnds.Enqueue);
                    if (enqueue - _queueEnds.Dequeue >= FreezeOffset)
                    {
                        enqueue -= FreezeOffset;
                    }

                    for (int position = enqueue - 1; ; position--)
                    {
                        ref Slot slot = ref this[position];
                        if (slot.Item == callback)
                        {
                            if (Interlocked.CompareExchange(ref slot.SequenceNumber, position + Change, position + Full) == position + Full)
                            {
                                // Successfully locked the slot. Check if the item is still there.
                                if (slot.Item == callback)
                                {
                                    slot.Item = null;
                                    // Unlock the slot; must happen after setting Item to null.
                                    Volatile.Write(ref slot.SequenceNumber, position + Full);
                                    return true;
                                }

                                Volatile.Write(ref slot.SequenceNumber, position + Full);
                            }

                            // lost the item to someone else, will not see it again
                            break;
                        }
                        else if (slot.SequenceNumber - position > Dequeue)
                        {
                            // reached the next gen
                            break;
                        }
                    }
                    return false;
                }
            }
        }

        private bool _loggingEnabled;

        // Same PRNG as t_rndState.
        // Used as a fallback when a stealing queue is not available.
        private uint _rndState;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal uint NextRnd()
        {
            return (_rndState = _rndState * 1664525u + 1013904223u) >> 16;
        }

        // SOS's ThreadPool command depends on the following names (these are dummies though)
        internal readonly WorkQueueUnused workItems = new WorkQueueUnused();
        internal readonly WorkQueueUnused highPriorityWorkItems = new WorkQueueUnused();
        internal readonly WorkQueueUnused[] _assignableWorkItemQueues = new WorkQueueUnused[1];

        // actual queues
        internal readonly WorkStealingQueue[] _WorkStealingQueues;
        internal readonly FifoWorkQueue[] _FifoQueues;
        private readonly int _fifoShift;
        private bool _hasAnyWsQueue;
        private bool _hasAnyWorkerFifo;
        private PaddedActiveMasks _activeMasks;

        [StructLayout(LayoutKind.Explicit, Size = Internal.PaddingHelpers.CACHE_LINE_SIZE * 4)]
        private struct PaddedActiveMasks
        {
            [FieldOffset(Internal.PaddingHelpers.CACHE_LINE_SIZE * 1)]
            public ulong Fifo;
            [FieldOffset(Internal.PaddingHelpers.CACHE_LINE_SIZE * 2)]
            public ulong Ws;
        }

        internal sealed class WorkerThreadLocals
        {
            public readonly Thread currentThread;
            public readonly ThreadInt64PersistentCounter.ThreadLocalNode completionCountNode;
            public uint localQueueIdx;
            public uint rndState;
            public int turnCpuId = -1;
            public uint enqueuesInTurn;
            public uint inLoopCount;
            public bool isDispatching;
            public int wsqLoneCredit;
            public int wsqLoneProbeCount;
            public int fifoLoneCredit;
            public int fifoLoneProbeCount;
            public DeferredLoneItem[]? deferredLoneItems;

            public WorkerThreadLocals()
            {
                currentThread = Thread.CurrentThread;
                completionCountNode = ThreadPool.GetOrCreateThreadLocalCompletionCountNode();
                uint tid = (uint)currentThread.ManagedThreadId;
                rndState = tid != 0 ? tid : 1;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public uint NextRnd() => (rndState = rndState * 1664525u + 1013904223u) >> 16;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool ShouldDeferWsq()
            {
                if (wsqLoneCredit > 0)
                {
                    return true;
                }

                if (++wsqLoneProbeCount < LoneItemProbePeriod)
                {
                    return false;
                }

                wsqLoneProbeCount = 0;
                return true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool ShouldDeferFifo()
            {
                if (fifoLoneCredit > 0)
                {
                    return true;
                }

                if (++fifoLoneProbeCount < LoneItemProbePeriod)
                {
                    return false;
                }

                fifoLoneProbeCount = 0;
                return true;
            }
        }

        [ThreadStatic]
        private static WorkerThreadLocals? t_workerLocals;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WorkerThreadLocals CreateWorkerThreadLocals() => t_workerLocals = new WorkerThreadLocals();

        // The purpose of this index is that if a currently executing task decomposes into
        // subtasks, they go into the original local queue.
        // We save the index with +1 offset so that 0 means "uninitialized", which
        // for most purposes is the same as "not a threadpool thread".
        [ThreadStatic]
        private static uint t_localQueueIdx;

        // Random number generator used to select stealing/dequeuing victims.
        // We use classic LCG PRNG here. (https://en.wikipedia.org/wiki/Linear_congruential_generator)
        // LCG with 32bit state is a good 16bit PRNG, as long as the upper bits are used.
        // LCG is very fast and 16bit is more than enough for our use. (bounded by the core count).
        // The state is per thread, so that updating it does not cause cache traffic between cores.
        [ThreadStatic]
        private static uint t_rndState;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint NextThreadRnd()
        {
            uint rndState = t_rndState;
            if (rndState == 0)
            {
                // Seed threads differently, so that they do not all traverse the queues in the same order.
                rndState = (uint)Environment.CurrentManagedThreadId;
            }

            t_rndState = rndState = rndState * 1664525u + 1013904223u;
            return rndState >> 16;
        }

        // Whether DequeueAll scans fifo queues starting from the queue the current thread would enqueue into,
        // or from a random queue (the default).
        private static readonly bool s_fifoScanFromCurrentQueue = AppContextConfigHelper.GetBooleanConfig(
            "System.Threading.ThreadPool.FifoScanFromCurrentQueue",
            "DOTNET_ThreadPool_FifoScanFromCurrentQueue",
            defaultValue: false);

        private const int SmallFifoThreshold = 4;
        private const int MaxDeferredLoneItems = 8;
        private const int LoneItemGraceSpins = 16;
        private const int MaxLoneItemCredit = 8;
        private const int LoneItemProbePeriod = 32;
        private const uint DispatchEntryClearMask = 255;
        private const uint EntryWsClearSampleMask = 7;
        private const uint InLoopWsClearSampleMask = 63;
        private const uint EntryFifoClearSampleMask = 3;
        private const uint InLoopFifoClearSampleMask = 15;

        internal enum LoneItemState
        {
            Unchanged,
            TakenByOwner,
            OwnerReplaced,
            Stolen,
            Busy,
            Changed,
        }

        internal struct DeferredLoneItem
        {
            internal WorkQueueBase Queue;
            internal WorkQueueBase.QueueSegmentBase Segment;
            internal object Item;
            internal int Position;
            internal uint Epoch;
        }

        public PerCoreThreadPoolWorkQueue()
        {
            int processorCount = Environment.ProcessorCount;
            _WorkStealingQueues = new WorkStealingQueue[BitOperations.RoundUpToPowerOf2((uint)processorCount)];

            // The number of cores that share one fifo queue. Fewer fifo queues mean less to scan when looking for work,
            // but more contention between enqueuers.
            int fifoQueuesPerCores = AppContextConfigHelper.GetInt32Config(
                "System.Threading.ThreadPool.FifoQueuesPerCores",
                "DOTNET_ThreadPool_FifoQueuesPerCores",
                defaultValue: 8,
                allowNegative: false);
            fifoQueuesPerCores = Math.Clamp(fifoQueuesPerCores, 1, processorCount);
            int fifoQueueCount = (processorCount + fifoQueuesPerCores - 1) / fifoQueuesPerCores;
            int fifoPow2 = (int)BitOperations.RoundUpToPowerOf2((uint)fifoQueueCount);
            _fifoShift = int.Log2(_WorkStealingQueues.Length) - int.Log2(fifoPow2);
            _FifoQueues = new FifoWorkQueue[fifoPow2];
            for (int i = 0; i < fifoPow2; i++)
            {
                _FifoQueues[i] = new FifoWorkQueue(i);
            }

            RefreshLoggingEnabled();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RefreshLoggingEnabled()
        {
            if (!FrameworkEventSource.Log.IsEnabled())
            {
                if (_loggingEnabled)
                {
                    _loggingEnabled = false;
                }
                return;
            }

            RefreshLoggingEnabledFull();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void RefreshLoggingEnabledFull()
        {
            _loggingEnabled = FrameworkEventSource.Log.IsEnabled(EventLevel.Verbose, FrameworkEventSource.Keywords.ThreadPool | FrameworkEventSource.Keywords.ThreadTransfer);
        }

        /// <summary>
        /// Returns a work stealing queue softly associated with the current thread.
        /// </summary>
        internal WorkStealingQueue? GetPreferredWorkStealingQueue()
        {
            var queues = _WorkStealingQueues;
            return _WorkStealingQueues[GetPreferredIndexForQueues(queues)];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal WorkStealingQueue GetOrAddWorkStealingQueue()
        {
            var queues = _WorkStealingQueues;
            var index = GetPreferredIndexForQueues(queues);
            var result = queues[index] ?? EnsureWorkStealingQueue(index);
            if (queues.Length > 1)
            {
                MarkWsqActive(result);
            }

            return result;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private WorkStealingQueue EnsureWorkStealingQueue(int index)
        {
            var newQueue = new WorkStealingQueue(index);
            Interlocked.CompareExchange(ref _WorkStealingQueues[index], newQueue, null!);
            WorkStealingQueue queue = _WorkStealingQueues[index];
            Volatile.Write(ref _hasAnyWsQueue, true);
            if (_WorkStealingQueues.Length > 1)
            {
                MarkWsqActive(queue);
            }

            return queue;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal FifoWorkQueue GetOrAddFifoQueue()
        {
            FifoWorkQueue[] queues = _FifoQueues;
            if (queues.Length == 1)
            {
                return queues[0];
            }

            return queues[(GetCurrentProcessorId() & (_WorkStealingQueues.Length - 1)) >> _fifoShift];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int GetCurrentProcessorId()
        {
            int id = Threading.Thread.GetCurrentProcessorNumber();
            // on windows GetCurrentProcessorNumber always works
#if !TARGET_WINDOWS
            if (id < 0)
                id = Environment.CurrentManagedThreadId;
#endif
            return id;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int GetPreferredIndexForQueues(System.Array queues)
        {
            if (queues.Length == 1)
            {
                return 0;
            }

            return GetCurrentProcessorId() & (queues.Length - 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkFifoActive(FifoWorkQueue ffQueue)
        {
#if !TARGET_X86 && !TARGET_AMD64
            Interlocked.MemoryBarrier();
#endif
            ulong bit = 1UL << ((int)ffQueue._queueIndex & 63);
            if ((Volatile.Read(ref _activeMasks.Fifo) & bit) == 0)
            {
                Interlocked.Or(ref _activeMasks.Fifo, bit);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkWsqActive(WorkStealingQueue wsQueue)
        {
#if !TARGET_X86 && !TARGET_AMD64
            Interlocked.MemoryBarrier();
#endif
            ulong bit = 1UL << ((int)wsQueue._queueIndex & 63);
            if ((Volatile.Read(ref _activeMasks.Ws) & bit) == 0)
            {
                Interlocked.Or(ref _activeMasks.Ws, bit);
            }
        }

        public void Enqueue(object callback, bool forceGlobal)
        {
            Debug.Assert((callback is IThreadPoolWorkItem) ^ (callback is Task));

            if (_loggingEnabled && FrameworkEventSource.Log.IsEnabled())
                FrameworkEventSource.Log.ThreadPoolEnqueueWorkObject(callback);

            WorkerThreadLocals? locals = t_workerLocals;
            if (locals is not null && locals.isDispatching)
            {
                bool isSingle = ++locals.enqueuesInTurn == 1;
                if (forceGlobal)
                {
                    if (!_hasAnyWorkerFifo)
                    {
                        Volatile.Write(ref _hasAnyWorkerFifo, true);
                    }

                    FifoWorkQueue[] ffQueues = _FifoQueues;
                    if (ffQueues.Length == 1)
                    {
                        ffQueues[0].Enqueue(callback, isSingle);
                    }
                    else
                    {
                        int cpuId = locals.turnCpuId;
                        if (cpuId < 0)
                        {
                            cpuId = ProcessorIdCache.GetCurrentProcessorId();
                        }

                        FifoWorkQueue ffQueue = ffQueues[(cpuId & (_WorkStealingQueues.Length - 1)) >> _fifoShift];
                        ffQueue.Enqueue(callback, isSingle);
                        if (ffQueues.Length > SmallFifoThreshold)
                        {
                            MarkFifoActive(ffQueue);
                        }
                    }
                }
                else
                {
                    WorkStealingQueue[] wsQueues = _WorkStealingQueues;
                    int idx;
                    if (wsQueues.Length == 1)
                    {
                        idx = 0;
                    }
                    else
                    {
#if TARGET_WINDOWS
                        int cpuId = GetCurrentProcessorId();
                        locals.turnCpuId = cpuId;
#else
                        int cpuId = locals.turnCpuId;
                        if (cpuId < 0)
                        {
                            locals.turnCpuId = cpuId = GetCurrentProcessorId();
                        }
#endif
                        idx = cpuId & (wsQueues.Length - 1);
                    }

                    WorkStealingQueue localQueue = wsQueues[idx] ?? EnsureWorkStealingQueue(idx);
                    locals.localQueueIdx = localQueue._queueIndex + 1;
                    localQueue.Enqueue(callback, isSingle);
                    if (wsQueues.Length > 1)
                    {
                        MarkWsqActive(localQueue);
                    }
                }
            }
            else
            {
                FifoWorkQueue[] ffQueues = _FifoQueues;
                if (ffQueues.Length == 1)
                {
                    ffQueues[0].Enqueue(callback);
                }
                else
                {
                    int cpuId = ProcessorIdCache.GetCurrentProcessorId();
                    FifoWorkQueue ffQueue = ffQueues[(cpuId & (_WorkStealingQueues.Length - 1)) >> _fifoShift];
                    ffQueue.Enqueue(callback);
                    if (ffQueues.Length > SmallFifoThreshold)
                    {
                        MarkFifoActive(ffQueue);
                    }
                }

                ThreadPool.NotifyExternalWorkItemQueued();
            }

            ThreadPool.EnsureWorkerRequested();
        }

        public void EnqueueAtHighPriority(object workItem)
        {
            // "high priority" here means - let's skip some waiting in the line, if possible.
            // We will try enqueueing into a queue with the shortest item count.
            FifoWorkQueue shortestQueue = GetOrAddFifoQueue();
            uint shortestLength = uint.MaxValue;
            uint startIndex = shortestQueue._queueIndex;

            FifoWorkQueue[] ffQueues = _FifoQueues;
            for (int i = 0; i < ffQueues.Length; i++)
            {
                FifoWorkQueue? ffQueue = ffQueues[startIndex ^ i];
                if (ffQueue != null)
                {
                    // Note: Count in nonquiescent state can be stale or even return negative values.
                    // For our purposes here getting something approximate is good enough.
                    // Typically not all queues are active at the same time and some may be empty.
                    // Since we are running on its core, the preferred queue is unlikely to be active.
                    // Thus we check the preferred queue first.
                    uint count = (uint)ffQueue._enqSegment.Count;
                    if (count == 0)
                    {
                        shortestQueue = ffQueue;
                        break;
                    }
                    else if (count < shortestLength)
                    {
                        shortestLength = count;
                        shortestQueue = ffQueue;
                    }
                }
            }

            shortestQueue.Enqueue(workItem);
            if (ffQueues.Length > SmallFifoThreshold)
            {
                MarkFifoActive(shortestQueue);
            }

            ThreadPool.NotifyExternalWorkItemQueued();
            ThreadPool.EnsureWorkerRequested();
        }

        public bool TryRemove(Task callback)
        {
            WorkerThreadLocals? locals = t_workerLocals;
            uint localQueueIdx = locals is not null && locals.localQueueIdx != 0 ? locals.localQueueIdx : t_localQueueIdx;
            if (localQueueIdx != 0)
            {
                WorkStealingQueue? localQueue = _WorkStealingQueues[localQueueIdx - 1];
                if (localQueue is not null && localQueue.TryRemove(callback))
                {
                    return true;
                }
            }

            WorkStealingQueue? preferred = GetPreferredWorkStealingQueue();
            if (preferred is not null && preferred._queueIndex + 1 != localQueueIdx && preferred.TryRemove(callback))
            {
                return true;
            }

            // We could also search through other local queues, but it seems to be an overkill.
            // If the workitem was stolen, chances of finding it unexecuted are not high.

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void RecordLocalQueue(WorkerThreadLocals? locals, WorkStealingQueue? localWsQueue)
        {
            if (localWsQueue is not null)
            {
                if (locals is not null)
                {
                    locals.localQueueIdx = localWsQueue._queueIndex + 1;
                }
                else
                {
                    t_localQueueIdx = localWsQueue._queueIndex + 1;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool HasActiveWsQueues(WorkStealingQueue[] wsQueues) =>
            wsQueues.Length == 1 ? Volatile.Read(ref _hasAnyWsQueue) : Volatile.Read(ref _activeMasks.Ws) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint GetSmallFifoNonEmptyMask(FifoWorkQueue[] ffQueues)
        {
            uint nonEmptyMask = 0;
            for (int i = 0; i < ffQueues.Length; i++)
            {
                if (ffQueues[i].MayHaveItems())
                {
                    nonEmptyMask |= 1u << i;
                }
            }

            return nonEmptyMask;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal object? Dequeue(WorkerThreadLocals? locals, bool inLoop, ref bool missedSteal)
        {
            WorkStealingQueue[] wsQueues = _WorkStealingQueues;
            if (!HasActiveWsQueues(wsQueues))
            {
                FifoWorkQueue[] ffQueues = _FifoQueues;
                if (ffQueues.Length == 1)
                {
                    object? singleItem = ffQueues[0].MayHaveItems() ? ffQueues[0].TryDequeue(ref missedSteal) : null;
                    if (singleItem is not null || !HasActiveWsQueues(wsQueues))
                    {
                        return singleItem;
                    }
                }
                else if (ffQueues.Length <= SmallFifoThreshold)
                {
                    object? smallItem = ScanSmallFifo(locals, ffQueues, ref missedSteal);
                    if (smallItem is not null || !HasActiveWsQueues(wsQueues))
                    {
                        return smallItem;
                    }
                }
                else if (ffQueues.Length <= 64)
                {
                    ulong fifoMask = Volatile.Read(ref _activeMasks.Fifo);
                    if (fifoMask == 0)
                    {
                        return HasActiveWsQueues(wsQueues)
                            ? DequeueAllCore(locals, localWsQueue: null, localWsqIdx: 0, inLoop, ref missedSteal)
                            : null;
                    }

                    if (inLoop && (fifoMask & (fifoMask - 1)) == 0)
                    {
                        FifoWorkQueue ffQueue = ffQueues[(int)ulong.TrailingZeroCount(fifoMask)];
                        if (ffQueue.MayHaveItems())
                        {
                            object? item = ffQueue.TryDequeue(ref missedSteal);
                            if (item is not null || !HasActiveWsQueues(wsQueues))
                            {
                                return item;
                            }
                        }
                    }
                }

                return DequeueAllCore(locals, localWsQueue: null, localWsqIdx: 0, inLoop, ref missedSteal);
            }

            int cpuId;
            if (wsQueues.Length == 1)
            {
                cpuId = 0;
            }
            else
            {
#if TARGET_WINDOWS
                cpuId = GetCurrentProcessorId();
                if (locals is not null)
                {
                    locals.turnCpuId = cpuId;
                }
#else
                if (inLoop && locals is not null && locals.turnCpuId >= 0)
                {
                    cpuId = locals.turnCpuId;
                }
                else
                {
                    cpuId = GetCurrentProcessorId();
                    if (locals is not null)
                    {
                        locals.turnCpuId = cpuId;
                    }
                }
#endif
            }

            int localWsqIdx = cpuId & (wsQueues.Length - 1);
            WorkStealingQueue? localWsQueue = wsQueues[localWsqIdx];
            RecordLocalQueue(locals, localWsQueue);
            if (localWsQueue is not null)
            {
                object? workItem = localWsQueue.TryPop();
                if (workItem is not null)
                {
#if !TARGET_WINDOWS
                    if (inLoop && locals is not null && wsQueues.Length > 1 && (++locals.inLoopCount & 31) == 0)
                    {
                        locals.turnCpuId = GetCurrentProcessorId();
                    }
#endif
                    return workItem;
                }
            }

#if !TARGET_WINDOWS
            if (inLoop && locals is not null && wsQueues.Length > 1)
            {
                cpuId = GetCurrentProcessorId();
                locals.turnCpuId = cpuId;
                int refreshedIdx = cpuId & (wsQueues.Length - 1);
                if (refreshedIdx != localWsqIdx)
                {
                    localWsqIdx = refreshedIdx;
                    localWsQueue = wsQueues[localWsqIdx];
                    RecordLocalQueue(locals, localWsQueue);
                    if (localWsQueue is not null)
                    {
                        object? workItem = localWsQueue.TryPop();
                        if (workItem is not null)
                        {
                            return workItem;
                        }
                    }
                }
            }
#endif

            return DequeueAllCore(locals, localWsQueue, localWsqIdx, inLoop, ref missedSteal);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint NextRnd(WorkerThreadLocals? locals) => locals is not null ? locals.NextRnd() : NextThreadRnd();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int SelectActiveBitIndex(ulong mask, uint rnd)
        {
            Debug.Assert(mask != 0);
            int count = (int)ulong.PopCount(mask);
            // rnd is a 16-bit value from NextRnd()/NextThreadRnd(); use bits 1..15 for start index
            // so bit 0 (walk direction) is independent.
            int skip = (int)(((rnd >> 1) * (uint)count) >> 15);
            int pos = 0;
            int c32 = (int)uint.PopCount((uint)mask);
            if (skip >= c32)
            {
                skip -= c32;
                mask >>= 32;
                pos += 32;
            }

            int c16 = (int)uint.PopCount((ushort)mask);
            if (skip >= c16)
            {
                skip -= c16;
                mask >>= 16;
                pos += 16;
            }

            int c8 = (int)uint.PopCount((byte)mask);
            if (skip >= c8)
            {
                skip -= c8;
                mask >>= 8;
                pos += 8;
            }

            while (skip > 0)
            {
                mask &= mask - 1;
                skip--;
            }

            return pos + (int)ulong.TrailingZeroCount(mask);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong PrepareMaskWalk(ulong mask, uint rnd, out int rot, out bool reverse)
        {
            int startBit = SelectActiveBitIndex(mask, rnd);
            reverse = (rnd & 1) != 0;
            rot = reverse ? ((startBit + 1) & 63) : startBit;
            return ulong.RotateRight(mask, rot);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int PopNextActiveBit(ref ulong rotated, int rot, bool reverse)
        {
            if (!reverse)
            {
                int idx = ((int)ulong.TrailingZeroCount(rotated) + rot) & 63;
                rotated &= rotated - 1;
                return idx;
            }

            int b = 63 - (int)ulong.LeadingZeroCount(rotated);
            rotated ^= 1UL << b;
            return (b + rot) & 63;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private object? ScanSmallFifo(WorkerThreadLocals? locals, FifoWorkQueue[] ffQueues, ref bool missedSteal)
        {
            uint nonEmptyMask = GetSmallFifoNonEmptyMask(ffQueues);
            if (nonEmptyMask == 0)
            {
                return null;
            }

            if ((nonEmptyMask & (nonEmptyMask - 1)) == 0)
            {
                return ffQueues[uint.TrailingZeroCount(nonEmptyMask)].TryDequeue(ref missedSteal);
            }

            return ScanSmallFifoMulti(locals, ffQueues, nonEmptyMask, ref missedSteal);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private object? ScanSmallFifoMulti(WorkerThreadLocals? locals, FifoWorkQueue[] ffQueues, uint nonEmptyMask, ref bool missedSteal)
        {
            if (s_fifoScanFromCurrentQueue)
            {
                int cpuId = locals is not null ? locals.turnCpuId : -1;
                if (cpuId < 0)
                {
                    cpuId = _WorkStealingQueues.Length == 1 ? 0 : GetCurrentProcessorId();
                    if (locals is not null)
                    {
                        locals.turnCpuId = cpuId;
                    }
                }

                int localFifoIdx = (cpuId & (_WorkStealingQueues.Length - 1)) >> _fifoShift;
                uint ownBit = 1u << localFifoIdx;
                if ((nonEmptyMask & ownBit) != 0)
                {
                    object? item = ffQueues[localFifoIdx].TryDequeue(ref missedSteal);
                    if (item is not null)
                    {
                        return item;
                    }

                    nonEmptyMask &= ~ownBit;
                    if ((nonEmptyMask & (nonEmptyMask - 1)) == 0)
                    {
                        return ffQueues[uint.TrailingZeroCount(nonEmptyMask)].TryDequeue(ref missedSteal);
                    }
                }
            }

            uint rnd = NextRnd(locals);
            ulong rotated = PrepareMaskWalk(nonEmptyMask, rnd, out int rot, out bool reverse);
            do
            {
                int idx = PopNextActiveBit(ref rotated, rot, reverse);
                object? item = ffQueues[idx].TryDequeue(ref missedSteal);
                if (item is not null)
                {
                    return item;
                }
            } while (rotated != 0);

            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void MaybeScavengeWsBitOnFifoHit(WorkerThreadLocals? locals)
        {
            WorkStealingQueue[] wsQueues = _WorkStealingQueues;
            if (wsQueues.Length <= 1)
            {
                return;
            }

            ulong wsMask = Volatile.Read(ref _activeMasks.Ws);
            if (wsMask == 0)
            {
                return;
            }

            uint sample = locals is not null ? ++locals.inLoopCount : NextThreadRnd();
            if ((sample & InLoopWsClearSampleMask) != 0)
            {
                return;
            }

            int rot = (int)((sample >> 6) & 63);
            int bucket = ((int)ulong.TrailingZeroCount(ulong.RotateRight(wsMask, rot)) + rot) & 63;
            Debug.Assert((wsMask & (1UL << bucket)) != 0);

            for (int idx = bucket; idx < wsQueues.Length; idx += 64)
            {
                WorkStealingQueue? wsQueue = wsQueues[idx];
                if (wsQueue is not null)
                {
                    WorkStealingQueue.QueueSegment seg = Volatile.Read(ref wsQueue._deqSegment);
                    int pos = Volatile.Read(ref seg._queueEnds.Dequeue);
                    if (Volatile.Read(ref seg._queueEnds.Enqueue) != pos || Volatile.Read(ref seg._nextSegment) is not null)
                    {
                        return;
                    }
                }
            }

            ulong bit = 1UL << bucket;
            Interlocked.And(ref _activeMasks.Ws, ~bit);
            for (int idx = bucket; idx < wsQueues.Length; idx += 64)
            {
                WorkStealingQueue? wsQueue = wsQueues[idx];
                if (wsQueue is not null)
                {
                    WorkStealingQueue.QueueSegment seg = Volatile.Read(ref wsQueue._deqSegment);
                    int pos = Volatile.Read(ref seg._queueEnds.Dequeue);
                    if (Volatile.Read(ref seg._queueEnds.Enqueue) != pos ||
                        Volatile.Read(ref seg[pos - 1].SequenceNumber) != pos + seg._slotsMask ||
                        Volatile.Read(ref seg[pos].SequenceNumber) != pos ||
                        Volatile.Read(ref seg._nextSegment) is not null)
                    {
                        Interlocked.Or(ref _activeMasks.Ws, bit);
                        return;
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private object? DequeueAllCore(WorkerThreadLocals? locals, WorkStealingQueue? localWsQueue, int localWsqIdx, bool inLoop, ref bool missedSteal)
        {
            FifoWorkQueue[] ffQueues = _FifoQueues;
            object? workItem;
            int dummyDeferred = 0;
            bool allowFifoDefer = false;
            uint rnd = 0;
            bool hasRnd = false;
            if (ffQueues.Length == 1)
            {
                if (ffQueues[0].MayHaveItems())
                {
                    workItem = ffQueues[0].TryDequeue(ref missedSteal);
                    if (workItem is not null)
                    {
                        return workItem;
                    }
                }
            }
            else if (ffQueues.Length <= SmallFifoThreshold)
            {
                workItem = ScanSmallFifo(locals, ffQueues, ref missedSteal);
                if (workItem is not null)
                {
                    if (Volatile.Read(ref _activeMasks.Ws) != 0)
                    {
                        MaybeScavengeWsBitOnFifoHit(locals);
                    }

                    return workItem;
                }
            }
            else if (ffQueues.Length <= 64)
            {
                ulong fifoMask = Volatile.Read(ref _activeMasks.Fifo);
                if (fifoMask != 0)
                {
                    bool multiFifo = (fifoMask & (fifoMask - 1)) != 0;
                    if (!multiFifo)
                    {
                        int idx = (int)ulong.TrailingZeroCount(fifoMask);
                        rnd = NextRnd(locals);
                        hasRnd = true;
                        bool tryClear = !inLoop || (rnd & InLoopFifoClearSampleMask) == 0;
                        workItem = TryDequeueFifoMaskItem(ffQueues[idx], fifoMask, tryClear, ref missedSteal);
                        if (workItem is not null)
                        {
                            if (Volatile.Read(ref _activeMasks.Ws) != 0)
                            {
                                MaybeScavengeWsBitOnFifoHit(locals);
                            }

                            return workItem;
                        }
                    }
                    else
                    {
                        rnd = NextRnd(locals);
                        hasRnd = true;
                        bool fifoTryClear = (rnd & (inLoop ? InLoopFifoClearSampleMask : EntryFifoClearSampleMask)) == 0;
                        if (s_fifoScanFromCurrentQueue)
                        {
                            int cpuId = locals is not null ? locals.turnCpuId : -1;
                            if (cpuId < 0)
                            {
                                cpuId = _WorkStealingQueues.Length == 1 ? 0 : GetCurrentProcessorId();
                                if (locals is not null)
                                {
                                    locals.turnCpuId = cpuId;
                                }
                            }

                            int localFifoIdx = (cpuId & (_WorkStealingQueues.Length - 1)) >> _fifoShift;
                            ulong ownBit = 1UL << localFifoIdx;
                            if ((fifoMask & ownBit) != 0)
                            {
                                workItem = TryDequeueFifoMaskItem(ffQueues[localFifoIdx], ownBit, fifoTryClear, ref missedSteal);
                                if (workItem is not null)
                                {
                                    if (Volatile.Read(ref _activeMasks.Ws) != 0)
                                    {
                                        MaybeScavengeWsBitOnFifoHit(locals);
                                    }

                                    return workItem;
                                }

                                fifoMask &= ~ownBit;
                            }
                        }

                        if (fifoMask != 0)
                        {
                            workItem = ScanFifoBitmask(ffQueues, fifoMask, rnd, fifoTryClear, ref missedSteal);
                            if (workItem is not null)
                            {
                                if (Volatile.Read(ref _activeMasks.Ws) != 0)
                                {
                                    MaybeScavengeWsBitOnFifoHit(locals);
                                }

                                return workItem;
                            }
                        }
                    }
                }
            }
            else
            {
                ulong fifoMask = Volatile.Read(ref _activeMasks.Fifo);
                if (fifoMask != 0)
                {
                    rnd = NextRnd(locals);
                    hasRnd = true;
                    bool multiFifo = (fifoMask & (fifoMask - 1)) != 0;
                    bool fifoTryClear = !inLoop || (rnd & (multiFifo ? InLoopFifoClearSampleMask : EntryFifoClearSampleMask)) == 0;
                    workItem = DequeueFifoLargeCore(locals, ffQueues, fifoMask, rnd, fifoTryClear, ref allowFifoDefer, ref dummyDeferred, ref missedSteal);
                    if (workItem is not null)
                    {
                        if (Volatile.Read(ref _activeMasks.Ws) != 0)
                        {
                            MaybeScavengeWsBitOnFifoHit(locals);
                        }

                        return workItem;
                    }
                }
            }

            WorkStealingQueue[] wsQueues = _WorkStealingQueues;
            if (wsQueues.Length == 1)
            {
                if (Volatile.Read(ref _hasAnyWsQueue))
                {
                    localWsQueue ??= wsQueues[0];
                    if (localWsQueue is not null)
                    {
                        workItem = localWsQueue.TrySteal(this, 0, ref localWsQueue, ref missedSteal);
                        RecordLocalQueue(locals, localWsQueue);
                        return workItem;
                    }
                }

                return null;
            }

            ulong wsMask = Volatile.Read(ref _activeMasks.Ws);
            if (wsMask != 0)
            {
                if (localWsQueue is null)
                {
                    int cpuId = locals is not null ? locals.turnCpuId : -1;
                    if (cpuId < 0)
                    {
                        cpuId = GetCurrentProcessorId();
                        if (locals is not null)
                        {
                            locals.turnCpuId = cpuId;
                        }
                    }

                    localWsqIdx = cpuId & (wsQueues.Length - 1);
                    localWsQueue = wsQueues[localWsqIdx];
                    RecordLocalQueue(locals, localWsQueue);
                }

                if (wsQueues.Length <= 64)
                {
                    if ((wsMask & (wsMask - 1)) == 0)
                    {
                        int idx = (int)ulong.TrailingZeroCount(wsMask);
                        WorkStealingQueue? wsQueue = wsQueues[idx];
                        if (wsQueue is not null)
                        {
                            if (!hasRnd)
                            {
                                rnd = NextRnd(locals);
                            }

                            bool tryClear = (rnd & (inLoop ? InLoopWsClearSampleMask : EntryWsClearSampleMask)) == 0;
                            workItem = tryClear
                                ? TryStealWsMaskItem(wsQueue, localWsqIdx, ref localWsQueue, wsMask, tryClear: true, ref missedSteal)
                                : wsQueue.TrySteal(this, localWsqIdx, ref localWsQueue, ref missedSteal);
                            RecordLocalQueue(locals, localWsQueue);
                            return workItem;
                        }

                        Interlocked.And(ref _activeMasks.Ws, ~wsMask);
                        return null;
                    }

                    if (!hasRnd)
                    {
                        rnd = NextRnd(locals);
                    }

                    bool wsTryClear = (rnd & (inLoop ? InLoopWsClearSampleMask : EntryWsClearSampleMask)) == 0;
                    ulong rotated = PrepareMaskWalk(wsMask, rnd, out int rot, out bool reverse);
                    do
                    {
                        int idx = PopNextActiveBit(ref rotated, rot, reverse);
                        WorkStealingQueue? wsQueue = wsQueues[idx];
                        if (wsQueue is not null)
                        {
                            workItem = TryStealWsMaskItem(wsQueue, localWsqIdx, ref localWsQueue, 1UL << idx, wsTryClear, ref missedSteal);
                            if (workItem is not null)
                            {
                                RecordLocalQueue(locals, localWsQueue);
                                return workItem;
                            }
                        }
                    } while (rotated != 0);
                }
                else
                {
                    if (!hasRnd)
                    {
                        rnd = NextRnd(locals);
                    }

                    bool multiWs = (wsMask & (wsMask - 1)) != 0;
                    bool wsTryClear = !inLoop
                        ? (rnd & (multiWs ? EntryWsClearSampleMask : DispatchEntryClearMask)) == 0
                        : (multiWs && (rnd & InLoopWsClearSampleMask) == 0);
                    workItem = DequeueWsLargeCore(locals, wsQueues, wsMask, localWsqIdx, rnd, wsTryClear, deferWsq: false, ref dummyDeferred, ref localWsQueue, ref missedSteal);
                    RecordLocalQueue(locals, localWsQueue);
                    return workItem;
                }
            }

            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private object? ScanFifoBitmask(FifoWorkQueue[] ffQueues, ulong fifoMask, uint start, bool tryClear, ref bool missedSteal)
        {
            if ((fifoMask & (fifoMask - 1)) == 0)
            {
                int idx = (int)ulong.TrailingZeroCount(fifoMask);
                return TryDequeueFifoMaskItem(ffQueues[idx], fifoMask, tryClear, ref missedSteal);
            }

            ulong rotated = PrepareMaskWalk(fifoMask, start, out int rot, out bool reverse);
            do
            {
                int idx = PopNextActiveBit(ref rotated, rot, reverse);
                object? workItem = TryDequeueFifoMaskItem(ffQueues[idx], 1UL << idx, tryClear, ref missedSteal);
                if (workItem is not null)
                {
                    return workItem;
                }
            } while (rotated != 0);

            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private object? TryDequeueFifoMaskItem(FifoWorkQueue ffQueue, ulong bit, bool tryClear, ref bool missedSteal)
        {
            if (!ffQueue.MayHaveItems())
            {
                return tryClear ? TryClearFifoBitAndRecheck(ffQueue, bit, ref missedSteal) : null;
            }

            if (!tryClear)
            {
                return ffQueue.TryDequeue(ref missedSteal);
            }

            bool localMissed = false;
            object? item = ffQueue.TryDequeue(ref localMissed);
            if (item is not null)
            {
                return item;
            }

            if (localMissed)
            {
                missedSteal = true;
                return null;
            }

            return TryClearFifoBitAndRecheck(ffQueue, bit, ref missedSteal);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private object? TryClearFifoBitAndRecheck(FifoWorkQueue ffQueue, ulong bit, ref bool missedSteal)
        {
            Interlocked.And(ref _activeMasks.Fifo, ~bit);
            FifoWorkQueue.QueueSegment seg = Volatile.Read(ref ffQueue._deqSegment);
            if (Volatile.Read(ref seg._queueEnds.Dequeue) == Volatile.Read(ref seg._queueEnds.Enqueue) &&
                Volatile.Read(ref seg._nextSegment) is null)
            {
                return null;
            }

            Interlocked.Or(ref _activeMasks.Fifo, bit);
            return ffQueue.TryDequeue(ref missedSteal);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private object? DequeueFifoLargeCore(WorkerThreadLocals? locals, FifoWorkQueue[] ffQueues, ulong fifoMask, uint start, bool tryClear, ref bool allowFifoDefer, ref int deferredCount, ref bool missedSteal)
        {
            ulong rotated = PrepareMaskWalk(fifoMask, start, out int rot, out bool reverse);
            do
            {
                int bucket = PopNextActiveBit(ref rotated, rot, reverse);
                bool anyBusy = false;
                for (int idx = bucket; idx < ffQueues.Length; idx += 64)
                {
                    FifoWorkQueue ffQueue = ffQueues[idx];
                    if (allowFifoDefer && locals is not null && TryDeferLoneFifo(locals, ffQueue, ref deferredCount))
                    {
                        allowFifoDefer = false;
                        anyBusy = true;
                        continue;
                    }

                    if (!tryClear)
                    {
                        object? item = ffQueue.TryDequeue(ref missedSteal);
                        if (item is not null)
                        {
                            return item;
                        }
                    }
                    else
                    {
                        bool localMissed = false;
                        object? item = ffQueue.TryDequeue(ref localMissed);
                        if (item is not null)
                        {
                            return item;
                        }

                        if (localMissed)
                        {
                            missedSteal = true;
                            anyBusy = true;
                        }
                    }
                }

                if (tryClear && !anyBusy)
                {
                    ulong bit = 1UL << bucket;
                    Interlocked.And(ref _activeMasks.Fifo, ~bit);
                    for (int idx = bucket; idx < ffQueues.Length; idx += 64)
                    {
                        FifoWorkQueue ffQueue = ffQueues[idx];
                        FifoWorkQueue.QueueSegment seg = Volatile.Read(ref ffQueue._deqSegment);
                        if (Volatile.Read(ref seg._queueEnds.Dequeue) != Volatile.Read(ref seg._queueEnds.Enqueue) ||
                            Volatile.Read(ref seg._nextSegment) is not null)
                        {
                            Interlocked.Or(ref _activeMasks.Fifo, bit);
                            object? retryItem = ffQueue.TryDequeue(ref missedSteal);
                            if (retryItem is not null)
                            {
                                return retryItem;
                            }
                        }
                    }
                }
            } while (rotated != 0);

            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private object? TryStealWsMaskItem(WorkStealingQueue wsQueue, int localWsqIdx, ref WorkStealingQueue? localWsQueue, ulong bit, bool tryClear, ref bool missedSteal)
        {
            if (!tryClear)
            {
                return wsQueue.TrySteal(this, localWsqIdx, ref localWsQueue, ref missedSteal);
            }

            bool localMissed = false;
            object? item = wsQueue.TrySteal(this, localWsqIdx, ref localWsQueue, ref localMissed);
            if (item is not null)
            {
                return item;
            }

            if (localMissed)
            {
                missedSteal = true;
                return null;
            }

            return TryClearWsBitAndRecheck(wsQueue, localWsqIdx, ref localWsQueue, bit, ref missedSteal);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private object? TryClearWsBitAndRecheck(WorkStealingQueue wsQueue, int localWsqIdx, ref WorkStealingQueue? localWsQueue, ulong bit, ref bool missedSteal)
        {
            Interlocked.And(ref _activeMasks.Ws, ~bit);
            WorkStealingQueue.QueueSegment seg = Volatile.Read(ref wsQueue._deqSegment);
            int pos = Volatile.Read(ref seg._queueEnds.Dequeue);
            if (Volatile.Read(ref seg._queueEnds.Enqueue) == pos &&
                Volatile.Read(ref seg[pos - 1].SequenceNumber) == pos + seg._slotsMask &&
                Volatile.Read(ref seg[pos].SequenceNumber) == pos &&
                Volatile.Read(ref seg._nextSegment) is null)
            {
                return null;
            }

            Interlocked.Or(ref _activeMasks.Ws, bit);
            return wsQueue.TrySteal(this, localWsqIdx, ref localWsQueue, ref missedSteal);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private object? DequeueWsLargeCore(WorkerThreadLocals? locals, WorkStealingQueue[] wsQueues, ulong wsMask, int localWsqIdx, uint start, bool tryClear, bool deferWsq, ref int deferredCount, ref WorkStealingQueue? localWsQueue, ref bool missedSteal)
        {
            ulong rotated = PrepareMaskWalk(wsMask, start, out int rot, out bool reverse);
            do
            {
                int bucket = PopNextActiveBit(ref rotated, rot, reverse);
                bool anyBusy = false;
                for (int idx = bucket; idx < wsQueues.Length; idx += 64)
                {
                    WorkStealingQueue? wsQueue = wsQueues[idx];
                    if (wsQueue is not null)
                    {
                        if (deferWsq && idx != localWsqIdx && locals is not null && TryDeferLoneWsq(locals, wsQueue, ref deferredCount))
                        {
                            anyBusy = true;
                            continue;
                        }

                        bool localMissed = false;
                        object? item = wsQueue.TrySteal(this, localWsqIdx, ref localWsQueue, ref localMissed);
                        if (item is not null)
                        {
                            return item;
                        }

                        if (localMissed)
                        {
                            missedSteal = true;
                            anyBusy = true;
                        }
                    }
                }

                if (tryClear && !anyBusy)
                {
                    ulong bit = 1UL << bucket;
                    Interlocked.And(ref _activeMasks.Ws, ~bit);
                    for (int idx = bucket; idx < wsQueues.Length; idx += 64)
                    {
                        WorkStealingQueue? wsQueue = wsQueues[idx];
                        if (wsQueue is not null)
                        {
                            WorkStealingQueue.QueueSegment seg = Volatile.Read(ref wsQueue._deqSegment);
                            int pos = Volatile.Read(ref seg._queueEnds.Dequeue);
                            if (Volatile.Read(ref seg._queueEnds.Enqueue) != pos ||
                                Volatile.Read(ref seg[pos - 1].SequenceNumber) != pos + seg._slotsMask ||
                                Volatile.Read(ref seg[pos].SequenceNumber) != pos ||
                                Volatile.Read(ref seg._nextSegment) is not null)
                            {
                                Interlocked.Or(ref _activeMasks.Ws, bit);
                                object? retryItem = wsQueue.TrySteal(this, localWsqIdx, ref localWsQueue, ref missedSteal);
                                if (retryItem is not null)
                                {
                                    return retryItem;
                                }
                            }
                        }
                    }
                }
            } while (rotated != 0);

            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private object? DequeueDeferringLoneItems(WorkerThreadLocals locals, bool deferFifo, bool deferWsq, ref bool missedSteal)
        {
            WorkStealingQueue[] wsQueues = _WorkStealingQueues;
            bool hasActiveWs = HasActiveWsQueues(wsQueues);
            int cpuId = -1;
            int localWsqIdx = 0;
            WorkStealingQueue? localWsQueue = null;
            if (hasActiveWs || s_fifoScanFromCurrentQueue)
            {
                cpuId = wsQueues.Length == 1 ? 0 : GetCurrentProcessorId();
                locals.turnCpuId = cpuId;
                localWsqIdx = cpuId & (wsQueues.Length - 1);
                if (hasActiveWs)
                {
                    localWsQueue = wsQueues[localWsqIdx];
                    if (localWsQueue is not null)
                    {
                        locals.localQueueIdx = localWsQueue._queueIndex + 1;
                        object? localItem = localWsQueue.TryPop();
                        if (localItem is not null)
                        {
                            return localItem;
                        }
                    }
                }
            }

            uint start = locals.NextRnd();
            FifoWorkQueue[] ffQueues = _FifoQueues;
            bool allowFifoDefer = deferFifo;
            int deferredCount = 0;
            object? workItem = null;

            if (ffQueues.Length == 1)
            {
                if (ffQueues[0].MayHaveItems())
                {
                    workItem = TryDequeueFifoDeferring(locals, ffQueues[0], 0, tracked: false, tryClear: false, ref allowFifoDefer, ref deferredCount, ref missedSteal);
                    if (workItem is not null)
                    {
                        goto DoneFifoScan;
                    }
                }
            }
            else if (ffQueues.Length <= SmallFifoThreshold)
            {
                ulong smallMask = GetSmallFifoNonEmptyMask(ffQueues);
                if (smallMask != 0)
                {
                    if ((smallMask & (smallMask - 1)) == 0)
                    {
                        int idx = (int)ulong.TrailingZeroCount(smallMask);
                        workItem = TryDequeueFifoDeferring(locals, ffQueues[idx], 0, tracked: false, tryClear: false, ref allowFifoDefer, ref deferredCount, ref missedSteal);
                        if (workItem is not null)
                        {
                            goto DoneFifoScan;
                        }
                    }
                    else
                    {
                        if (s_fifoScanFromCurrentQueue)
                        {
                            int localFifoIdx = (cpuId & (wsQueues.Length - 1)) >> _fifoShift;
                            ulong ownBit = 1UL << localFifoIdx;
                            if ((smallMask & ownBit) != 0)
                            {
                                workItem = TryDequeueFifoDeferring(locals, ffQueues[localFifoIdx], 0, tracked: false, tryClear: false, ref allowFifoDefer, ref deferredCount, ref missedSteal);
                                if (workItem is not null)
                                {
                                    goto DoneFifoScan;
                                }

                                smallMask &= ~ownBit;
                            }
                        }

                        if (smallMask != 0)
                        {
                            workItem = ScanFifoBitmaskDeferring(locals, ffQueues, smallMask, start, tracked: false, tryClear: false, ref allowFifoDefer, ref deferredCount, ref missedSteal);
                            if (workItem is not null)
                            {
                                goto DoneFifoScan;
                            }
                        }
                    }
                }
            }
            else if (ffQueues.Length <= 64)
            {
                ulong fifoMask = Volatile.Read(ref _activeMasks.Fifo);
                if (fifoMask != 0)
                {
                    bool multiFifo = (fifoMask & (fifoMask - 1)) != 0;
                    if (!multiFifo)
                    {
                        int idx = (int)ulong.TrailingZeroCount(fifoMask);
                        workItem = TryDequeueFifoDeferring(locals, ffQueues[idx], fifoMask, tracked: true, tryClear: true, ref allowFifoDefer, ref deferredCount, ref missedSteal);
                        if (workItem is not null)
                        {
                            goto DoneFifoScan;
                        }
                    }
                    else
                    {
                        bool fifoTryClear = (start & EntryFifoClearSampleMask) == 0;
                        if (s_fifoScanFromCurrentQueue)
                        {
                            int localFifoIdx = (cpuId & (wsQueues.Length - 1)) >> _fifoShift;
                            ulong ownBit = 1UL << localFifoIdx;
                            if ((fifoMask & ownBit) != 0)
                            {
                                workItem = TryDequeueFifoDeferring(locals, ffQueues[localFifoIdx], ownBit, tracked: true, fifoTryClear, ref allowFifoDefer, ref deferredCount, ref missedSteal);
                                if (workItem is not null)
                                {
                                    goto DoneFifoScan;
                                }

                                fifoMask &= ~ownBit;
                            }
                        }

                        if (fifoMask != 0)
                        {
                            workItem = ScanFifoBitmaskDeferring(locals, ffQueues, fifoMask, start, tracked: true, fifoTryClear, ref allowFifoDefer, ref deferredCount, ref missedSteal);
                            if (workItem is not null)
                            {
                                goto DoneFifoScan;
                            }
                        }
                    }
                }
            }
            else
            {
                ulong fifoMask = Volatile.Read(ref _activeMasks.Fifo);
                if (fifoMask != 0)
                {
                    workItem = DequeueFifoLargeCore(locals, ffQueues, fifoMask, start, tryClear: true, ref allowFifoDefer, ref deferredCount, ref missedSteal);
                    if (workItem is not null)
                    {
                        goto DoneFifoScan;
                    }
                }
            }

            if (wsQueues.Length > 1)
            {
                ulong wsMask = Volatile.Read(ref _activeMasks.Ws);
                if (wsMask != 0)
                {
                    if (cpuId < 0)
                    {
                        cpuId = GetCurrentProcessorId();
                        locals.turnCpuId = cpuId;
                        localWsqIdx = cpuId & (wsQueues.Length - 1);
                        localWsQueue = wsQueues[localWsqIdx];
                    }

                    if (wsQueues.Length <= 64)
                    {
                        if ((wsMask & (wsMask - 1)) == 0)
                        {
                            int idx = (int)ulong.TrailingZeroCount(wsMask);
                            WorkStealingQueue? wsQueue = wsQueues[idx];
                            if (wsQueue is not null && !(deferWsq && idx != localWsqIdx && TryDeferLoneWsq(locals, wsQueue, ref deferredCount)))
                            {
                                workItem = TryStealWsMaskItem(wsQueue, localWsqIdx, ref localWsQueue, wsMask, (start & EntryWsClearSampleMask) == 0, ref missedSteal);
                            }
                        }
                        else
                        {
                            bool wsTryClear = (start & EntryWsClearSampleMask) == 0;
                            ulong rotated = PrepareMaskWalk(wsMask, start, out int rot, out bool reverse);
                            do
                            {
                                int idx = PopNextActiveBit(ref rotated, rot, reverse);
                                WorkStealingQueue? wsQueue = wsQueues[idx];
                                if (wsQueue is not null)
                                {
                                    if (deferWsq && idx != localWsqIdx && TryDeferLoneWsq(locals, wsQueue, ref deferredCount))
                                    {
                                        continue;
                                    }

                                    workItem = TryStealWsMaskItem(wsQueue, localWsqIdx, ref localWsQueue, 1UL << idx, wsTryClear, ref missedSteal);
                                    if (workItem is not null)
                                    {
                                        goto DoneScan;
                                    }
                                }
                            } while (rotated != 0);
                        }
                    }
                    else
                    {
                        bool multiWs = (wsMask & (wsMask - 1)) != 0;
                        bool wsTryClear = (start & (multiWs ? EntryWsClearSampleMask : DispatchEntryClearMask)) == 0;
                        workItem = DequeueWsLargeCore(locals, wsQueues, wsMask, localWsqIdx, start, wsTryClear, deferWsq, ref deferredCount, ref localWsQueue, ref missedSteal);
                    }
                }
            }

            goto DoneScan;

        DoneFifoScan:
            if (hasActiveWs)
            {
                MaybeScavengeWsBitOnFifoHit(locals);
            }

        DoneScan:
            if (deferredCount != 0)
            {
                if (workItem is null && cpuId < 0)
                {
                    cpuId = wsQueues.Length == 1 ? 0 : GetCurrentProcessorId();
                    locals.turnCpuId = cpuId;
                    localWsqIdx = cpuId & (wsQueues.Length - 1);
                    localWsQueue = wsQueues[localWsqIdx];
                }

                workItem = StealDeferredLoneItems(locals, localWsqIdx, ref localWsQueue, deferredCount, workItem, ref missedSteal);
            }

            RecordLocalQueue(locals, localWsQueue);
            return workItem;
        }

        private object? ScanFifoBitmaskDeferring(WorkerThreadLocals locals, FifoWorkQueue[] ffQueues, ulong fifoMask, uint start, bool tracked, bool tryClear, ref bool allowFifoDefer, ref int deferredCount, ref bool missedSteal)
        {
            if ((fifoMask & (fifoMask - 1)) == 0)
            {
                int idx = (int)ulong.TrailingZeroCount(fifoMask);
                return TryDequeueFifoDeferring(locals, ffQueues[idx], fifoMask, tracked, tryClear, ref allowFifoDefer, ref deferredCount, ref missedSteal);
            }

            ulong rotated = PrepareMaskWalk(fifoMask, start, out int rot, out bool reverse);
            do
            {
                int idx = PopNextActiveBit(ref rotated, rot, reverse);
                object? workItem = TryDequeueFifoDeferring(locals, ffQueues[idx], 1UL << idx, tracked, tryClear, ref allowFifoDefer, ref deferredCount, ref missedSteal);
                if (workItem is not null)
                {
                    return workItem;
                }
            } while (rotated != 0);

            return null;
        }

        private object? TryDequeueFifoDeferring(WorkerThreadLocals locals, FifoWorkQueue ffQueue, ulong bit, bool tracked, bool tryClear, ref bool allowFifoDefer, ref int deferredCount, ref bool missedSteal)
        {
            if (allowFifoDefer && TryDeferLoneFifo(locals, ffQueue, ref deferredCount))
            {
                allowFifoDefer = false;
                return null;
            }

            return tracked
                ? TryDequeueFifoMaskItem(ffQueue, bit, tryClear, ref missedSteal)
                : ffQueue.TryDequeue(ref missedSteal);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryDeferLoneWsq(WorkerThreadLocals locals, WorkStealingQueue wsQueue, ref int deferredCount)
        {
            object? item = wsQueue.PeekLoneItem(out WorkStealingQueue.QueueSegment segment, out int position, out uint epoch);
            return item is not null && RecordDeferredLoneItem(locals, wsQueue, segment, position, epoch, item, ref deferredCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryDeferLoneFifo(WorkerThreadLocals locals, FifoWorkQueue ffQueue, ref int deferredCount)
        {
            object? item = ffQueue.PeekLoneWorkerItem(out FifoWorkQueue.QueueSegment segment, out int position);
            return item is not null && RecordDeferredLoneItem(locals, ffQueue, segment, position, 0, item, ref deferredCount);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool RecordDeferredLoneItem(WorkerThreadLocals locals, WorkQueueBase queue, WorkQueueBase.QueueSegmentBase segment, int position, uint epoch, object item, ref int deferredCount)
        {
            if (deferredCount == MaxDeferredLoneItems)
            {
                return false;
            }

            ref DeferredLoneItem deferred = ref (locals.deferredLoneItems ??= new DeferredLoneItem[MaxDeferredLoneItems])[deferredCount++];
            deferred.Queue = queue;
            deferred.Segment = segment;
            deferred.Item = item;
            deferred.Position = position;
            deferred.Epoch = epoch;
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private object? StealDeferredLoneItems(WorkerThreadLocals locals, int localWsqIdx, ref WorkStealingQueue? localWsQueue, int deferredCount, object? workItem, ref bool missedSteal)
        {
            DeferredLoneItem[]? deferredItems = locals.deferredLoneItems;
            Debug.Assert(deferredItems is not null);

            if (workItem is null)
            {
                if (ShouldWaitForOwners(deferredItems, deferredCount))
                {
                    Thread.SpinWait(LoneItemGraceSpins);
                }

                for (int i = 0; i < deferredCount; i++)
                {
                    ref DeferredLoneItem deferred = ref deferredItems[i];
                    if (deferred.Queue is WorkStealingQueue wsQueue)
                    {
                        LoneItemState state = wsQueue.CheckLoneItem((WorkStealingQueue.QueueSegment)deferred.Segment, deferred.Position, deferred.Epoch, deferred.Item);
                        if (state == LoneItemState.TakenByOwner)
                        {
                            locals.wsqLoneCredit = Math.Min(locals.wsqLoneCredit + 1, MaxLoneItemCredit);
                            continue;
                        }

                        if (state is LoneItemState.Unchanged or LoneItemState.Stolen or LoneItemState.OwnerReplaced)
                        {
                            locals.wsqLoneCredit = Math.Max(locals.wsqLoneCredit - 1, 0);
                        }

                        workItem = wsQueue.TrySteal(this, localWsqIdx, ref localWsQueue, ref missedSteal);
                        if (workItem is not null)
                        {
                            break;
                        }
                    }
                    else
                    {
                        FifoWorkQueue ffQueue = (FifoWorkQueue)deferred.Queue;
                        LoneItemState state = ffQueue.CheckLoneItem((FifoWorkQueue.QueueSegment)deferred.Segment, deferred.Position, deferred.Item);
                        if (state == LoneItemState.TakenByOwner)
                        {
                            locals.fifoLoneCredit = Math.Min(locals.fifoLoneCredit + 1, MaxLoneItemCredit);
                            continue;
                        }

                        if (state == LoneItemState.Unchanged)
                        {
                            locals.fifoLoneCredit = Math.Max(locals.fifoLoneCredit - 1, 0);
                        }

                        workItem = ffQueue.TryDequeue(ref missedSteal);
                        if (workItem is not null)
                        {
                            break;
                        }
                    }
                }
            }

            Array.Clear(deferredItems, 0, deferredCount);
            return workItem;
        }

        private static bool ShouldWaitForOwners(DeferredLoneItem[] deferredItems, int deferredCount)
        {
            bool anyPending = false;
            for (int i = 0; i < deferredCount; i++)
            {
                ref DeferredLoneItem deferred = ref deferredItems[i];
                LoneItemState state = deferred.Queue is WorkStealingQueue wsQueue
                    ? wsQueue.CheckLoneItem((WorkStealingQueue.QueueSegment)deferred.Segment, deferred.Position, deferred.Epoch, deferred.Item)
                    : ((FifoWorkQueue)deferred.Queue).CheckLoneItem((FifoWorkQueue.QueueSegment)deferred.Segment, deferred.Position, deferred.Item);

                if (state is LoneItemState.Changed or LoneItemState.OwnerReplaced)
                {
                    return false;
                }

                if (state is LoneItemState.Unchanged or LoneItemState.Busy)
                {
                    anyPending = true;
                }
            }

            return anyPending;
        }

        public void TransferLocalWorkItemsBeforeBlocking()
        {
            // Local queues are shared with other threads, so there is nothing to transfer.
        }

        // Get all workitems.  Called by TaskScheduler in its debugger hooks.
        public IEnumerable<object> GetQueuedWorkItems()
        {
            // Enumerate each fifo queue
            foreach (FifoWorkQueue workQueue in _FifoQueues)
            {
                if (workQueue != null)
                {
                    foreach (object item in workQueue.GetQueuedWorkItems())
                    {
                        yield return item;
                    }
                }
            }

            // Enumerate each local queue
            foreach (WorkStealingQueue workStealingQueue in _WorkStealingQueues)
            {
                if (workStealingQueue != null)
                {
                    foreach (object item in workStealingQueue.GetQueuedWorkItems())
                    {
                        yield return item;
                    }
                }
            }
        }

        public long LocalCount
        {
            get
            {
                long count = 0;
                foreach (WorkStealingQueue workStealingQueue in _WorkStealingQueues)
                {
                    if (workStealingQueue != null)
                    {
                        count += workStealingQueue.Count;
                    }
                }
                return count;
            }
        }

        public long GlobalCount
        {
            get
            {
                long count = 0;
                foreach (FifoWorkQueue fifoQueue in _FifoQueues)
                {
                    if (fifoQueue != null)
                    {
                        count += fifoQueue.Count;
                    }
                }
                return count;
            }
        }

        // Time in ms for which ThreadPoolWorkQueue.Dispatch keeps executing normal work items before either returning from
        // Dispatch (if YieldFromDispatchLoop is true), or performing periodic activities
        public const uint DispatchQuantumMs = 30;

        /// <summary>
        /// Dispatches work items to this thread.
        /// </summary>
        public DispatchResult Dispatch()
        {
            PerCoreThreadPoolWorkQueue workQueue = this;
            bool missedSteal = false;
            WorkerThreadLocals locals = t_workerLocals ?? CreateWorkerThreadLocals();
            locals.turnCpuId = -1;
            bool deferFifo = false;
            bool deferWsq = false;
            if (workQueue._WorkStealingQueues.Length > 1 && !Environment.IsSingleProcessor)
            {
                FifoWorkQueue[] ffQueues = workQueue._FifoQueues;
                deferFifo = Volatile.Read(ref workQueue._hasAnyWorkerFifo) &&
                    locals.ShouldDeferFifo() &&
                    (ffQueues.Length <= SmallFifoThreshold
                        ? GetSmallFifoNonEmptyMask(ffQueues) != 0
                        : Volatile.Read(ref workQueue._activeMasks.Fifo) != 0);
                deferWsq = Volatile.Read(ref workQueue._activeMasks.Ws) != 0 && locals.ShouldDeferWsq();
            }

            object? workItem = (deferFifo || deferWsq)
                ? workQueue.DequeueDeferringLoneItems(locals, deferFifo, deferWsq, ref missedSteal)
                : workQueue.Dequeue(locals, inLoop: false, ref missedSteal);

            if (workItem is null)
            {
                // Missing a steal means there may be an item that we were unable to get.
                // Effectively, we failed to fulfill our promise to check the queues for work.
                // We need to make sure someone will do another pass.
                if (missedSteal)
                {
                    ThreadPool.EnsureWorkerRequested();
                }

                // The thread found no work.
                return DispatchResult.Spurious;
            }

            // The workitems that are currently in the queues could have asked only for one worker.
            // We are going to process a workitem, which may take unknown time or even block.
            // In a worst case the current workitem will indirectly depend on progress of other
            // items and that would lead to a deadlock if no one else checks the queue.
            // We must ensure at least one more worker is coming if the queue is not empty.
            ThreadPool.EnsureWorkerRequested();

            // Has the desire for logging changed since the last time we entered?
            workQueue.RefreshLoggingEnabled();

            locals.isDispatching = true;
            Thread currentThread = locals.currentThread;
            ThreadInt64PersistentCounter.ThreadLocalNode threadLocalCompletionCountNode = locals.completionCountNode;

            // Start on clean ExecutionContext and SynchronizationContext
            currentThread._executionContext = null;
            currentThread._synchronizationContext = null;

            //
            // Save the start time
            //
            int startTickCount = Environment.TickCount;

            //
            // After this point, this method is no longer responsible for ensuring thread requests
            //

            //
            // Loop until our quantum expires or there is no work.
            //
            while (true)
            {
                if (workItem is null)
                {
                    // Set missedSteal so that we do not compute/track it. It is not actionable here.
                    missedSteal = true;
                    workItem = workQueue.Dequeue(locals, inLoop: true, ref missedSteal);
                    if (workItem is null)
                    {
                        locals.isDispatching = false;
                        WaitTimeTracking.Flush(workQueue);
                        return DispatchResult.Regular;
                    }
                }

                if (workQueue._loggingEnabled && FrameworkEventSource.Log.IsEnabled())
                {
                    FrameworkEventSource.Log.ThreadPoolDequeueWorkObject(workItem);
                }

                locals.enqueuesInTurn = 0;

                //
                // Execute the workitem outside of any finally blocks, so that it can be aborted if needed.
                //
#if FEATURE_OBJCMARSHAL
                if (AutoreleasePool.EnableAutoreleasePool)
                {
                    ThreadPoolWorkItemDispatcher.DispatchItemWithAutoreleasePool(workItem, currentThread);
                }
                else
#endif
#pragma warning disable CS0162 // Unreachable code detected. EnableWorkerTracking may be a constant in some runtimes.
                if (ThreadPool.EnableWorkerTracking)
                {
                    ThreadPoolWorkItemDispatcher.DispatchWorkItemWithWorkerTracking(workItem, currentThread);
                }
                else
                {
                    ThreadPoolWorkItemDispatcher.DispatchWorkItem(workItem, currentThread);
                }
#pragma warning restore CS0162

                // Release refs
                workItem = null;

                // Return to clean ExecutionContext and SynchronizationContext. This may call user code (AsyncLocal value
                // change notifications).
                ExecutionContext.ResetThreadPoolThread(currentThread);

                // Reset thread state after all user code for the work item has completed
                currentThread.ResetThreadPoolThread();

                //
                // Notify the VM that we executed this workitem.  This is also our opportunity to ask whether Hill Climbing wants
                // us to return the thread to the pool or not.
                //
                int currentTickCount = Environment.TickCount;
                if (!ThreadPool.NotifyWorkItemComplete(threadLocalCompletionCountNode, currentTickCount))
                {
                    locals.isDispatching = false;
                    WaitTimeTracking.Flush(workQueue);
                    return DispatchResult.ShouldStop;
                }

                // Check if the dispatch quantum has expired
                if ((uint)(currentTickCount - startTickCount) < DispatchQuantumMs)
                {
                    continue;
                }

                // The quantum expired, do any necessary periodic activities
                WaitTimeTracking.Flush(workQueue);

                if (ThreadPool.YieldFromDispatchLoop(currentTickCount))
                {
                    locals.isDispatching = false;
                    return DispatchResult.Regular;
                }

                // This method will continue to dispatch work items. Refresh the start tick count for the next dispatch
                // quantum and do some periodic activities.
                startTickCount = currentTickCount;

                // Periodically refresh whether logging is enabled
                workQueue.RefreshLoggingEnabled();
            }
        }

        /// <summary>
        /// Opt-in tracking of how long work items wait in the queues, from enqueue to dequeue.
        /// </summary>
        /// <remarks>
        /// Enabled with DOTNET_ThreadPool_TrackWorkItemWaitTimes=1, or the System.Threading.ThreadPool.TrackWorkItemWaitTimes
        /// runtime configuration switch. It takes two timestamps per work item, so it is off by default. It is only available
        /// on 64-bit, where the enqueue time fits in the alignment padding of a queue slot.
        ///
        /// - Enqueue stores a timestamp in the item's slot. Items moved between local queues keep it.
        /// - A thread that dequeues an item adds the item's wait to thread-local statistics: count, total, min, max and a
        ///   power-of-two histogram. Local and global (fifo) queues are kept apart, since their latency and fairness
        ///   expectations differ.
        /// - At the end of each dispatch quantum and when leaving the dispatch loop, the thread attempts to add its
        ///   statistics to the accumulator of its local queue. Before a portable worker blocks on its semaphore, it
        ///   completes this handoff even if the accumulator is busy, so the data does not stay with parked threads.
        /// - About once a second, the gate thread of the portable thread pool drains the accumulators and publishes, for each
        ///   kind of queue over the elapsed window, the count, the min, average and max wait, and the 50th, 90th, 99th and
        ///   99.9th percentiles estimated from the histogram: in <see cref="s_lastSample"/>, and in the FrameworkEventSource
        ///   ThreadPoolWorkItemWaitTimes event (ThreadPool keyword, Informational level).
        ///   The gate thread keeps running until the data of the last active window is published.
        /// </remarks>
        internal static class WaitTimeTracking
        {
            internal static readonly bool IsEnabled =
#if TARGET_64BIT
                AppContextConfigHelper.GetBooleanConfig(
                    "System.Threading.ThreadPool.TrackWorkItemWaitTimes",
                    "DOTNET_ThreadPool_TrackWorkItemWaitTimes",
                    defaultValue: false);
#else
                false;
#endif

            // Timestamps are Stopwatch ticks, scaled down by a power of 2 to units of at most a microsecond, and truncated to
            // 32 bits. The difference of two timestamps covers waits of up to 2^31 units: about 18 minutes with 1 GHz ticks.
            private static readonly int s_timestampShift = GetTimestampShift();
            private static readonly double s_microsecondsPerUnit = (double)(1L << s_timestampShift) * 1_000_000 / Stopwatch.Frequency;

            // The current thread's statistics that have not been added to an accumulator yet.
            [ThreadStatic]
            private static WaitStats t_localQueueWaits;
            [ThreadStatic]
            private static WaitStats t_globalQueueWaits;

            // Used only by the gate thread.
            private static long s_windowStart;
            private static bool s_keepGateThreadRunning;

            /// <summary>The last window published by the gate thread, for inspection in a debugger or a dump.</summary>
            internal static Sample s_lastSample;

            private static int GetTimestampShift()
            {
                int shift = 0;
                while ((Stopwatch.Frequency >> (shift + 1)) >= 1_000_000)
                {
                    shift++;
                }

                return shift;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static uint GetTimestamp() => (uint)(Stopwatch.GetTimestamp() >> s_timestampShift);

            /// <summary>Returns the timestamp to store with an item that is being enqueued, or 0 when tracking is disabled.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static uint GetEnqueueTimestamp() => IsEnabled ? GetTimestamp() : 0;

            /// <summary>Records the wait of an item dequeued from a local queue.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void RecordLocal(uint enqueueTimestamp)
            {
                if (IsEnabled)
                {
                    RecordLocalCore(enqueueTimestamp);
                }
            }

            /// <summary>Records the wait of an item dequeued from a global (fifo) queue.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void RecordGlobal(uint enqueueTimestamp)
            {
                if (IsEnabled)
                {
                    RecordGlobalCore(enqueueTimestamp);
                }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static void RecordLocalCore(uint enqueueTimestamp) => t_localQueueWaits.Add(GetWait(enqueueTimestamp));

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static void RecordGlobalCore(uint enqueueTimestamp) => t_globalQueueWaits.Add(GetWait(enqueueTimestamp));

            private static uint GetWait(uint enqueueTimestamp)
            {
#if TARGET_64BIT
                // Timestamps stored in Slot._enqueueInfo are 31-bit (up to ~9 minutes with 1 GHz scaled ticks).
                uint wait = (GetTimestamp() - enqueueTimestamp) & WorkQueueBase.QueueSegmentBase.Slot.TimestampMask;
                return wait <= (WorkQueueBase.QueueSegmentBase.Slot.TimestampMask >> 1) ? wait : int.MaxValue;
#else
                uint wait = GetTimestamp() - enqueueTimestamp;
                return (int)wait >= 0 ? wait : int.MaxValue;
#endif
            }

            /// <summary>
            /// Adds the current thread's statistics to the accumulator of the local queue it last dequeued from.
            /// Called at the end of each dispatch quantum and when the thread leaves the dispatch loop.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void Flush(PerCoreThreadPoolWorkQueue workQueue)
            {
                if (IsEnabled)
                {
                    FlushCore(workQueue, force: false);
                }
            }

            /// <summary>Flushes pending statistics before blocking, waiting for a busy accumulator if necessary.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void ForceFlush(PerCoreThreadPoolWorkQueue workQueue)
            {
                if (IsEnabled)
                {
                    FlushCore(workQueue, force: true);
                }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static void FlushCore(PerCoreThreadPoolWorkQueue workQueue, bool force)
            {
                ref WaitStats local = ref t_localQueueWaits;
                ref WaitStats global = ref t_globalQueueWaits;
                if ((local.Count | global.Count) == 0)
                {
                    return;
                }

                WorkerThreadLocals? locals = t_workerLocals;
                uint localQueueIdx = locals is not null && locals.localQueueIdx != 0 ? locals.localQueueIdx : t_localQueueIdx;
                WorkStealingQueue? wsQueue = localQueueIdx != 0
                    ? workQueue._WorkStealingQueues[localQueueIdx - 1]
                    : workQueue.GetOrAddWorkStealingQueue();
                Accumulator? accumulator = wsQueue?._waitTimes;
                if (accumulator is null)
                {
                    return;
                }

                SpinWait spinner = default;
                while (!accumulator.TryAdd(in local, in global))
                {
                    // Periodic flushes can retry later, but a worker that is about to park may never run again.
                    if (!force)
                    {
                        return;
                    }

                    spinner.SpinOnce();
                }

                local = default;
                global = default;
            }

            /// <summary>
            /// Called by the gate thread when it starts running after a period without activity,
            /// so that the idle time is not counted in the next window.
            /// </summary>
            internal static void OnGateThreadResumed()
            {
                s_windowStart = Stopwatch.GetTimestamp();
                s_keepGateThreadRunning = true;
            }

            /// <summary>
            /// Called by the gate thread each time it performs its periodic activities. About once a second, drains the
            /// accumulators and publishes the statistics of the elapsed window.
            /// Returns true while there may be data to publish, so that the gate thread keeps running until it is published.
            /// </summary>
            internal static bool PerformGateActivities()
            {
                long now = Stopwatch.GetTimestamp();
                long elapsed = now - s_windowStart;

                // The gate activities run every 500 ms. Close a window every other time.
                if (elapsed < Stopwatch.Frequency * 3 / 4)
                {
                    return s_keepGateThreadRunning;
                }

                WaitStats local = default;
                WaitStats global = default;
                if (ThreadPool.s_workQueue is PerCoreThreadPoolWorkQueue workQueue)
                {
                    foreach (WorkStealingQueue? queue in workQueue._WorkStealingQueues)
                    {
                        queue?._waitTimes?.Drain(ref local, ref global);
                    }
                }

                s_windowStart = now;

                // After a window with data, there may be more to come. Keep running until a window is empty.
                s_keepGateThreadRunning = (local.Count | global.Count) != 0;
                if (s_keepGateThreadRunning)
                {
                    Publish(elapsed * 1000.0 / Stopwatch.Frequency, in local, in global);
                }

                return s_keepGateThreadRunning;
            }

            private static void Publish(double durationMs, in WaitStats local, in WaitStats global)
            {
                double us = s_microsecondsPerUnit;
                Sample sample = new Sample
                {
                    DurationMs = durationMs,
                    LocalCount = (long)local.Count,
                    LocalMinUs = local.Min * us,
                    LocalAvgUs = local.Count != 0 ? local.Total * us / local.Count : 0,
                    LocalMaxUs = local.Max * us,
                    LocalP50Us = local.Percentile(0.5) * us,
                    LocalP90Us = local.Percentile(0.9) * us,
                    LocalP99Us = local.Percentile(0.99) * us,
                    LocalP999Us = local.Percentile(0.999) * us,
                    GlobalCount = (long)global.Count,
                    GlobalMinUs = global.Min * us,
                    GlobalAvgUs = global.Count != 0 ? global.Total * us / global.Count : 0,
                    GlobalMaxUs = global.Max * us,
                    GlobalP50Us = global.Percentile(0.5) * us,
                    GlobalP90Us = global.Percentile(0.9) * us,
                    GlobalP99Us = global.Percentile(0.99) * us,
                    GlobalP999Us = global.Percentile(0.999) * us,
                    LocalHistogram = local.Buckets,
                    GlobalHistogram = global.Buckets,
                };

                s_lastSample = sample;

                FrameworkEventSource log = FrameworkEventSource.Log;
                if (log.IsEnabled(EventLevel.Informational, FrameworkEventSource.Keywords.ThreadPool))
                {
                    log.ThreadPoolWorkItemWaitTimes(
                        sample.DurationMs,
                        sample.LocalCount, sample.LocalMinUs, sample.LocalAvgUs, sample.LocalMaxUs,
                        sample.GlobalCount, sample.GlobalMinUs, sample.GlobalAvgUs, sample.GlobalMaxUs,
                        sample.LocalP50Us, sample.LocalP90Us, sample.LocalP99Us, sample.LocalP999Us,
                        sample.GlobalP50Us, sample.GlobalP90Us, sample.GlobalP99Us, sample.GlobalP999Us);
                }
            }

            /// <summary>The number of work items and their wait statistics over one window.</summary>
            internal struct Sample
            {
                public double DurationMs;
                public long LocalCount;
                public double LocalMinUs;
                public double LocalAvgUs;
                public double LocalMaxUs;
                public double LocalP50Us;
                public double LocalP90Us;
                public double LocalP99Us;
                public double LocalP999Us;
                public long GlobalCount;
                public double GlobalMinUs;
                public double GlobalAvgUs;
                public double GlobalMaxUs;
                public double GlobalP50Us;
                public double GlobalP90Us;
                public double GlobalP99Us;
                public double GlobalP999Us;

                // In timestamp units (see s_microsecondsPerUnit). Bucket 0 counts waits of 0, bucket i counts waits in [2^(i-1), 2^i).
                public WaitHistogram LocalHistogram;
                public WaitHistogram GlobalHistogram;
            }

            /// <summary>Count, total, min, max and a power-of-two histogram of waits, in timestamp units.</summary>
            internal struct WaitStats
            {
                public ulong Total;
                public ulong Count;
                public uint Min;
                public uint Max;

                // Bucket 0 counts waits of 0, bucket i counts waits in [2^(i-1), 2^i).
                public WaitHistogram Buckets;

                public void Add(uint wait)
                {
                    if (Count == 0 || wait < Min)
                    {
                        Min = wait;
                    }

                    if (wait > Max)
                    {
                        Max = wait;
                    }

                    Total += wait;
                    Count++;

                    // Waits are below 2^31 units, so the bucket index is at most 31.
                    Buckets[32 - BitOperations.LeadingZeroCount(wait)]++;
                }

                public void Add(in WaitStats other)
                {
                    if (other.Count == 0)
                    {
                        return;
                    }

                    if (Count == 0 || other.Min < Min)
                    {
                        Min = other.Min;
                    }

                    if (other.Max > Max)
                    {
                        Max = other.Max;
                    }

                    Total += other.Total;
                    Count += other.Count;

                    for (int i = 0; i < HistogramLength; i++)
                    {
                        Buckets[i] += other.Buckets[i];
                    }
                }

                /// <summary>
                /// Estimates a percentile of the waits, in timestamp units, by interpolating within the histogram bucket
                /// that holds it.
                /// </summary>
                public readonly double Percentile(double fraction)
                {
                    if (Count == 0)
                    {
                        return 0;
                    }

                    ulong rank = (ulong)Math.Ceiling(Count * fraction);
                    ulong seen = 0;
                    for (int i = 0; i < HistogramLength; i++)
                    {
                        uint n = Buckets[i];
                        if (n != 0 && seen + n >= rank)
                        {
                            double low = i == 0 ? 0 : 1L << (i - 1);
                            double high = i == 0 ? 0 : 1L << i;
                            return Math.Clamp(low + (high - low) * (rank - seen) / n, Min, Max);
                        }

                        seen += n;
                    }

                    return Max;
                }
            }

            private const int HistogramLength = 32;

            [InlineArray(HistogramLength)]
            internal struct WaitHistogram
            {
                private uint _element0;
            }

            /// <summary>Wait time statistics added by the threads that dispatch on a core, and drained by the gate thread.</summary>
            internal sealed class Accumulator
            {
                private PaddedWaitStats _stats;

                /// <summary>Adds the statistics, unless another thread is using the accumulator.</summary>
                internal bool TryAdd(in WaitStats local, in WaitStats global)
                {
                    // Contention is rare: other threads add here only after dispatching on the same core,
                    // and the gate thread drains the accumulator once a second.
                    if (Interlocked.CompareExchange(ref _stats.Lock, 1, 0) != 0)
                    {
                        return false;
                    }

                    _stats.Local.Add(in local);
                    _stats.Global.Add(in global);
                    Volatile.Write(ref _stats.Lock, 0);
                    return true;
                }

                /// <summary>Moves the statistics into <paramref name="local"/> and <paramref name="global"/>.</summary>
                internal void Drain(ref WaitStats local, ref WaitStats global)
                {
                    SpinWait spinner = default;
                    while (Interlocked.CompareExchange(ref _stats.Lock, 1, 0) != 0)
                    {
                        spinner.SpinOnce();
                    }

                    local.Add(in _stats.Local);
                    global.Add(in _stats.Global);
                    _stats.Local = default;
                    _stats.Global = default;
                    Volatile.Write(ref _stats.Lock, 0);
                }
            }

            // Padded so that adding to an accumulator does not cause false sharing with other objects,
            // such as the fields of a local queue that stealing threads read.
            [StructLayout(LayoutKind.Sequential)]
            private struct PaddedWaitStats
            {
                private CacheLinePadding _paddingBefore;
                public int Lock;
                public WaitStats Local;
                public WaitStats Global;
                private CacheLinePadding _paddingAfter;
            }

            [StructLayout(LayoutKind.Explicit, Size = PaddingHelpers.CACHE_LINE_SIZE)]
            private struct CacheLinePadding
            {
            }
        }
    }
}
