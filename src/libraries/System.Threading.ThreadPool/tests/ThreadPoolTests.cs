// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using System.Threading.Tests;
using Microsoft.DotNet.RemoteExecutor;
using Xunit;

namespace System.Threading.ThreadPools.Tests
{
    public partial class ThreadPoolTests
    {
        private const int UnexpectedTimeoutMilliseconds = ThreadTestHelpers.UnexpectedTimeoutMilliseconds;
        private const int ExpectedTimeoutMilliseconds = ThreadTestHelpers.ExpectedTimeoutMilliseconds;
        private const int PerCoreQueueInitialSegmentLength = 32;

        private static readonly int MaxPossibleThreadCount = short.MaxValue;

        static ThreadPoolTests()
        {
            // Run the following tests before any others
            if (IsThreadingAndRemoteExecutorSupported)
            {
                ConcurrentInitializeTest();
            }
        }

        public static IEnumerable<object[]> OneBool() =>
            from b in new[] { true, false }
            select new object[] { b };

        public static IEnumerable<object[]> TwoBools() =>
            from b1 in new[] { true, false }
            from b2 in new[] { true, false }
            select new object[] { b1, b2 };

        // Tests concurrent calls to ThreadPool.SetMinThreads. Invoked from the static constructor.
        private static void ConcurrentInitializeTest()
        {
            RemoteExecutor.Invoke((usePortableThreadPool) =>
            {
                int processorCount = Environment.ProcessorCount;
                var countdownEvent = new CountdownEvent(processorCount);
                Action threadMain =
                    () =>
                    {
                        countdownEvent.Signal();
                        countdownEvent.Wait(ThreadTestHelpers.UnexpectedTimeoutMilliseconds);
                        if (Boolean.Parse(usePortableThreadPool))
                        {
                            Assert.True(ThreadPool.SetMinThreads(processorCount, processorCount));
                        }
                    };

                var waitForThreadArray = new Action[processorCount];
                for (int i = 0; i < processorCount; ++i)
                {
                    var t = ThreadTestHelpers.CreateGuardedThread(out waitForThreadArray[i], threadMain);
                    t.IsBackground = true;
                    t.Start();
                }

                foreach (Action waitForThread in waitForThreadArray)
                {
                    waitForThread();
                }
            }, UsePortableThreadPool.ToString()).Dispose();
        }

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        public static void GetMinMaxThreadsTest()
        {
            int minw, minc;
            ThreadPool.GetMinThreads(out minw, out minc);
            Assert.True(minw >= 0);
            Assert.True(minc >= 0);

            int maxw, maxc;
            ThreadPool.GetMaxThreads(out maxw, out maxc);
            Assert.True(minw <= maxw);
            Assert.True(minc <= maxc);
        }

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        public static void GetAvailableThreadsTest()
        {
            int w, c;
            ThreadPool.GetAvailableThreads(out w, out c);
            Assert.True(w >= 0);
            Assert.True(c >= 0);

            int maxw, maxc;
            ThreadPool.GetMaxThreads(out maxw, out maxc);
            Assert.True(w <= maxw);
            Assert.True(c <= maxc);
        }

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported), nameof(UsePortableThreadPool))]
        [ActiveIssue("https://github.com/mono/mono/issues/15164", TestRuntimes.Mono)]
        public static void SetMinMaxThreadsTest()
        {
            RemoteExecutor.Invoke(() =>
            {
                int minw, minc, maxw, maxc;
                ThreadPool.GetMinThreads(out minw, out minc);
                ThreadPool.GetMaxThreads(out maxw, out maxc);

                try
                {
                    int mint = Environment.ProcessorCount * 2;
                    int maxt = mint + 1;
                    ThreadPool.SetMinThreads(mint, mint);
                    ThreadPool.SetMaxThreads(maxt, maxt);

                    Assert.False(ThreadPool.SetMinThreads(maxt + 1, mint));
                    Assert.False(ThreadPool.SetMinThreads(mint, maxt + 1));
                    Assert.False(ThreadPool.SetMinThreads(MaxPossibleThreadCount, mint));
                    Assert.False(ThreadPool.SetMinThreads(mint, MaxPossibleThreadCount));
                    Assert.False(ThreadPool.SetMinThreads(MaxPossibleThreadCount + 1, mint));
                    Assert.False(ThreadPool.SetMinThreads(mint, MaxPossibleThreadCount + 1));
                    Assert.False(ThreadPool.SetMinThreads(-1, mint));
                    Assert.False(ThreadPool.SetMinThreads(mint, -1));

                    Assert.False(ThreadPool.SetMaxThreads(mint - 1, maxt));
                    Assert.False(ThreadPool.SetMaxThreads(maxt, mint - 1));

                    VerifyMinThreads(mint, mint);
                    VerifyMaxThreads(maxt, maxt);

                    Assert.True(ThreadPool.SetMaxThreads(MaxPossibleThreadCount, MaxPossibleThreadCount));
                    VerifyMaxThreads(MaxPossibleThreadCount, MaxPossibleThreadCount);
                    Assert.True(ThreadPool.SetMaxThreads(MaxPossibleThreadCount + 1, MaxPossibleThreadCount + 1));
                    VerifyMaxThreads(MaxPossibleThreadCount, MaxPossibleThreadCount);
                    Assert.False(ThreadPool.SetMaxThreads(-1, -1));
                    VerifyMaxThreads(MaxPossibleThreadCount, MaxPossibleThreadCount);

                    Assert.True(ThreadPool.SetMinThreads(MaxPossibleThreadCount, MaxPossibleThreadCount));
                    VerifyMinThreads(MaxPossibleThreadCount, MaxPossibleThreadCount);

                    Assert.False(ThreadPool.SetMinThreads(MaxPossibleThreadCount + 1, MaxPossibleThreadCount));
                    Assert.False(ThreadPool.SetMinThreads(MaxPossibleThreadCount, MaxPossibleThreadCount + 1));
                    Assert.False(ThreadPool.SetMinThreads(-1, MaxPossibleThreadCount));
                    Assert.False(ThreadPool.SetMinThreads(MaxPossibleThreadCount, -1));
                    VerifyMinThreads(MaxPossibleThreadCount, MaxPossibleThreadCount);

                    Assert.True(ThreadPool.SetMinThreads(0, 0));
                    Assert.True(ThreadPool.SetMaxThreads(1, 1));
                    VerifyMaxThreads(1, 1);
                    Assert.True(ThreadPool.SetMinThreads(1, 1));
                    VerifyMinThreads(1, 1);
                }
                finally
                {
                    Assert.True(ThreadPool.SetMaxThreads(maxw, maxc));
                    VerifyMaxThreads(maxw, maxc);
                    Assert.True(ThreadPool.SetMinThreads(minw, minc));
                    VerifyMinThreads(minw, minc);
                }
            }).Dispose();
        }

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported), nameof(UsePortableThreadPool))]
        public static void SetMinMaxThreadsTest_ChangedInDotNetCore()
        {
            RemoteExecutor.Invoke(() =>
            {
                int minw, minc, maxw, maxc;
                ThreadPool.GetMinThreads(out minw, out minc);
                ThreadPool.GetMaxThreads(out maxw, out maxc);

                try
                {
                    Assert.True(ThreadPool.SetMinThreads(0, 0));
                    VerifyMinThreads(1, 1);
                    Assert.False(ThreadPool.SetMaxThreads(0, 1));
                    Assert.False(ThreadPool.SetMaxThreads(1, 0));
                    VerifyMaxThreads(maxw, maxc);
                }
                finally
                {
                    Assert.True(ThreadPool.SetMaxThreads(maxw, maxc));
                    VerifyMaxThreads(maxw, maxc);
                    Assert.True(ThreadPool.SetMinThreads(minw, minc));
                    VerifyMinThreads(minw, minc);
                }
            }).Dispose();

            // Verify that SetMinThreads() and SetMaxThreads() return false when trying to set a different value from what is
            // configured through config
            var options = new RemoteInvokeOptions();
            options.RuntimeConfigurationOptions["System.Threading.ThreadPool.MinThreads"] = "1";
            options.RuntimeConfigurationOptions["System.Threading.ThreadPool.MaxThreads"] = "2";
            RemoteExecutor.Invoke(() =>
            {
                int w, c;
                ThreadPool.GetMinThreads(out w, out c);
                Assert.Equal(1, w);
                ThreadPool.GetMaxThreads(out w, out c);
                Assert.Equal(2, w);
                Assert.True(ThreadPool.SetMinThreads(1, 1));
                Assert.True(ThreadPool.SetMaxThreads(2, 1));
                Assert.False(ThreadPool.SetMinThreads(2, 1));
                Assert.False(ThreadPool.SetMaxThreads(1, 1));
            }, options).Dispose();
        }

        private static void VerifyMinThreads(int expectedMinw, int expectedMinc)
        {
            int minw, minc;
            ThreadPool.GetMinThreads(out minw, out minc);
            Assert.Equal(expectedMinw, minw);
            Assert.Equal(expectedMinc, minc);
        }

        private static void VerifyMaxThreads(int expectedMaxw, int expectedMaxc)
        {
            int maxw, maxc;
            ThreadPool.GetMaxThreads(out maxw, out maxc);
            Assert.Equal(expectedMaxw, maxw);
            Assert.Equal(expectedMaxc, maxc);
        }

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported), nameof(UsePortableThreadPool))]
        public static void SetMinThreadsTo0Test()
        {
            RemoteExecutor.Invoke(() =>
            {
                int minw, minc, maxw, maxc;
                ThreadPool.GetMinThreads(out minw, out minc);
                ThreadPool.GetMaxThreads(out maxw, out maxc);

                try
                {
                    Assert.True(ThreadPool.SetMinThreads(0, minc));
                    Assert.True(ThreadPool.SetMaxThreads(1, maxc));

                    int count = 0;
                    var done = new ManualResetEvent(false);
                    WaitCallback callback = null;
                    callback = state =>
                    {
                        ++count;
                        if (count > 100)
                        {
                            done.Set();
                        }
                        else
                        {
                            ThreadPool.QueueUserWorkItem(callback);
                        }
                    };
                    ThreadPool.QueueUserWorkItem(callback);
                    done.WaitOne(ThreadTestHelpers.UnexpectedTimeoutMilliseconds);
                }
                finally
                {
                    Assert.True(ThreadPool.SetMaxThreads(maxw, maxc));
                    Assert.True(ThreadPool.SetMinThreads(minw, minc));
                }
            }).Dispose();
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        [MemberData(nameof(TwoBools))]
        public void QueueUserWorkItem_PreferLocal_InvalidArguments_Throws(bool preferLocal, bool useUnsafe)
        {
            AssertExtensions.Throws<ArgumentNullException>("callBack", () => useUnsafe ?
                ThreadPool.UnsafeQueueUserWorkItem(null, new object(), preferLocal) :
                ThreadPool.QueueUserWorkItem(null, new object(), preferLocal));
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        [MemberData(nameof(TwoBools))]
        public async Task QueueUserWorkItem_PreferLocal_NullValidForState(bool preferLocal, bool useUnsafe)
        {
            var tcs = new TaskCompletionSource<int>();
            if (useUnsafe)
            {
                ThreadPool.UnsafeQueueUserWorkItem(s => tcs.SetResult(84), (object)null, preferLocal);
            }
            else
            {
                ThreadPool.QueueUserWorkItem(s => tcs.SetResult(84), (object)null, preferLocal);
            }
            Assert.Equal(84, await tcs.Task);
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        [MemberData(nameof(TwoBools))]
        public async Task QueueUserWorkItem_PreferLocal_ReferenceTypeStateObjectPassedThrough(bool preferLocal, bool useUnsafe)
        {
            var tcs = new TaskCompletionSource<int>();
            if (useUnsafe)
            {
                ThreadPool.UnsafeQueueUserWorkItem(s => s.SetResult(84), tcs, preferLocal);
            }
            else
            {
                ThreadPool.QueueUserWorkItem(s => s.SetResult(84), tcs, preferLocal);
            }
            Assert.Equal(84, await tcs.Task);
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        [MemberData(nameof(TwoBools))]
        public async Task QueueUserWorkItem_PreferLocal_ValueTypeStateObjectPassedThrough(bool preferLocal, bool useUnsafe)
        {
            var tcs = new TaskCompletionSource<int>();
            if (useUnsafe)
            {
                ThreadPool.UnsafeQueueUserWorkItem(s => s.tcs.SetResult(s.value), (tcs, value: 42), preferLocal);
            }
            else
            {
                ThreadPool.QueueUserWorkItem(s => s.tcs.SetResult(s.value), (tcs, value: 42), preferLocal);
            }
            Assert.Equal(42, await tcs.Task);
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        [MemberData(nameof(TwoBools))]
        public async Task QueueUserWorkItem_PreferLocal_RunsAsynchronously(bool preferLocal, bool useUnsafe)
        {
            await Task.Factory.StartNew(() =>
            {
                int origThread = Environment.CurrentManagedThreadId;
                var tcs = new TaskCompletionSource<int>();
                if (useUnsafe)
                {
                    ThreadPool.UnsafeQueueUserWorkItem(s => s.SetResult(Environment.CurrentManagedThreadId), tcs, preferLocal);
                }
                else
                {
                    ThreadPool.QueueUserWorkItem(s => s.SetResult(Environment.CurrentManagedThreadId), tcs, preferLocal);
                }
                Assert.NotEqual(origThread, tcs.Task.GetAwaiter().GetResult());
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        [MemberData(nameof(TwoBools))]
        public async Task QueueUserWorkItem_PreferLocal_ExecutionContextFlowedIfSafe(bool preferLocal, bool useUnsafe)
        {
            var tcs = new TaskCompletionSource<int>();
            var asyncLocal = new AsyncLocal<int>() { Value = 42 };
            if (useUnsafe)
            {
                ThreadPool.UnsafeQueueUserWorkItem(s => s.SetResult(asyncLocal.Value), tcs, preferLocal);
            }
            else
            {
                ThreadPool.QueueUserWorkItem(s => s.SetResult(asyncLocal.Value), tcs, preferLocal);
            }
            asyncLocal.Value = 0;
            Assert.Equal(useUnsafe ? 0 : 42, await tcs.Task);
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        [MemberData(nameof(OneBool))]
        public void UnsafeQueueUserWorkItem_IThreadPoolWorkItem_Invalid_Throws(bool preferLocal)
        {
            AssertExtensions.Throws<ArgumentNullException>("callBack", () => ThreadPool.UnsafeQueueUserWorkItem(null, preferLocal));
            AssertExtensions.Throws<ArgumentOutOfRangeException>("callBack", () => ThreadPool.UnsafeQueueUserWorkItem(new InvalidWorkItemAndTask(() => { }), preferLocal));
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        [MemberData(nameof(OneBool))]
        public async Task UnsafeQueueUserWorkItem_IThreadPoolWorkItem_ManyIndividualItems_AllInvoked(bool preferLocal)
        {
            TaskCompletionSource[] tasks = Enumerable.Range(0, 100).Select(_ => new TaskCompletionSource()).ToArray();
            for (int i = 0; i < tasks.Length; i++)
            {
                int localI = i;
                ThreadPool.UnsafeQueueUserWorkItem(new SimpleWorkItem(() =>
                {
                    tasks[localI].TrySetResult();
                }), preferLocal);
            }
            await Task.WhenAll(tasks.Select(t => t.Task));
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        [MemberData(nameof(OneBool))]
        public async Task UnsafeQueueUserWorkItem_IThreadPoolWorkItem_SameObjectReused_AllInvoked(bool preferLocal)
        {
            const int Iters = 100;
            int remaining = Iters;
            var tcs = new TaskCompletionSource();
            var workItem = new SimpleWorkItem(() =>
            {
                if (Interlocked.Decrement(ref remaining) == 0)
                {
                    tcs.TrySetResult();
                }
            });
            for (int i = 0; i < Iters; i++)
            {
                ThreadPool.UnsafeQueueUserWorkItem(workItem, preferLocal);
            }
            await tcs.Task;
            Assert.Equal(0, remaining);
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        [MemberData(nameof(OneBool))]
        public async Task UnsafeQueueUserWorkItem_IThreadPoolWorkItem_ExecutionContextNotFlowed(bool preferLocal)
        {
            var al = new AsyncLocal<int> { Value = 42 };
            var tcs = new TaskCompletionSource();
            ThreadPool.UnsafeQueueUserWorkItem(new SimpleWorkItem(() =>
            {
                Assert.Equal(0, al.Value);
                tcs.TrySetResult();
            }), preferLocal);
            await tcs.Task;
            Assert.Equal(42, al.Value);
        }

        public static IEnumerable<object[]> SingleWorkerLocalBurstData()
        {
            foreach (bool usePerCoreQueue in new[] { false, true })
            {
                foreach (int itemCount in new[]
                {
                    PerCoreQueueInitialSegmentLength,
                    PerCoreQueueInitialSegmentLength + 1,
                    3 * PerCoreQueueInitialSegmentLength,
                    3 * PerCoreQueueInitialSegmentLength + 1,
                })
                {
                    yield return new object[] { usePerCoreQueue, itemCount };
                }
            }
        }

        [ConditionalTheory(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported), nameof(UsePortableThreadPool))]
        [MemberData(nameof(SingleWorkerLocalBurstData))]
        public static void LocalQueueBurst_CompletesWithSingleWorker(bool usePerCoreQueue, int itemCount)
        {
            RemoteExecutor.Invoke(static countString =>
            {
                int count = int.Parse(countString, CultureInfo.InvariantCulture);
                Assert.Equal(1, Environment.ProcessorCount);
                Assert.True(ThreadPool.SetMinThreads(1, 1));
                ThreadPool.GetMaxThreads(out _, out int maxIoThreads);
                Assert.True(ThreadPool.SetMaxThreads(1, maxIoThreads));

                using CountdownEvent completed = new CountdownEvent(count);
                ThreadPool.UnsafeQueueUserWorkItem(static state =>
                {
                    for (int i = 0; i < state.Count; i++)
                    {
                        ThreadPool.UnsafeQueueUserWorkItem(static done => done.Signal(), state.Completed, preferLocal: true);
                    }
                }, (Count: count, Completed: completed), preferLocal: false);

                Assert.True(completed.Wait(UnexpectedTimeoutMilliseconds),
                    $"Completed {count - completed.CurrentCount} of {count} callbacks.");
                Assert.Equal(0, ThreadPool.PendingWorkItemCount);
            }, itemCount.ToString(CultureInfo.InvariantCulture), SingleProcessorQueueTestOptions(usePerCoreQueue)).Dispose();
        }

        [ConditionalTheory(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported), nameof(UsePortableThreadPool))]
        [MemberData(nameof(SingleWorkerLocalBurstData))]
        public static void LocalQueueBurst_TaskWaitInlinesWithSingleWorker(bool usePerCoreQueue, int itemCount)
        {
            RemoteExecutor.Invoke(static countString =>
            {
                int count = int.Parse(countString, CultureInfo.InvariantCulture);
                Assert.Equal(1, Environment.ProcessorCount);
                Assert.True(ThreadPool.SetMinThreads(1, 1));
                ThreadPool.GetMaxThreads(out _, out int maxIoThreads);
                Assert.True(ThreadPool.SetMaxThreads(1, maxIoThreads));

                using CountdownEvent waited = new CountdownEvent(count);
                ThreadPool.UnsafeQueueUserWorkItem(static state =>
                {
                    Task[] tasks = new Task[state.Count];
                    for (int i = 0; i < tasks.Length; i++)
                    {
                        tasks[i] = Task.Run(static () => { });
                    }

                    // The only worker is waiting, so a task can only complete if the wait inlines it. Starting with the
                    // oldest task covers tasks in older segments of the local queue.
                    foreach (Task task in tasks)
                    {
                        task.Wait();
                        state.Waited.Signal();
                    }
                }, (Count: count, Waited: waited), preferLocal: false);

                Assert.True(waited.Wait(UnexpectedTimeoutMilliseconds),
                    $"Waited for {count - waited.CurrentCount} of {count} tasks.");
            }, itemCount.ToString(CultureInfo.InvariantCulture), SingleProcessorQueueTestOptions(usePerCoreQueue)).Dispose();
        }

        [ConditionalTheory(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupportedAndNotNativeAot))]
        [MemberData(nameof(TwoBools))]
        public static void PerCoreWorkQueue_DequeueTracksInFlightLocalEnqueue(bool enqueueAdvanced, bool emptyStart)
        {
            RemoteExecutor.Invoke(static (advancedString, emptyStartString) =>
            {
                const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                const int Change = 2;
                Type queueType = typeof(ThreadPool).Assembly.GetType("System.Threading.PerCoreThreadPoolWorkQueue", throwOnError: true)!;
                object queue = Activator.CreateInstance(queueType)!;
                object localQueue = queueType.GetMethod("GetOrAddWorkStealingQueue", Flags)!.Invoke(queue, null)!;
                object segment = localQueue.GetType().GetField("_enqSegment", Flags)!.GetValue(localQueue)!;
                Type segmentType = segment.GetType();
                Array slots = (Array)segmentType.GetField("_slots", Flags)!.GetValue(segment)!;
                FieldInfo sequenceNumber = slots.GetValue(0)!.GetType().GetField("SequenceNumber", Flags)!;

                if (bool.Parse(emptyStartString))
                {
                    object slot = slots.GetValue(0)!;
                    sequenceNumber.SetValue(slot, Change);
                    slots.SetValue(slot, 0);
                }
                else
                {
                    object previousSlot = slots.GetValue(slots.Length - 1)!;
                    sequenceNumber.SetValue(previousSlot, slots.Length - 1 + Change);
                    slots.SetValue(previousSlot, slots.Length - 1);
                }

                if (bool.Parse(advancedString))
                {
                    object slot = slots.GetValue(0)!;
                    sequenceNumber.SetValue(slot, Change);
                    slots.SetValue(slot, 0);
                    FieldInfo endsField = segmentType.GetField("_queueEnds", Flags)!;
                    object ends = endsField.GetValue(segment)!;
                    ends.GetType().GetField("Enqueue", Flags)!.SetValue(ends, 1);
                    endsField.SetValue(segment, ends);
                }

                object?[] arguments = { null, false, false };
                Assert.Null(queueType.GetMethod("Dequeue", Flags)!.Invoke(queue, arguments));
                Assert.True((bool)arguments[2]!);
            }, enqueueAdvanced.ToString(), emptyStart.ToString(), SingleProcessorQueueTestOptions(usePerCoreQueue: false)).Dispose();
        }

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupportedAndNotNativeAot))]
        public static void PerCoreWorkQueue_DequeueFindsLocalItemDespiteStaleEnqueue()
        {
            RemoteExecutor.Invoke(static () =>
            {
                const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                const int Full = 1;
                Type queueType = typeof(ThreadPool).Assembly.GetType("System.Threading.PerCoreThreadPoolWorkQueue", throwOnError: true)!;
                object queue = Activator.CreateInstance(queueType)!;
                object localQueue = queueType.GetMethod("GetOrAddWorkStealingQueue", Flags)!.Invoke(queue, null)!;
                object segment = localQueue.GetType().GetField("_enqSegment", Flags)!.GetValue(localQueue)!;
                Array slots = (Array)segment.GetType().GetField("_slots", Flags)!.GetValue(segment)!;

                // A thief can read Enqueue before an enqueue into the empty segment advances it, and read the previous
                // slot after the enqueue has published the item and unlocked that slot. Simulate that view: the item is
                // published and the previous slot is unlocked, but Enqueue still equals Dequeue.
                object item = new object();
                object slot = slots.GetValue(0)!;
                slot.GetType().GetField("Item", Flags)!.SetValue(slot, item);
                slot.GetType().GetField("SequenceNumber", Flags)!.SetValue(slot, Full);
                slots.SetValue(slot, 0);

                object?[] arguments = { null, false, false };
                Assert.Same(item, queueType.GetMethod("Dequeue", Flags)!.Invoke(queue, arguments));
            }, SingleProcessorQueueTestOptions(usePerCoreQueue: false)).Dispose();
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported), nameof(PlatformDetection.IsNotNativeAot))]
        [MemberData(nameof(TwoBools))]
        public static void PerCoreWorkQueue_TryRemoveScansPastConcurrentReservations(bool enqueueAdvanced, bool headBeingStolen)
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const int Change = 2;
            const int Dequeue = 4;

            object queue = CreatePerCoreWorkStealingQueue();
            Type queueType = queue.GetType();
            MethodInfo enqueue = queueType.GetMethod("Enqueue", Flags)!;
            MethodInfo tryRemove = queueType.GetMethod("TryRemove", Flags)!;

            Task headTask = new Task(static () => { });
            Task target = new Task(static () => { });
            Task newer = new Task(static () => { });
            enqueue.Invoke(queue, new object[] { headTask, false });
            enqueue.Invoke(queue, new object[] { target, false });
            enqueue.Invoke(queue, new object[] { newer, false });

            object segment = queueType.GetField("_enqSegment", Flags)!.GetValue(queue)!;
            Type segmentType = segment.GetType();
            Array slots = (Array)segmentType.GetField("_slots", Flags)!.GetValue(segment)!;
            FieldInfo sequenceNumber = slots.GetValue(0)!.GetType().GetField("SequenceNumber", Flags)!;

            if (headBeingStolen)
            {
                object headSlot = slots.GetValue(0)!;
                sequenceNumber.SetValue(headSlot, Dequeue);
                slots.SetValue(headSlot, 0);
            }

            // Simulate a concurrent TryEnqueue at position 3 holding prevSlot (slot 2, which is Full with SequenceNumber == 3)
            // in Full + Change (SequenceNumber == 5, so SequenceNumber - 2 == 3).
            object prevSlot = slots.GetValue(2)!;
            sequenceNumber.SetValue(prevSlot, 3 + Change);
            slots.SetValue(prevSlot, 2);

            if (enqueueAdvanced)
            {
                object currentSlot = slots.GetValue(3)!;
                sequenceNumber.SetValue(currentSlot, 3 + Change);
                slots.SetValue(currentSlot, 3);

                FieldInfo endsField = segmentType.GetField("_queueEnds", Flags)!;
                object ends = endsField.GetValue(segment)!;
                ends.GetType().GetField("Enqueue", Flags)!.SetValue(ends, 4);
                endsField.SetValue(segment, ends);
            }

            Assert.True((bool)tryRemove.Invoke(queue, new object[] { target })!);
            Assert.False((bool)tryRemove.Invoke(queue, new object[] { target })!);
            if (headBeingStolen)
            {
                Assert.False((bool)tryRemove.Invoke(queue, new object[] { headTask })!);
            }
            Assert.Same(newer, slots.GetValue(2)!.GetType().GetField("Item", Flags)!.GetValue(slots.GetValue(2)!));
        }

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported), nameof(PlatformDetection.IsNotNativeAot))]
        public static void PerCoreWorkQueue_TryPopWaitsForInFlightLocalEnqueue()
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const int Change = 2;

            object queue = CreatePerCoreWorkStealingQueue();
            Type queueType = queue.GetType();
            MethodInfo enqueue = queueType.GetMethod("Enqueue", Flags)!;
            MethodInfo tryPop = queueType.GetMethod("TryPop", Flags)!;

            object first = new object();
            object second = new object();
            enqueue.Invoke(queue, new object[] { first, false });
            enqueue.Invoke(queue, new object[] { second, false });

            object segment = queueType.GetField("_enqSegment", Flags)!.GetValue(queue)!;
            Array slots = (Array)segment.GetType().GetField("_slots", Flags)!.GetValue(segment)!;
            FieldInfo sequenceNumber = slots.GetValue(1)!.GetType().GetField("SequenceNumber", Flags)!;

            // Simulate a concurrent TryEnqueue at position 2 holding prevSlot (slot 1) in Full + Change.
            object prevSlot = slots.GetValue(1)!;
            sequenceNumber.SetValue(prevSlot, 2 + Change);
            slots.SetValue(prevSlot, 1);

            using ManualResetEventSlim started = new ManualResetEventSlim();
            using ManualResetEventSlim completed = new ManualResetEventSlim();
            object? popped = null;

            Thread popper = ThreadTestHelpers.CreateGuardedThread(out Action waitForPopper, () =>
            {
                started.Set();
                popped = tryPop.Invoke(queue, null);
                completed.Set();
            });
            popper.IsBackground = true;
            popper.Start();

            try
            {
                started.CheckedWait();
                Assert.False(completed.Wait(ExpectedTimeoutMilliseconds));
            }
            finally
            {
                // Make sure the updated SequenceNumber is published to the spinning popper thread.
                prevSlot = slots.GetValue(1)!;
                sequenceNumber.SetValue(prevSlot, 2);
                slots.SetValue(prevSlot, 1);
                Interlocked.MemoryBarrier();
                waitForPopper();
            }

            Assert.Same(second, popped);
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported), nameof(PlatformDetection.IsNotNativeAot))]
        [MemberData(nameof(OneBool))]
        public static void PerCoreWorkQueue_TryRemoveFindsItemInLinkedUnpublishedSegment(bool olderDequeueSegment)
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            object queue = CreatePerCoreWorkStealingQueue();
            object thiefLocalQueue = CreatePerCoreWorkStealingQueue();
            Type queueType = queue.GetType();
            FieldInfo enqueueSegmentField = queueType.GetField("_enqSegment", Flags)!;
            FieldInfo dequeueSegmentField = queueType.GetField("_deqSegment", Flags)!;
            MethodInfo enqueue = queueType.GetMethod("Enqueue", Flags)!;
            MethodInfo tryRemove = queueType.GetMethod("TryRemove", Flags)!;
            MethodInfo trySteal = queueType.GetMethod("TrySteal", Flags)!;

            // Keep thiefLocalQueue nonempty so steals take one item at a time.
            enqueue.Invoke(thiefLocalQueue, new object[] { new object(), false });

            int fillerCount = olderDequeueSegment
                ? 3 * PerCoreQueueInitialSegmentLength + 1
                : PerCoreQueueInitialSegmentLength + 1;
            object[] fillers = new object[fillerCount];
            for (int i = 0; i < fillers.Length; i++)
            {
                fillers[i] = new object();
                enqueue.Invoke(queue, new object[] { fillers[i], false });
            }

            object firstSegment = dequeueSegmentField.GetValue(queue)!;
            FieldInfo nextSegmentField = firstSegment.GetType().GetField("_nextSegment", Flags)!;
            object unpublishedPredecessor = olderDequeueSegment
                ? nextSegmentField.GetValue(firstSegment)!
                : firstSegment;
            Assert.NotNull(nextSegmentField.GetValue(unpublishedPredecessor));

            // Simulate a grower paused in EnsureNextSegment after linking _nextSegment and before updating _enqSegment.
            enqueueSegmentField.SetValue(queue, unpublishedPredecessor);

            Task target = new Task(static () => { });
            enqueue.Invoke(queue, new object[] { target, false });
            Assert.Same(unpublishedPredecessor, enqueueSegmentField.GetValue(queue));

            Assert.True((bool)tryRemove.Invoke(queue, new object[] { target })!);
            Assert.False((bool)tryRemove.Invoke(queue, new object[] { target })!);

            object?[] stealArgs = { null, 0, thiefLocalQueue, false };
            foreach (object expected in fillers)
            {
                stealArgs[2] = thiefLocalQueue;
                stealArgs[3] = false;
                Assert.Same(expected, trySteal.Invoke(queue, stealArgs));
            }

            stealArgs[2] = thiefLocalQueue;
            stealArgs[3] = false;
            Assert.Null(trySteal.Invoke(queue, stealArgs));
        }

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported), nameof(PlatformDetection.IsNotNativeAot))]
        public static void PerCoreWorkQueue_TryEnqueueWaitsForInFlightMoveBeforeEmptyStart()
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const int Dequeue = 4;

            FieldInfo localQueueIdxField = typeof(ThreadPool).Assembly
                .GetType("System.Threading.PerCoreThreadPoolWorkQueue", throwOnError: true)!
                .GetField("t_localQueueIdx", Flags)!;
            object savedLocalQueueIdx = localQueueIdxField.GetValue(null)!;
            try
            {
                object queue = CreatePerCoreWorkStealingQueue();
                object thiefLocalQueue = CreatePerCoreWorkStealingQueue();
                Type queueType = queue.GetType();
                MethodInfo enqueue = queueType.GetMethod("Enqueue", Flags)!;
                MethodInfo tryPop = queueType.GetMethod("TryPop", Flags)!;
                MethodInfo trySteal = queueType.GetMethod("TrySteal", Flags)!;
                enqueue.Invoke(thiefLocalQueue, new object[] { new object(), false });

                object first = new object();
                object second = new object();
                enqueue.Invoke(queue, new object[] { first, false });
                enqueue.Invoke(queue, new object[] { second, false });

                object segment = queueType.GetField("_enqSegment", Flags)!.GetValue(queue)!;
                Type segmentType = segment.GetType();
                Array slots = (Array)segmentType.GetField("_slots", Flags)!.GetValue(segment)!;
                FieldInfo itemField = slots.GetValue(0)!.GetType().GetField("Item", Flags)!;
                FieldInfo sequenceField = slots.GetValue(0)!.GetType().GetField("SequenceNumber", Flags)!;
                FieldInfo endsField = segmentType.GetField("_queueEnds", Flags)!;

                // Simulate a bulk move from this segment that claimed slot 0 (Dequeue) and slot 1 (next-gen empty)
                // before advancing _queueEnds.Dequeue from 0 to 2, while _queueEnds.Enqueue is 2.
                object slot0 = slots.GetValue(0)!;
                itemField.SetValue(slot0, null);
                sequenceField.SetValue(slot0, Dequeue);
                slots.SetValue(slot0, 0);

                object slot1 = slots.GetValue(1)!;
                itemField.SetValue(slot1, null);
                sequenceField.SetValue(slot1, 1 + PerCoreQueueInitialSegmentLength);
                slots.SetValue(slot1, 1);

                object third = new object();
                using ManualResetEventSlim started = new ManualResetEventSlim();
                using ManualResetEventSlim completed = new ManualResetEventSlim();

                Thread producer = ThreadTestHelpers.CreateGuardedThread(out Action waitForProducer, () =>
                {
                    started.Set();
                    enqueue.Invoke(queue, new object[] { third, false });
                    completed.Set();
                });
                producer.IsBackground = true;
                producer.Start();

                try
                {
                    started.CheckedWait();
                    Assert.False(completed.Wait(ExpectedTimeoutMilliseconds));

                    // Empty-start enqueue must never modify the empty predecessor slot (slot 1).
                    Assert.Equal(1 + PerCoreQueueInitialSegmentLength, (int)sequenceField.GetValue(slots.GetValue(1)!)!);
                }
                finally
                {
                    // Finish committing the simulated move: advance only Dequeue to 2 in place (without overwriting
                    // Enqueue via a whole-struct copy) and release slot 0 to next-gen empty.
                    FieldInfo dequeueField = endsField.FieldType.GetField("Dequeue", Flags)!;
                    TypedReference endsRef = TypedReference.MakeTypedReference(segment, new[] { endsField });
                    dequeueField.SetValueDirect(endsRef, 2);

                    slot0 = slots.GetValue(0)!;
                    sequenceField.SetValue(slot0, PerCoreQueueInitialSegmentLength);
                    slots.SetValue(slot0, 0);
                    Interlocked.MemoryBarrier();
                    waitForProducer();
                }

                Assert.Equal(1 + PerCoreQueueInitialSegmentLength, (int)sequenceField.GetValue(slots.GetValue(1)!)!);
                Assert.Same(third, tryPop.Invoke(queue, null));
                Assert.Null(trySteal.Invoke(queue, new object?[] { null, 0, thiefLocalQueue, false }));
            }
            finally
            {
                localQueueIdxField.SetValue(null, savedLocalQueueIdx);
            }
        }

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported), nameof(PlatformDetection.IsNotNativeAot))]
        public static void PerCoreWorkQueue_BulkMove_HandlesCapacityAndReservationCases()
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const int Full = 1;
            const int Change = 2;

            Type parentQueueType = typeof(ThreadPool).Assembly.GetType(
                "System.Threading.PerCoreThreadPoolWorkQueue", throwOnError: true)!;
            FieldInfo localQueueIdxField = parentQueueType.GetField("t_localQueueIdx", Flags)!;
            object savedLocalQueueIdx = localQueueIdxField.GetValue(null)!;

            Type queueType = parentQueueType.GetNestedType("WorkStealingQueue", Flags)!;
            MethodInfo enqueue = queueType.GetMethod("Enqueue", Flags)!;
            MethodInfo trySteal = queueType.GetMethod("TrySteal", Flags)!;
            MethodInfo tryPop = queueType.GetMethod("TryPop", Flags)!;
            FieldInfo enqSegmentField = queueType.GetField("_enqSegment", Flags)!;

            static void SetSequence(Array slots, int position, int seq)
            {
                int index = position & (slots.Length - 1);
                object slot = slots.GetValue(index)!;
                slot.GetType().GetField("SequenceNumber", Flags)!.SetValue(slot, seq);
                slots.SetValue(slot, index);
            }

            static int GetSequence(Array slots, int position)
            {
                object slot = slots.GetValue(position & (slots.Length - 1))!;
                return (int)slot.GetType().GetField("SequenceNumber", Flags)!.GetValue(slot)!;
            }

            void VerifyCase(
                int count,
                int expectedMoved,
                int reserveSourceOffset = -1,
                int removeSourceOffset = -1,
                bool destinationBusy = false,
                bool destinationFirstSlotReserved = false,
                bool destinationMidMove = false,
                bool sameQueue = false)
            {
                object source = CreatePerCoreWorkStealingQueue();
                object sink = CreatePerCoreWorkStealingQueue();
                enqueue.Invoke(sink, new object[] { -2, false });

                // Grow source past the initial 32-slot segment (and past 64-slot if count > 64) so source is a single rich segment.
                int setupDrain = count > 64 ? 3 * PerCoreQueueInitialSegmentLength : PerCoreQueueInitialSegmentLength;
                for (int i = 0; i < setupDrain + count; i++)
                {
                    enqueue.Invoke(source, new object[] { i, false });
                }

                for (int i = 0; i < setupDrain; i++)
                {
                    Assert.Equal(i, (int)trySteal.Invoke(source, new object?[] { null, 0, sink, false })!);
                }

                object destination = sameQueue ? source : CreatePerCoreWorkStealingQueue();
                object dstSegment = enqSegmentField.GetValue(destination)!;
                Array dstSlots = (Array)dstSegment.GetType().GetField("_slots", Flags)!.GetValue(dstSegment)!;

                if (destinationBusy && !sameQueue)
                {
                    enqueue.Invoke(destination, new object[] { -1, false });
                }
                else if (destinationFirstSlotReserved)
                {
                    SetSequence(dstSlots, 0, Change);
                }
                else if (destinationMidMove)
                {
                    for (int i = 0; i < 5; i++)
                    {
                        enqueue.Invoke(destination, new object[] { -1, false });
                    }
                    SetSequence(dstSlots, 4, 4 + PerCoreQueueInitialSegmentLength);
                }

                object srcSegment = enqSegmentField.GetValue(source)!;
                Array srcSlots = (Array)srcSegment.GetType().GetField("_slots", Flags)!.GetValue(srcSegment)!;
                if (reserveSourceOffset >= 0)
                {
                    SetSequence(srcSlots, reserveSourceOffset, reserveSourceOffset + Change);
                }
                if (removeSourceOffset >= 0)
                {
                    int idx = removeSourceOffset & (srcSlots.Length - 1);
                    object slot = srcSlots.GetValue(idx)!;
                    slot.GetType().GetField("Item", Flags)!.SetValue(slot, null);
                    srcSlots.SetValue(slot, idx);
                }

                object? stolen = trySteal.Invoke(source, new object?[] { null, 0, destination, false });
                Assert.NotNull(stolen);

                if (reserveSourceOffset >= 0)
                {
                    SetSequence(srcSlots, reserveSourceOffset, reserveSourceOffset + Full);
                }

                if (destinationFirstSlotReserved)
                {
                    Assert.Equal(Change, GetSequence(dstSlots, 0));
                    SetSequence(dstSlots, 0, 0);
                }
                else if (destinationMidMove)
                {
                    Assert.Equal(4 + PerCoreQueueInitialSegmentLength, GetSequence(dstSlots, 4));
                    SetSequence(dstSlots, 4, 4 + Full);
                }
                else if (!sameQueue && !destinationBusy && expectedMoved == 0)
                {
                    Assert.Equal(0, GetSequence(dstSlots, 0));
                }

                List<int> moved = new List<int>();
                if (!sameQueue)
                {
                    while (tryPop.Invoke(destination, null) is object m)
                    {
                        int val = (int)m;
                        if (val >= 0)
                        {
                            moved.Add(val);
                        }
                    }
                }
                Assert.Equal(expectedMoved, moved.Count);

                List<int> remaining = new List<int>();
                while (tryPop.Invoke(source, null) is object r)
                {
                    remaining.Add((int)r);
                }

                List<int> all = new List<int>(moved);
                all.AddRange(remaining);
                all.Add((int)stolen!);
                if (removeSourceOffset >= 0)
                {
                    all.Add(setupDrain + removeSourceOffset);
                }
                all.Sort();

                Assert.Equal(count, all.Count);
                for (int i = 0; i < count; i++)
                {
                    Assert.Equal(setupDrain + i, all[i]);
                }
            }

            try
            {
                VerifyCase(count: 40, expectedMoved: 19);
                VerifyCase(count: 63, expectedMoved: 30);
                VerifyCase(count: 100, expectedMoved: PerCoreQueueInitialSegmentLength); // Capped at 32-slot destination capacity without wrapping
                VerifyCase(count: 40, expectedMoved: 19, removeSourceOffset: 19); // Tombstone as returned item still notifies and steals next
                VerifyCase(count: 40, expectedMoved: 0, reserveSourceOffset: 1);
                VerifyCase(count: 40, expectedMoved: 9, reserveSourceOffset: 10);
                VerifyCase(count: 40, expectedMoved: 0, destinationBusy: true);
                VerifyCase(count: 40, expectedMoved: 0, destinationFirstSlotReserved: true);
                VerifyCase(count: 40, expectedMoved: 0, destinationMidMove: true);
                VerifyCase(count: 40, expectedMoved: 0, sameQueue: true);
            }
            finally
            {
                localQueueIdxField.SetValue(null, savedLocalQueueIdx);
            }
        }

        [ConditionalTheory(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupportedAndNotNativeAot))]
        [InlineData(16, 8)]
        [InlineData(64, 8)]
        [InlineData(128, 8)]
        [InlineData(128, 1)]
        [InlineData(1, 1)]
        public static void PerCoreWorkQueue_ActiveMasksAndMayHaveItems_TransitionsCorrectly(int processorCount, int fifoQueuesPerCores)
        {
            RemoteInvokeOptions options = new RemoteInvokeOptions();
            options.StartInfo.Environment["DOTNET_PROCESSOR_COUNT"] = processorCount.ToString();
            options.StartInfo.Environment["DOTNET_ThreadPool_FifoQueuesPerCores"] = fifoQueuesPerCores.ToString();

            RemoteExecutor.Invoke(static (procStr, fifoPerCoresStr) =>
            {
                const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                int expectedWsqCount = int.Parse(procStr);
                int expectedFifoCount = expectedWsqCount / int.Parse(fifoPerCoresStr);

                Type queueType = typeof(ThreadPool).Assembly.GetType("System.Threading.PerCoreThreadPoolWorkQueue", throwOnError: true)!;
                object queue = Activator.CreateInstance(queueType)!;
                Array ffQueues = (Array)queueType.GetField("_FifoQueues", Flags)!.GetValue(queue)!;
                Array wsQueues = (Array)queueType.GetField("_WorkStealingQueues", Flags)!.GetValue(queue)!;
                Assert.Equal(expectedWsqCount, wsQueues.Length);
                Assert.Equal(expectedFifoCount, ffQueues.Length);

                object ff0 = ffQueues.GetValue(0)!;
                Type ffType = ff0.GetType();
                MethodInfo mayHaveItems = ffType.GetMethod("MayHaveItems", Flags)!;
                MethodInfo ffEnqueue = ffType.GetMethod("Enqueue", Flags)!;
                MethodInfo ffTryDequeue = ffType.GetMethod("TryDequeue", Flags)!;
                MethodInfo queueEnqueue = queueType.GetMethod("Enqueue", Flags)!;
                MethodInfo dequeue = queueType.GetMethod("Dequeue", Flags)!;

                Assert.False((bool)mayHaveItems.Invoke(ff0, null)!);

                const int ItemCountAcrossSegments = 40;
                for (int i = 0; i < ItemCountAcrossSegments; i++)
                {
                    ffEnqueue.Invoke(ff0, new object[] { i, false });
                    Assert.True((bool)mayHaveItems.Invoke(ff0, null)!);
                }

                for (int i = 0; i < ItemCountAcrossSegments; i++)
                {
                    Assert.True((bool)mayHaveItems.Invoke(ff0, null)!);
                    object?[] args = { false };
                    Assert.Equal(i, ffTryDequeue.Invoke(ff0, args));
                }

                Assert.False((bool)mayHaveItems.Invoke(ff0, null)!);

                FieldInfo activeMasksField = queueType.GetField("_activeMasks", Flags)!;
                FieldInfo fifoMaskField = activeMasksField.FieldType.GetField("Fifo", Flags)!;
                FieldInfo wsMaskField = activeMasksField.FieldType.GetField("Ws", Flags)!;
                MethodInfo hasActiveWs = queueType.GetMethod("HasActiveWsQueues", Flags)!;
                MethodInfo getOrAddWsq = queueType.GetMethod("GetOrAddWorkStealingQueue", Flags)!;
                MethodInfo ensureWsq = queueType.GetMethod("EnsureWorkStealingQueue", Flags)!;

                ulong ReadFifoMask() => (ulong)fifoMaskField.GetValue(activeMasksField.GetValue(queue)!)!;
                ulong ReadWsMask() => (ulong)wsMaskField.GetValue(activeMasksField.GetValue(queue)!)!;

                if (ffQueues.Length > 4)
                {
                    Assert.Equal(0UL, ReadFifoMask());
                    Task globalItem = new Task(static () => { });
                    queueEnqueue.Invoke(queue, new object[] { globalItem, true });
                    Assert.NotEqual(0UL, ReadFifoMask());
                    Assert.Same(globalItem, dequeue.Invoke(queue, new object?[] { null, false, false }));

                    for (int i = 0; i < 256 && ReadFifoMask() != 0; i++)
                    {
                        Assert.Null(dequeue.Invoke(queue, new object?[] { null, false, false }));
                    }

                    Assert.Equal(0UL, ReadFifoMask());
                }

                Assert.Equal(0UL, ReadWsMask());
                Assert.False((bool)hasActiveWs.Invoke(queue, null)!);

                object wsQueue = getOrAddWsq.Invoke(queue, null)!;
                MethodInfo wsEnqueue = wsQueue.GetType().GetMethod("Enqueue", Flags)!;
                Assert.NotEqual(0UL, ReadWsMask());
                Assert.True((bool)hasActiveWs.Invoke(queue, null)!);

                object firstWsItem = new object();
                wsEnqueue.Invoke(wsQueue, new object[] { firstWsItem, false });
                Assert.Same(firstWsItem, dequeue.Invoke(queue, new object?[] { null, false, false }));

                for (int i = 0; i < 256 && ReadWsMask() != 0; i++)
                {
                    Assert.Null(dequeue.Invoke(queue, new object?[] { null, false, false }));
                }

                Assert.Equal(0UL, ReadWsMask());
                Assert.False((bool)hasActiveWs.Invoke(queue, null)!);

                FieldInfo workerLocalsField = queueType.GetField("t_workerLocals", Flags)!;
                Type workerLocalsType = queueType.GetNestedType("WorkerThreadLocals", Flags)!;
                object? savedLocals = workerLocalsField.GetValue(null);
                object locals = Activator.CreateInstance(workerLocalsType)!;
                workerLocalsField.SetValue(null, locals);
                try
                {
                    if (wsQueues.Length > 64)
                    {
                        // Queues 0 and 64 share bit 0; scavenging must not clear bit 0 while queue 64 holds an item.
                        ensureWsq.Invoke(queue, new object[] { 0 });
                        object wsQueue64 = ensureWsq.Invoke(queue, new object[] { 64 })!;
                        object sharedBucketItem = new object();
                        wsEnqueue.Invoke(wsQueue64, new object[] { sharedBucketItem, false });
                        Assert.Equal(1UL, ReadWsMask());

                        for (int i = 0; i < 64; i++)
                        {
                            Task fifoItem = new Task(static () => { });
                            queueEnqueue.Invoke(queue, new object[] { fifoItem, true });
                            Assert.Same(fifoItem, dequeue.Invoke(queue, new object?[] { locals, false, false }));
                        }

                        Assert.Equal(1UL, ReadWsMask());
                        Assert.Same(sharedBucketItem, dequeue.Invoke(queue, new object?[] { locals, false, false }));

                        for (int i = 0; i < 64; i++)
                        {
                            Task fifoItem = new Task(static () => { });
                            queueEnqueue.Invoke(queue, new object[] { fifoItem, true });
                            Assert.Same(fifoItem, dequeue.Invoke(queue, new object?[] { locals, false, false }));
                        }

                        Assert.Equal(0UL, ReadWsMask());
                    }
                    else if (ffQueues.Length > 1)
                    {
                        // A lone FIFO queue is dequeued without scavenging WS bits.
                        getOrAddWsq.Invoke(queue, null);
                        Assert.NotEqual(0UL, ReadWsMask());

                        for (int i = 0; i < 64; i++)
                        {
                            Task fifoItem = new Task(static () => { });
                            queueEnqueue.Invoke(queue, new object[] { fifoItem, true });
                            Assert.Same(fifoItem, dequeue.Invoke(queue, new object?[] { locals, false, false }));
                        }

                        Assert.Equal(0UL, ReadWsMask());
                    }
                }
                finally
                {
                    workerLocalsField.SetValue(null, savedLocals);
                }

                wsQueue = getOrAddWsq.Invoke(queue, null)!;
                object secondWsItem = new object();
                wsEnqueue.Invoke(wsQueue, new object[] { secondWsItem, false });
                Assert.NotEqual(0UL, ReadWsMask());
                Assert.Same(secondWsItem, dequeue.Invoke(queue, new object?[] { null, false, false }));
            }, processorCount.ToString(), fifoQueuesPerCores.ToString(), options).Dispose();
        }

        [ConditionalTheory(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupportedAndNotNativeAot))]
        [InlineData(false)]
        [InlineData(true)]
        public static void PerCoreWorkQueue_LoneItemDetection_TracksSingleAndMultiEnqueues(bool useFifo)
        {
            RemoteExecutor.Invoke(static useFifoString =>
            {
                const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type queueType = typeof(ThreadPool).Assembly.GetType("System.Threading.PerCoreThreadPoolWorkQueue", throwOnError: true)!;
                Type loneStateType = queueType.GetNestedType("LoneItemState", Flags)!;
                object unchanged = Enum.Parse(loneStateType, "Unchanged");
                object takenByOwner = Enum.Parse(loneStateType, "TakenByOwner");
                object ownerReplaced = Enum.Parse(loneStateType, "OwnerReplaced");
                object changed = Enum.Parse(loneStateType, "Changed");
                object queue = Activator.CreateInstance(queueType)!;

                if (!bool.Parse(useFifoString))
                {
                    object wsQueue = queueType.GetMethod("GetOrAddWorkStealingQueue", Flags)!.Invoke(queue, null)!;
                    Type wsType = wsQueue.GetType();
                    MethodInfo enqueueFromWorker = wsType.GetMethod("Enqueue", Flags)!;
                    MethodInfo tryPop = wsType.GetMethod("TryPop", Flags)!;
                    MethodInfo peekLone = wsType.GetMethod("PeekLoneItem", Flags)!;
                    MethodInfo checkLone = wsType.GetMethod("CheckLoneItem", Flags)!;

                    object nonSingle = new object();
                    enqueueFromWorker.Invoke(wsQueue, new object[] { nonSingle, false });
                    object?[] peekArgs = { null, 0, 0u };
                    Assert.Null(peekLone.Invoke(wsQueue, peekArgs));
                    Assert.Same(nonSingle, tryPop.Invoke(wsQueue, null));

                    object item1 = new object();
                    enqueueFromWorker.Invoke(wsQueue, new object[] { item1, true });
                    peekArgs = new object?[] { null, 0, 0u };
                    Assert.Same(item1, peekLone.Invoke(wsQueue, peekArgs));
                    object seg1 = peekArgs[0]!;
                    int pos1 = (int)peekArgs[1]!;
                    uint epoch1 = (uint)peekArgs[2]!;
                    Assert.Equal(unchanged, checkLone.Invoke(wsQueue, new object[] { seg1, pos1, epoch1, item1 }));

                    Assert.Same(item1, tryPop.Invoke(wsQueue, null));
                    Assert.Equal(takenByOwner, checkLone.Invoke(wsQueue, new object[] { seg1, pos1, epoch1, item1 }));

                    object item2 = new object();
                    enqueueFromWorker.Invoke(wsQueue, new object[] { item2, true });
                    Assert.Equal(takenByOwner, checkLone.Invoke(wsQueue, new object[] { seg1, pos1, epoch1, item1 }));

                    object item3 = new object();
                    enqueueFromWorker.Invoke(wsQueue, new object[] { item3, false });
                    Assert.Equal(ownerReplaced, checkLone.Invoke(wsQueue, new object[] { seg1, pos1, epoch1, item1 }));
                    Assert.Same(item3, tryPop.Invoke(wsQueue, null));
                    Assert.Same(item2, tryPop.Invoke(wsQueue, null));

                    object item4 = new object();
                    enqueueFromWorker.Invoke(wsQueue, new object[] { item4, true });
                    peekArgs = new object?[] { null, 0, 0u };
                    Assert.Same(item4, peekLone.Invoke(wsQueue, peekArgs));
                    object item5 = new object();
                    enqueueFromWorker.Invoke(wsQueue, new object[] { item5, false });
                    Assert.Equal(changed, checkLone.Invoke(wsQueue, new object[] { peekArgs[0]!, peekArgs[1]!, peekArgs[2]!, item4 }));
                    Assert.Same(item5, tryPop.Invoke(wsQueue, null));
                    Assert.Same(item4, tryPop.Invoke(wsQueue, null));
                }
                else
                {
                    Array ffQueues = (Array)queueType.GetField("_FifoQueues", Flags)!.GetValue(queue)!;
                    object ffQueue = ffQueues.GetValue(0)!;
                    Type ffType = ffQueue.GetType();
                    MethodInfo enqueueFromWorker = ffType.GetMethod("Enqueue", Flags)!;
                    MethodInfo tryDequeue = ffType.GetMethod("TryDequeue", Flags)!;
                    MethodInfo peekLone = ffType.GetMethod("PeekLoneWorkerItem", Flags)!;
                    MethodInfo checkLone = ffType.GetMethod("CheckLoneItem", Flags)!;

                    object nonSingle = new object();
                    enqueueFromWorker.Invoke(ffQueue, new object[] { nonSingle, false });
                    object?[] peekArgs = { null, 0 };
                    Assert.Null(peekLone.Invoke(ffQueue, peekArgs));
                    Assert.Same(nonSingle, tryDequeue.Invoke(ffQueue, new object[] { false }));

                    object item1 = new object();
                    enqueueFromWorker.Invoke(ffQueue, new object[] { item1, true });
                    peekArgs = new object?[] { null, 0 };
                    object? peeked = peekLone.Invoke(ffQueue, peekArgs);
                    if (IntPtr.Size < 8)
                    {
                        Assert.Null(peeked);
                        Assert.Same(item1, tryDequeue.Invoke(ffQueue, new object[] { false }));
                        return;
                    }

                    Assert.Same(item1, peeked);
                    object seg1 = peekArgs[0]!;
                    int pos1 = (int)peekArgs[1]!;
                    Assert.Equal(unchanged, checkLone.Invoke(ffQueue, new object[] { seg1, pos1, item1 }));

                    object item2 = new object();
                    enqueueFromWorker.Invoke(ffQueue, new object[] { item2, false });
                    Assert.Equal(changed, checkLone.Invoke(ffQueue, new object[] { seg1, pos1, item1 }));
                    Assert.Same(item1, tryDequeue.Invoke(ffQueue, new object[] { false }));
                    Assert.Same(item2, tryDequeue.Invoke(ffQueue, new object[] { false }));

                    object item3 = new object();
                    enqueueFromWorker.Invoke(ffQueue, new object[] { item3, true });
                    peekArgs = new object?[] { null, 0 };
                    Assert.Same(item3, peekLone.Invoke(ffQueue, peekArgs));
                    object seg3 = peekArgs[0]!;
                    int pos3 = (int)peekArgs[1]!;
                    Assert.Same(item3, tryDequeue.Invoke(ffQueue, new object[] { false }));
                    Assert.Equal(takenByOwner, checkLone.Invoke(ffQueue, new object[] { seg3, pos3, item3 }));

                    object item4 = new object();
                    enqueueFromWorker.Invoke(ffQueue, new object[] { item4, true });
                    Assert.Equal(takenByOwner, checkLone.Invoke(ffQueue, new object[] { seg3, pos3, item3 }));
                    Assert.Same(item4, tryDequeue.Invoke(ffQueue, new object[] { false }));
                }
            }, useFifo.ToString()).Dispose();
        }

        [ConditionalTheory(typeof(ThreadPoolTests), nameof(IsPerCoreWorkQueueWaitTimeTrackingSupported))]
        [MemberData(nameof(TwoBools))]
        public static void PerCoreWorkQueue_WaitTimeTracking_FlushesBeforeBlocking(bool contended, bool flushBeforeWaiting)
        {
            RemoteInvokeOptions options = SingleProcessorQueueTestOptions(usePerCoreQueue: true);
            options.StartInfo.Environment["DOTNET_ThreadPool_UseWindowsThreadPool"] = "0";
            options.StartInfo.Environment["DOTNET_ThreadPool_TrackWorkItemWaitTimes"] = "1";

            RemoteExecutor.Invoke(static (contendedString, flushBeforeWaitingString) =>
            {
                const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                bool contended = bool.Parse(contendedString);
                bool flushBeforeWaiting = bool.Parse(flushBeforeWaitingString);
                object queue = typeof(ThreadPool).GetField("s_workQueue", Flags)!.GetValue(null)!;
                Type queueType = queue.GetType();
                Type trackingType = queueType.GetNestedType("WaitTimeTracking", Flags)!;
                Assert.True((bool)trackingType.GetField("IsEnabled", Flags)!.GetValue(null)!);
                object localQueue = queueType.GetMethod("GetOrAddWorkStealingQueue", Flags)!.Invoke(queue, null)!;
                object accumulator = localQueue.GetType().GetField("_waitTimes", Flags)!.GetValue(localQueue)!;
                FieldInfo statsField = accumulator.GetType().GetField("_stats", Flags)!;
                object stats = statsField.GetValue(accumulator)!;
                FieldInfo lockField = stats.GetType().GetField("Lock", Flags)!;

                Type poolType = typeof(ThreadPool).Assembly.GetType("System.Threading.PortableThreadPool", throwOnError: true)!;
                object pool = poolType.GetField("ThreadPoolInstance", Flags)!.GetValue(null)!;
                Type gateType = poolType.GetNestedType("GateThread", Flags)!;
                FieldInfo separatedField = poolType.GetField("_separated", Flags)!;
                FieldInfo gateStateField = separatedField.FieldType.GetField("gateThreadRunningState", Flags)!;
                int idleGateState = (int)gateType.GetMethod("GetRunningStateForNumRuns", Flags)!.Invoke(null, new object[] { 0 })!;
                gateType.GetMethod("EnsureRunningSlow", Flags)!.Invoke(null, new object[] { pool });
                ThreadTestHelpers.WaitForCondition(() =>
                    (int)gateStateField.GetValue(separatedField.GetValue(pool)!)! == idleGateState);

                Type workerType = poolType.GetNestedType("WorkerThread", Flags)!;
                object workerSemaphore = workerType.GetField("s_semaphore", Flags)!.GetValue(null)!;
                Type semaphoreType = workerSemaphore.GetType();
                Action onWait = (Action)semaphoreType.GetField("_onWait", Flags)!.GetValue(workerSemaphore)!;
                FieldInfo localWaits = trackingType.GetField("t_localQueueWaits", Flags)!;
                FieldInfo globalWaits = trackingType.GetField("t_globalQueueWaits", Flags)!;
                FieldInfo countField = localWaits.FieldType.GetField("Count", Flags)!;
                MethodInfo flush = trackingType.GetMethod("Flush", Flags)!;

                using ManualResetEventSlim prepared = new ManualResetEventSlim();
                using ManualResetEventSlim startWait = new ManualResetEventSlim();
                using ManualResetEventSlim enteredWait = new ManualResetEventSlim();
                using ManualResetEventSlim flushed = new ManualResetEventSlim();
                using ManualResetEventSlim published = new ManualResetEventSlim();
                using WorkItemWaitTimeEventListener listener = new WorkItemWaitTimeEventListener(published);

                // Exercise the worker's actual pre-wait callback without changing its semaphore's counts.
                Action beforeWait = () =>
                {
                    enteredWait.Set();
                    onWait();
                    flushed.Set();
                };
                object semaphore = Activator.CreateInstance(
                    semaphoreType, Flags, binder: null, args: new object[] { beforeWait }, culture: null)!;
                MethodInfo wait = semaphoreType.GetMethod("WaitNoSpin", Flags)!;

                if (contended)
                {
                    lockField.SetValue(stats, 1);
                    statsField.SetValue(accumulator, stats);
                }

                Thread worker = ThreadTestHelpers.CreateGuardedThread(out Action waitForWorker, () =>
                {
                    Assert.Null(queueType.GetMethod("Dequeue", Flags)!.Invoke(queue, new object?[] { null, false, false }));
                    uint timestamp = (uint)trackingType.GetMethod("GetTimestamp", Flags)!.Invoke(null, null)!;
                    for (int i = 0; i < 2; i++)
                    {
                        trackingType.GetMethod("RecordLocal", Flags)!.Invoke(null, new object[] { timestamp });
                    }
                    for (int i = 0; i < 3; i++)
                    {
                        trackingType.GetMethod("RecordGlobal", Flags)!.Invoke(null, new object[] { timestamp });
                    }

                    if (flushBeforeWaiting)
                    {
                        flush.Invoke(null, new object[] { queue });
                        Assert.Equal(contended ? 2UL : 0UL, (ulong)countField.GetValue(localWaits.GetValue(null)!)!);
                        Assert.Equal(contended ? 3UL : 0UL, (ulong)countField.GetValue(globalWaits.GetValue(null)!)!);
                    }

                    prepared.Set();
                    startWait.CheckedWait();
                    Assert.False((bool)wait.Invoke(semaphore, new object[] { 1 })!);
                    Assert.Equal(0UL, (ulong)countField.GetValue(localWaits.GetValue(null)!)!);
                    Assert.Equal(0UL, (ulong)countField.GetValue(globalWaits.GetValue(null)!)!);
                });
                worker.IsBackground = true;
                worker.Start();

                try
                {
                    prepared.CheckedWait();
                    startWait.Set();
                    enteredWait.CheckedWait();
                    if (contended)
                    {
                        Assert.False(flushed.Wait(ExpectedTimeoutMilliseconds));
                    }
                }
                finally
                {
                    if (contended)
                    {
                        lockField.SetValue(stats, 0);
                        statsField.SetValue(accumulator, stats);
                    }
                    startWait.Set();
                    waitForWorker();
                }

                published.CheckedWait();
                Assert.Equal(2L, listener.LocalCount);
                Assert.Equal(3L, listener.GlobalCount);
            }, contended.ToString(), flushBeforeWaiting.ToString(), options).Dispose();
        }

        private sealed class WorkItemWaitTimeEventListener : EventListener
        {
            private readonly ManualResetEventSlim _published;

            public long LocalCount { get; private set; }
            public long GlobalCount { get; private set; }

            public WorkItemWaitTimeEventListener(ManualResetEventSlim published) => _published = published;

            protected override void OnEventSourceCreated(EventSource eventSource)
            {
                if (eventSource.Name == "System.Diagnostics.Eventing.FrameworkEventSource")
                {
                    EnableEvents(eventSource, EventLevel.Informational, (EventKeywords)0x2);
                }
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (eventData.EventName == "ThreadPoolWorkItemWaitTimes")
                {
                    LocalCount = (long)eventData.Payload![eventData.PayloadNames!.IndexOf("localCount")]!;
                    GlobalCount = (long)eventData.Payload[eventData.PayloadNames.IndexOf("globalCount")]!;
                    _published.Set();
                }
            }
        }

        private static RemoteInvokeOptions SingleProcessorQueueTestOptions(bool usePerCoreQueue)
        {
            RemoteInvokeOptions options = new RemoteInvokeOptions();
            options.StartInfo.Environment["DOTNET_PROCESSOR_COUNT"] = "1";
            options.StartInfo.Environment["DOTNET_ThreadPool_UsePerCoreWorkQueue"] = usePerCoreQueue ? "1" : "0";
            return options;
        }

        public static IEnumerable<object[]> PerCoreWorkStealingQueueRolloverData()
        {
            int[] positions =
            {
                0,
                int.MaxValue - 3 * PerCoreQueueInitialSegmentLength,
                int.MaxValue - 3 * PerCoreQueueInitialSegmentLength + 1,
                int.MaxValue - PerCoreQueueInitialSegmentLength,
                int.MaxValue - 1,
                int.MaxValue,
                int.MinValue,
                -1,
            };

            foreach (int position in positions)
            {
                foreach (bool missedSteal in new[] { false, true })
                {
                    foreach (int itemCount in new[]
                    {
                        0,
                        1,
                        PerCoreQueueInitialSegmentLength + 1,
                        3 * PerCoreQueueInitialSegmentLength + 1,
                    })
                    {
                        yield return new object[] { position, missedSteal, itemCount };
                    }
                }
            }
        }

        [ConditionalTheory(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported), nameof(PlatformDetection.IsNotNativeAot))]
        [MemberData(nameof(PerCoreWorkStealingQueueRolloverData))]
        public static void PerCoreWorkStealingQueue_HandlesIndexRollover(int position, bool missedSteal, int itemCount)
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            object queue = CreatePerCoreWorkStealingQueue();
            object localQueue = CreatePerCoreWorkStealingQueue();
            Type queueType = queue.GetType();
            FieldInfo enqueueSegmentField = queueType.GetField("_enqSegment", Flags)!;
            FieldInfo dequeueSegmentField = queueType.GetField("_deqSegment", Flags)!;
            object initialSegment = enqueueSegmentField.GetValue(queue)!;
            InitializePerCoreQueueSegment(initialSegment, position);

            MethodInfo enqueue = queueType.GetMethod("Enqueue", Flags)!;
            MethodInfo steal = queueType.GetMethod("TrySteal", Flags)!;
            object?[] stealArguments = { null, 0, localQueue, missedSteal };
            Assert.Null(steal.Invoke(queue, stealArguments));
            Assert.Equal(missedSteal, (bool)stealArguments[3]!);

            // Keep the destination nonempty so that steals do not batch-move items there.
            enqueue.Invoke(localQueue, new object[] { new object(), false });

            object[] items = new object[itemCount];
            for (int i = 0; i < items.Length; i++)
            {
                items[i] = new object();
                enqueue.Invoke(queue, new object[] { items[i], false });
            }

            bool frozen = (bool)initialSegment.GetType().GetField("_frozenForEnqueues", Flags)!.GetValue(initialSegment)!;
            Assert.Equal(itemCount > PerCoreQueueInitialSegmentLength, frozen);
            Assert.Same(initialSegment, dequeueSegmentField.GetValue(queue));

            foreach (object item in items)
            {
                stealArguments[2] = localQueue;
                stealArguments[3] = missedSteal;
                Assert.Same(item, steal.Invoke(queue, stealArguments));
            }

            stealArguments[2] = localQueue;
            stealArguments[3] = missedSteal;
            Assert.Null(steal.Invoke(queue, stealArguments));
            Assert.Equal(missedSteal, (bool)stealArguments[3]!);
            Assert.Same(enqueueSegmentField.GetValue(queue), dequeueSegmentField.GetValue(queue));
            Assert.Equal(1, (int)queueType.GetProperty("Count", Flags)!.GetValue(localQueue)!);
        }

        private static object CreatePerCoreWorkStealingQueue()
        {
            Type queueType = typeof(ThreadPool).Assembly.GetType(
                "System.Threading.PerCoreThreadPoolWorkQueue+WorkStealingQueue", throwOnError: true)!;

            return Activator.CreateInstance(
                queueType, BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: new object[] { 0 }, culture: null)!;
        }

        private static void InitializePerCoreQueueSegment(object segment, int position)
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type segmentType = segment.GetType();
            FieldInfo endsField = segmentType.GetField("_queueEnds", Flags)!;
            object ends = endsField.GetValue(segment)!;
            ends.GetType().GetField("Dequeue", Flags)!.SetValue(ends, position);
            ends.GetType().GetField("Enqueue", Flags)!.SetValue(ends, position);
            endsField.SetValue(segment, ends);

            Array slots = (Array)segmentType.GetField("_slots", Flags)!.GetValue(segment)!;
            Assert.Equal(PerCoreQueueInitialSegmentLength, slots.Length);
            for (int i = 0; i < slots.Length; i++)
            {
                object slot = slots.GetValue(i)!;
                int sequenceNumber = unchecked(position + ((i - position) & (slots.Length - 1)));
                slot.GetType().GetField("SequenceNumber", Flags)!.SetValue(slot, sequenceNumber);
                slots.SetValue(slot, i);
            }
        }

        private sealed class SimpleWorkItem : IThreadPoolWorkItem
        {
            private readonly Action _action;
            public SimpleWorkItem(Action action) => _action = action;
            public void Execute() => _action();
        }

        private sealed class InvalidWorkItemAndTask : Task, IThreadPoolWorkItem
        {
            public InvalidWorkItemAndTask(Action action) : base(action) { }
            public void Execute() { }
        }

        public static bool IsMetricsTestSupported => Environment.ProcessorCount >= 3 && IsThreadingAndRemoteExecutorSupported;

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsMetricsTestSupported))]
        public void MetricsTest()
        {
            RemoteExecutor.Invoke(() =>
            {
                int processorCount = Environment.ProcessorCount;
                if (processorCount <= 2)
                {
                    return;
                }

                bool waitForWorkStart = false;
                var workStarted = new AutoResetEvent(false);
                var localWorkScheduled = new AutoResetEvent(false);
                bool completeWork = false;
                int queuedWorkCount = 0;
                var allWorkCompleted = new ManualResetEvent(false);
                Exception backgroundEx = null;
                Action work = () =>
                {
                    if (waitForWorkStart)
                    {
                        workStarted.Set();
                    }
                    try
                    {
                        // Blocking can affect thread pool thread injection heuristics, so don't block, pretend like a
                        // long-running CPU-bound work item
                        ThreadTestHelpers.WaitForConditionWithoutRelinquishingTimeSlice(
                                () => Interlocked.CompareExchange(ref completeWork, false, false));
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref backgroundEx, ex, null);
                    }
                    finally
                    {
                        if (Interlocked.Decrement(ref queuedWorkCount) == 0)
                        {
                            allWorkCompleted.Set();
                        }
                    }
                };
                WaitCallback threadPoolGlobalWork = data => work();
                Action<object> threadPoolLocalWork = data => work();
                WaitCallback scheduleThreadPoolLocalWork = data =>
                {
                    try
                    {
                        int n = (int)data;
                        for (int i = 0; i < n; ++i)
                        {
                            ThreadPool.QueueUserWorkItem(threadPoolLocalWork, null, preferLocal: true);
                            if (waitForWorkStart)
                            {
                                workStarted.CheckedWait();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref backgroundEx, ex, null);
                    }
                    finally
                    {
                        localWorkScheduled.Set();
                    }
                };

                var signaledEvent = new ManualResetEvent(true);
                var timers = new List<Timer>();
                int totalWorkCountToQueue = 0;
                Action scheduleWork = () =>
                {
                    Assert.True(queuedWorkCount < totalWorkCountToQueue);

                    int workCount = (totalWorkCountToQueue - queuedWorkCount) / 2;
                    if (workCount > 0)
                    {
                        queuedWorkCount += workCount;
                        ThreadPool.QueueUserWorkItem(scheduleThreadPoolLocalWork, workCount);
                        localWorkScheduled.CheckedWait();
                    }

                    for (; queuedWorkCount < totalWorkCountToQueue; ++queuedWorkCount)
                    {
                        ThreadPool.QueueUserWorkItem(threadPoolGlobalWork);
                        if (waitForWorkStart)
                        {
                            workStarted.CheckedWait();
                        }
                    }
                };

                Interlocked.MemoryBarrierProcessWide(); // get a reasonably accurate value for the following
                long initialCompletedWorkItemCount = ThreadPool.CompletedWorkItemCount;

                try
                {
                    // Schedule some simultaneous work that would all be scheduled and verify the thread count
                    totalWorkCountToQueue = processorCount - 2;
                    Assert.True(totalWorkCountToQueue >= 1);
                    waitForWorkStart = true;
                    scheduleWork();
                    int threadCountLowerBound = UsePortableThreadPool ? totalWorkCountToQueue : 1;
                    Assert.True(ThreadPool.ThreadCount >= threadCountLowerBound);

                    int runningWorkItemCount = queuedWorkCount;

                    // Schedule more work that would not all be scheduled and roughly verify the pending work item count
                    totalWorkCountToQueue = processorCount * 64;
                    waitForWorkStart = false;
                    scheduleWork();
                    int minExpectedPendingWorkCount = Math.Max(1, queuedWorkCount - runningWorkItemCount * 8);
                    ThreadTestHelpers.WaitForCondition(() => ThreadPool.PendingWorkItemCount >= minExpectedPendingWorkCount);
                }
                finally
                {
                    // Complete the work
                    Interlocked.Exchange(ref completeWork, true);
                }

                // Wait for work items to exit, for counting
                allWorkCompleted.CheckedWait();
                backgroundEx = Interlocked.CompareExchange(ref backgroundEx, null, null);
                if (backgroundEx != null)
                {
                    throw new AggregateException(backgroundEx);
                }

                // Verify the completed work item count
                ThreadTestHelpers.WaitForCondition(() =>
                {
                    Interlocked.MemoryBarrierProcessWide(); // get a reasonably accurate value for the following
                    return ThreadPool.CompletedWorkItemCount - initialCompletedWorkItemCount >= totalWorkCountToQueue;
                });
            }).Dispose();
        }

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        public static void RunProcessorCountItemsInParallel()
        {
            int processorCount = Environment.ProcessorCount;
            AutoResetEvent allWorkItemsStarted = new AutoResetEvent(false);
            int startedWorkItemCount = 0;
            WaitCallback workItem = _ =>
            {
                if (Interlocked.Increment(ref startedWorkItemCount) == processorCount)
                {
                    allWorkItemsStarted.Set();
                }
            };

            // Run the test twice to make sure we can reuse the threads.
            for (int j = 0; j < 2; ++j)
            {
                for (int i = 0; i < processorCount; ++i)
                {
                    ThreadPool.QueueUserWorkItem(workItem);
                }

                allWorkItemsStarted.CheckedWait();
                Interlocked.Exchange(ref startedWorkItemCount, 0);
            }
        }

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        public static void ThreadPoolCanPickUpOneOrMoreWorkItemsWhenThreadIsAvailable()
        {
            int processorCount = Environment.ProcessorCount;
            AutoResetEvent allBlockingWorkItemsStarted = new AutoResetEvent(false);
            AutoResetEvent allTestWorkItemsStarted = new AutoResetEvent(false);
            ManualResetEvent unblockWorkItems = new ManualResetEvent(false);
            int startedBlockingWorkItemCount = 0;
            int startedTestWorkItemCount = 0;
            WaitCallback blockingWorkItem = _ =>
            {
                if (Interlocked.Increment(ref startedBlockingWorkItemCount) == processorCount - 1)
                {
                    allBlockingWorkItemsStarted.Set();
                }
                unblockWorkItems.CheckedWait();
            };
            WaitCallback testWorkItem = _ =>
            {
                if (Interlocked.Increment(ref startedTestWorkItemCount) == processorCount)
                {
                    allTestWorkItemsStarted.Set();
                }
            };

            for (int i = 0; i < processorCount - 1; ++i)
            {
                ThreadPool.QueueUserWorkItem(blockingWorkItem);
            }

            if (processorCount > 1)
                allBlockingWorkItemsStarted.CheckedWait();

            for (int i = 0; i < processorCount; ++i)
            {
                ThreadPool.QueueUserWorkItem(testWorkItem);
            }

            allTestWorkItemsStarted.CheckedWait();
            unblockWorkItems.Set();
        }

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        public static void RunMoreThanMaxWorkItemsMakesOneWorkItemWaitForStarvationDetection()
        {
            int processorCount = Environment.ProcessorCount;
            AutoResetEvent allBlockingWorkItemsStarted = new AutoResetEvent(false);
            AutoResetEvent testWorkItemStarted = new AutoResetEvent(false);
            ManualResetEvent unblockWorkItems = new ManualResetEvent(false);
            int startedBlockingWorkItemCount = 0;
            WaitCallback blockingWorkItem = _ =>
            {
                if (Interlocked.Increment(ref startedBlockingWorkItemCount) == processorCount)
                {
                    allBlockingWorkItemsStarted.Set();
                }
                unblockWorkItems.CheckedWait();
            };

            for (int i = 0; i < processorCount; ++i)
            {
                ThreadPool.QueueUserWorkItem(blockingWorkItem);
            }

            allBlockingWorkItemsStarted.CheckedWait();
            ThreadPool.QueueUserWorkItem(_ => testWorkItemStarted.Set());
            testWorkItemStarted.CheckedWait();
            unblockWorkItems.Set();
        }

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        public static void WorkQueueDepletionTest()
        {
            ManualResetEvent done = new ManualResetEvent(false);
            int numLocalScheduled = 1;
            int numGlobalScheduled = 1;
            int numOfEachTypeToSchedule = Environment.ProcessorCount * 64;
            int numTotalCompleted = 0;
            Action<bool> workItem = null;
            workItem = preferLocal =>
            {
                int numScheduled =
                    preferLocal ? Interlocked.Increment(ref numLocalScheduled) : Interlocked.Increment(ref numGlobalScheduled);
                if (numScheduled <= numOfEachTypeToSchedule)
                {
                    ThreadPool.QueueUserWorkItem(workItem, preferLocal, preferLocal);
                    if (Interlocked.Increment(ref numScheduled) <= numOfEachTypeToSchedule)
                    {
                        ThreadPool.QueueUserWorkItem(workItem, preferLocal, preferLocal);
                    }
                }

                if (Interlocked.Increment(ref numTotalCompleted) == numOfEachTypeToSchedule * 2)
                {
                    done.Set();
                }
            };

            ThreadPool.QueueUserWorkItem(workItem, true, preferLocal: true);
            ThreadPool.QueueUserWorkItem(workItem, false, preferLocal: false);
            done.CheckedWait();
        }

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported), nameof(UsePortableThreadPool))]
        public static void WorkerThreadStateResetTest()
        {
            RemoteExecutor.Invoke(() =>
            {
                ThreadPool.GetMinThreads(out int minw, out int minc);
                ThreadPool.GetMaxThreads(out int maxw, out int maxc);
                try
                {
                    // Use maximum one worker thread to have all work items below run on the same thread
                    Assert.True(ThreadPool.SetMinThreads(1, minc));
                    Assert.True(ThreadPool.SetMaxThreads(1, maxc));

                    var done = new AutoResetEvent(false);
                    string failureMessage = string.Empty;
                    WaitCallback setNameWorkItem = null;
                    WaitCallback verifyNameWorkItem = null;
                    WaitCallback setIsBackgroundWorkItem = null;
                    WaitCallback verifyIsBackgroundWorkItem = null;
                    WaitCallback setPriorityWorkItem = null;
                    WaitCallback verifyPriorityWorkItem = null;

                    setNameWorkItem = _ =>
                    {
                        Thread.CurrentThread.Name = nameof(WorkerThreadStateResetTest);
                        ThreadPool.QueueUserWorkItem(verifyNameWorkItem);
                    };

                    verifyNameWorkItem = _ =>
                    {
                        Thread currentThread = Thread.CurrentThread;
                        if (currentThread.Name == nameof(WorkerThreadStateResetTest))
                        {
                            failureMessage += $"Name was not reset: {currentThread.Name}{Environment.NewLine}";
                        }
                        ThreadPool.QueueUserWorkItem(setIsBackgroundWorkItem);
                    };

                    setIsBackgroundWorkItem = _ =>
                    {
                        Thread.CurrentThread.IsBackground = false;
                        ThreadPool.QueueUserWorkItem(verifyIsBackgroundWorkItem);
                    };

                    verifyIsBackgroundWorkItem = _ =>
                    {
                        Thread currentThread = Thread.CurrentThread;
                        if (!currentThread.IsBackground)
                        {
                            failureMessage += $"IsBackground was not reset: {currentThread.IsBackground}{Environment.NewLine}";
                            currentThread.IsBackground = true;
                        }
                        ThreadPool.QueueUserWorkItem(setPriorityWorkItem);
                    };

                    setPriorityWorkItem = _ =>
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
                        ThreadPool.QueueUserWorkItem(verifyPriorityWorkItem);
                    };

                    verifyPriorityWorkItem = _ =>
                    {
                        Thread currentThread = Thread.CurrentThread;
                        if (currentThread.Priority != ThreadPriority.Normal)
                        {
                            failureMessage += $"Priority was not reset: {currentThread.Priority}{Environment.NewLine}";
                            currentThread.Priority = ThreadPriority.Normal;
                        }
                        done.Set();
                    };

                    ThreadPool.QueueUserWorkItem(setNameWorkItem);
                    done.CheckedWait();
                    Assert.Equal(string.Empty, failureMessage);
                }
                finally
                {
                    Assert.True(ThreadPool.SetMaxThreads(maxw, maxc));
                    Assert.True(ThreadPool.SetMinThreads(minw, minc));
                }
            }).Dispose();
        }

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported), nameof(UsePortableThreadPool))]
        public static void SettingMinWorkerThreadsWillCreateThreadsUpToMinimum()
        {
            RemoteExecutor.Invoke(() =>
            {
                ThreadPool.GetMinThreads(out int minWorkerThreads, out int minIocpThreads);
                ThreadPool.GetMaxThreads(out int maxWorkerThreads, out int maxIocpThreads);

                AutoResetEvent allWorkItemsExceptOneStarted = new AutoResetEvent(false);
                AutoResetEvent allWorkItemsStarted = new AutoResetEvent(false);
                ManualResetEvent unblockWorkItems = new ManualResetEvent(false);
                int startedWorkItemCount = 0;
                WaitCallback workItem = _ =>
                {
                    int newStartedWorkItemCount = Interlocked.Increment(ref startedWorkItemCount);
                    if (newStartedWorkItemCount == minWorkerThreads)
                    {
                        allWorkItemsExceptOneStarted.Set();
                    }
                    else if (newStartedWorkItemCount == minWorkerThreads + 1)
                    {
                        allWorkItemsStarted.Set();
                    }

                    unblockWorkItems.CheckedWait();
                };

                ThreadPool.SetMaxThreads(minWorkerThreads, maxIocpThreads);
                for (int i = 0; i < minWorkerThreads + 1; ++i)
                {
                    ThreadPool.QueueUserWorkItem(workItem);
                }

                allWorkItemsExceptOneStarted.CheckedWait();
                Assert.False(allWorkItemsStarted.WaitOne(ThreadTestHelpers.ExpectedTimeoutMilliseconds));

                Assert.True(ThreadPool.SetMaxThreads(minWorkerThreads + 1, maxIocpThreads));
                Assert.True(ThreadPool.SetMinThreads(minWorkerThreads + 1, minIocpThreads));
                allWorkItemsStarted.CheckedWait();

                unblockWorkItems.Set();
            }).Dispose();
        }

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
        public static void ThreadPoolCanProcessManyWorkItemsInParallelWithoutDeadlocking()
        {
            int processorCount = Environment.ProcessorCount;
            int iterationCount = 100_000;
            var done = new ManualResetEvent(false);

            WaitCallback workItem = null;
            workItem = _ =>
            {
                if (Interlocked.Decrement(ref iterationCount) > 0)
                {
                    ThreadPool.QueueUserWorkItem(workItem);
                }
                else
                {
                    done.Set();
                }
            };

            for (int i = 0; i < processorCount; ++i)
            {
                ThreadPool.QueueUserWorkItem(workItem);
            }

            done.CheckedWait();
        }

        [ThreadStatic]
        private static int t_ThreadPoolThreadCreationDoesNotTransferExecutionContext_asyncLocalSideEffect;

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported))]
        public static void ThreadPoolThreadCreationDoesNotTransferExecutionContext()
        {
            // Run in a separate process to test in a clean thread pool environment such that work items queued by the test
            // would cause the thread pool to create threads
            RemoteExecutor.Invoke(() =>
            {
                var done = new AutoResetEvent(false);

                // Create an AsyncLocal with value change notifications, this changes the EC on this thread to non-default
                var asyncLocal = new AsyncLocal<int>(e =>
                {
                    // There is nothing in this test that should cause a thread's EC to change due to EC flow
                    Assert.False(e.ThreadContextChanged);

                    // Record a side-effect from AsyncLocal value changes caused by flow. This is mainly because AsyncLocal
                    // value change notifications can have side-effects like impersonation, we want to ensure that not only the
                    // AsyncLocal's value is correct, but also that the side-effect matches the value, confirming that any value
                    // changes cause matching notifications.
                    t_ThreadPoolThreadCreationDoesNotTransferExecutionContext_asyncLocalSideEffect = e.CurrentValue;
                });
                asyncLocal.Value = 1;

                ThreadPool.UnsafeQueueUserWorkItem(_ =>
                {
                    // The EC should not have flowed. If the EC had flowed, the assertion in the value change notification would
                    // fail. Just for additional verification, check the side-effect as well.
                    Assert.Equal(0, t_ThreadPoolThreadCreationDoesNotTransferExecutionContext_asyncLocalSideEffect);

                    done.Set();
                }, null);
                done.CheckedWait();

                ThreadPool.UnsafeRegisterWaitForSingleObject(done, (_, timedOut) =>
                {
                    Assert.True(timedOut);

                    // The EC should not have flowed. If the EC had flowed, the assertion in the value change notification would
                    // fail. Just for additional verification, check the side-effect as well.
                    Assert.Equal(0, t_ThreadPoolThreadCreationDoesNotTransferExecutionContext_asyncLocalSideEffect);

                    done.Set();
                }, null, 0, true);
                done.CheckedWait();
            }).Dispose();
        }

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupportedAndNotDebugRuntime))]
        public static void CooperativeBlockingCanCreateThreadsFaster()
        {
            // Run in a separate process to test in a clean thread pool environment such that work items queued by the test
            // would cause the thread pool to create threads
            RemoteExecutor.Invoke(() =>
            {
                // All but the last of these work items will block and the last queued work item would release the blocking.
                // Without cooperative blocking, this would lead to starvation after <proc count> work items run. Since
                // starvation adds threads at a rate of at most 2 per second, the extra 120 work items would take roughly 60
                // seconds to get unblocked and since the test waits for 30 seconds it would time out. Cooperative blocking is
                // configured below to increase the rate of thread injection for testing purposes while getting a decent amount
                // of coverage for its behavior. With cooperative blocking as configured below, the test should finish within a
                // few seconds.
                int processorCount = Environment.ProcessorCount;
                int workItemCount = processorCount + 120;
                SetBlockingConfigValue("ThreadsToAddWithoutDelay_ProcCountFactor", 1);
                SetBlockingConfigValue("MaxDelayMs", 1);
                SetBlockingConfigValue("IgnoreMemoryUsage", true);

                var allWorkItemsUnblocked = new AutoResetEvent(false);

                // Run a second iteration for some extra coverage. Iterations after the first one would be much faster because
                // the necessary number of threads would already have been created by then, and would not add much to the test
                // time.
                for (int iterationIndex = 0; iterationIndex < 2; ++iterationIndex)
                {
                    var tcs = new TaskCompletionSource<int>();
                    int unblockedThreadCount = 0;

                    Action<int> blockingWorkItem = _ =>
                    {
                        tcs.Task.Wait();
                        if (Interlocked.Increment(ref unblockedThreadCount) == workItemCount - 1)
                        {
                            allWorkItemsUnblocked.Set();
                        }
                    };

                    for (int i = 0; i < workItemCount - 1; ++i)
                    {
                        ThreadPool.UnsafeQueueUserWorkItem(blockingWorkItem, 0, preferLocal: false);
                    }

                    Action<int> unblockingWorkItem = _ => tcs.SetResult(0);
                    ThreadPool.UnsafeQueueUserWorkItem(unblockingWorkItem, 0, preferLocal: false);
                    Assert.True(allWorkItemsUnblocked.WaitOne(30_000));
                }

                void SetBlockingConfigValue(string name, object value) =>
                    AppContextSetData("System.Threading.ThreadPool.Blocking." + name, value);

                void AppContextSetData(string name, object value)
                {
                    if (value is bool boolValue)
                    {
                        AppContext.SetSwitch(name, boolValue);
                    }
                    else
                    {
                        AppContext.SetData(name, value);
                    }
                }
            }).Dispose();
        }

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported))]
        public static void CooperativeBlockingWithProcessingThreadsAndGoalThreadsAndAddWorkerRaceTest()
        {
            // Avoid contaminating the main process' environment
            RemoteExecutor.Invoke(() =>
            {
                try
                {
                    // The test is run affinitized to at most 2 processors for more frequent repros. The actual test process below
                    // will inherit the affinity.
                    Process testParentProcess = Process.GetCurrentProcess();
                    testParentProcess.ProcessorAffinity = (nint)testParentProcess.ProcessorAffinity & 0x3;
                }
                catch (PlatformNotSupportedException)
                {
                    // Processor affinity is not supported on some platforms, try to run the test anyway
                }

                RemoteExecutor.Invoke(() =>
                {
                    const uint TestDurationMs = 4000;

                    var done = new ManualResetEvent(false);
                    int startTimeMs = Environment.TickCount;
                    Action<object> completingTask = data => ((TaskCompletionSource<int>)data).SetResult(0);
                    Action repeatingTask = null;
                    repeatingTask = () =>
                    {
                        if ((uint)(Environment.TickCount - startTimeMs) >= TestDurationMs)
                        {
                            done.Set();
                            return;
                        }

                        Task.Run(repeatingTask);

                        var tcs = new TaskCompletionSource<int>();
                        Task.Factory.StartNew(completingTask, tcs);
                        tcs.Task.Wait();
                    };

                    for (int i = 0; i < Environment.ProcessorCount; ++i)
                    {
                        Task.Run(repeatingTask);
                    }

                    done.CheckedWait();
                }).Dispose();
            }).Dispose();
        }

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported))]
        public void FileStreamFlushAsyncThreadPoolDeadlockTest()
        {
            // This test was occasionally causing the deadlock described in https://github.com/dotnet/runtime/pull/68171. Run it
            // in a remote process to test it with a dedicated thread pool.
            RemoteExecutor.Invoke(async () =>
            {
                const int OneKibibyte = 1 << 10;
                const int FourKibibytes = OneKibibyte << 2;
                const int FileSize = 1024;

                using var destinationTempFile = TempFile.Create(CreateArray(FileSize));

                static byte[] CreateArray(int count)
                {
                    var result = new byte[count];
                    const int Seed = 12345;
                    var random = new Random(Seed);
                    random.NextBytes(result);
                    return result;
                }

                for (int j = 0; j < 100; j++)
                {
                    using var fileStream =
                        new FileStream(
                            destinationTempFile.Path,
                            FileMode.Create,
                            FileAccess.Write,
                            FileShare.Read,
                            FourKibibytes,
                            FileOptions.None);
                    for (int i = 0; i < FileSize; i++)
                    {
                        fileStream.WriteByte(default);
                        await fileStream.FlushAsync();
                    }
                }
            }).Dispose();
        }

        private class ClrMinMaxThreadsEventListener : EventListener
        {
            private const string ClrProviderName = "Microsoft-Windows-DotNETRuntime";
            private const EventKeywords ThreadingKeyword = (EventKeywords)0x10000;
            private const int ThreadPoolMinMaxThreadsEventId = 59;

            private readonly int _expectedEventCount;

            public List<object[]> Payloads { get; } = new List<object[]>();
            public AutoResetEvent AllEventsReceived { get; } = new AutoResetEvent(false);
            public ClrMinMaxThreadsEventListener(int expectedEventCount) => _expectedEventCount = expectedEventCount;

            protected override void OnEventSourceCreated(EventSource eventSource)
            {
                if (eventSource.Name == ClrProviderName)
                {
                    EnableEvents(eventSource, EventLevel.Informational, ThreadingKeyword);
                }

                base.OnEventSourceCreated(eventSource);
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (eventData.EventId == ThreadPoolMinMaxThreadsEventId)
                {
                    var payloads = new object[eventData.Payload.Count];
                    eventData.Payload?.CopyTo(payloads, 0);
                    Payloads.Add(payloads);
                    if (Payloads.Count == _expectedEventCount)
                    {
                        AllEventsReceived.Set();
                    }

                }

                base.OnEventWritten(eventData);
            }
        }

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported), nameof(UsePortableThreadPool))]
        public void ThreadPoolMinMaxThreadsEventTest()
        {
            // The ThreadPoolMinMaxThreads event is fired when the ThreadPool is created
            // or when SetMinThreads/SetMaxThreads are called
            // Each time the event is fired, it is verified that it recorded the correct values
            RemoteExecutor.Invoke(() =>
            {
                const int ExpectedEventCount = 3;

                using var el = new ClrMinMaxThreadsEventListener(ExpectedEventCount);

                int newMinWorkerThreads = 3;
                int newMinIOCompletionThreads = 4;

                int newMaxWorkerThreads = 10;
                int newMaxIOCompletionThreads = 11;

                ThreadPool.SetMinThreads(newMinWorkerThreads, newMinIOCompletionThreads);
                ThreadPool.SetMaxThreads(newMaxWorkerThreads, newMaxIOCompletionThreads);

                el.AllEventsReceived.CheckedWait();

                Assert.Equal(ExpectedEventCount, el.Payloads.Count);

                // Basic validation for all events
                foreach (object[] payload in el.Payloads)
                {
                    Assert.Equal(5, payload.Length);
                    for (int i = 0; i < 5; i++)
                    {
                        Assert.IsType<ushort>(payload[i]);
                        if (i < 4)
                        {
                            Assert.NotEqual((ushort)0, (ushort)payload[i]);
                        }
                    }
                }

                // Based on change from SetMinThreads:
                Assert.Equal(newMinWorkerThreads, (ushort)el.Payloads[1][0]);
                Assert.Equal(newMinIOCompletionThreads, (ushort)el.Payloads[1][2]);

                // Based on change from SetMaxThreads:
                Assert.Equal(newMinWorkerThreads, (ushort)el.Payloads[2][0]);
                Assert.Equal(newMinIOCompletionThreads, (ushort)el.Payloads[2][2]);
                Assert.Equal(newMaxWorkerThreads, (ushort)el.Payloads[2][1]);
                Assert.Equal(newMaxIOCompletionThreads, (ushort)el.Payloads[2][3]);
            }).Dispose();
        }

        private sealed class RuntimeEventListener : EventListener
        {
            private const string ClrProviderName = "Microsoft-Windows-DotNETRuntime";
            private const EventKeywords ThreadingKeyword = (EventKeywords)0x10000;

            public volatile int tpIOEnqueue = 0;
            public volatile int tpIODequeue = 0;
            public ManualResetEvent tpWaitIOEnqueueEvent = new ManualResetEvent(false);
            public ManualResetEvent tpWaitIODequeueEvent = new ManualResetEvent(false);

            protected override void OnEventSourceCreated(EventSource eventSource)
            {
                if (eventSource.Name.Equals(ClrProviderName))
                {
                    EnableEvents(eventSource, EventLevel.Verbose, ThreadingKeyword);
                }

                base.OnEventSourceCreated(eventSource);
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (eventData.EventName.Equals("ThreadPoolIOEnqueue"))
                {
                    Interlocked.Increment(ref tpIOEnqueue);
                    tpWaitIOEnqueueEvent.Set();
                }
                else if (eventData.EventName.Equals("ThreadPoolIODequeue"))
                {
                    Interlocked.Increment(ref tpIODequeue);
                    tpWaitIODequeueEvent.Set();
                }
            }
        }

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported), nameof(UseWindowsThreadPool))]
        public void ReadWriteAsyncTest()
        {
            RemoteExecutor.Invoke(async () =>
            {
                using (RuntimeEventListener eventListener = new RuntimeEventListener())
                {
                    TaskCompletionSource<int> portTcs = new TaskCompletionSource<int>();
                    TaskCompletionSource<bool> readAsyncReadyTcs = new TaskCompletionSource<bool>();

                    async Task StartListenerAsync()
                    {
                        using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
                        listener.Start();
                        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                        portTcs.SetResult(port);
                        using TcpClient client = await listener.AcceptTcpClientAsync();
                        using (NetworkStream stream = client.GetStream())
                        {
                            byte[] buffer = new byte[1];
                            Task readAsyncTask = stream.ReadAsync(buffer, 0, buffer.Length);
                            readAsyncReadyTcs.SetResult(true);
                            await readAsyncTask;
                        }
                        listener.Stop();
                    }

                    async Task StartClientAsync()
                    {
                        int port = await portTcs.Task;
                        using (TcpClient client = new TcpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                        {
                            await client.ConnectAsync(IPAddress.Loopback, port);
                            using (NetworkStream stream = client.GetStream())
                            {
                                bool readAsyncReady = await readAsyncReadyTcs.Task;
                                byte[] data = new byte[1];
                                await stream.WriteAsync(data, 0, data.Length);
                            }
                        }
                    }

                    Task listenerTask = StartListenerAsync();
                    Task clientTask = StartClientAsync();
                    await Task.WhenAll(listenerTask, clientTask);
                    ManualResetEvent[] waitEvents = [eventListener.tpWaitIOEnqueueEvent, eventListener.tpWaitIODequeueEvent];

                    Assert.True(WaitHandle.WaitAll(waitEvents, TimeSpan.FromSeconds(15))); // Assert that there wasn't a timeout
                    Assert.True(eventListener.tpIOEnqueue > 0);
                    Assert.True(eventListener.tpIODequeue > 0);
                }
            }).Dispose();
        }

        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported))]
        public static void PrioritizationExperimentConfigVarTest()
        {
            // Avoid contaminating the main process' environment
            RemoteExecutor.Invoke(() =>
            {
                // The actual test process below will inherit the config var
                Environment.SetEnvironmentVariable("DOTNET_ThreadPool_PrioritizationExperiment", "1");

                RemoteExecutor.Invoke(() =>
                {
                    const int WorkItemCountPerKind = 100;
                    const int Kinds = 3;

                    int completedWorkItemCount = 0;
                    var allWorkItemsCompleted = new AutoResetEvent(false);
                    Action<int> workItem = _ =>
                    {
                        if (Interlocked.Increment(ref completedWorkItemCount) == WorkItemCountPerKind * Kinds)
                        {
                            allWorkItemsCompleted.Set();
                        }
                    };

                    var startTest = new ManualResetEvent(false);

                    var t = new Thread(() =>
                    {
                        // Enqueue global work from a non-thread-pool thread

                        startTest.CheckedWait();

                        for (int i = 0; i < WorkItemCountPerKind; i++)
                        {
                            ThreadPool.UnsafeQueueUserWorkItem(workItem, 0, preferLocal: false);
                        }
                    });
                    t.IsBackground = true;
                    t.Start();

                    ThreadPool.UnsafeQueueUserWorkItem(
                        _ =>
                        {
                            // Enqueue global work from a thread pool worker thread

                            startTest.CheckedWait();

                            for (int i = 0; i < WorkItemCountPerKind; i++)
                            {
                                ThreadPool.UnsafeQueueUserWorkItem(workItem, 0, preferLocal: false);
                            }
                        },
                        0,
                        preferLocal: false);

                    ThreadPool.UnsafeQueueUserWorkItem(
                        _ =>
                        {
                            // Enqueue tasks from a thread pool thread into the local queue,
                            // then block this thread until a queued task completes.

                            startTest.CheckedWait();

                            Task queued = null;
                            for (int i = 0; i < WorkItemCountPerKind; i++)
                            {
                                queued = Task.Run(() => workItem(0));
                            }

                            queued
                                .ContinueWith(_ => { }) // prevent wait inlining
                                .Wait();
                        },
                        0,
                        preferLocal: false);

                    t = new Thread(() =>
                    {
                        // Enqueue local work from thread pool worker threads

                        Assert.True(WorkItemCountPerKind / 10 * 10 == WorkItemCountPerKind);
                        Action<int> localWorkItemEnqueuer = _ =>
                        {
                            for (int i = 0; i < WorkItemCountPerKind / 10; i++)
                            {
                                ThreadPool.UnsafeQueueUserWorkItem(workItem, 0, preferLocal: true);
                            }
                        };

                        startTest.CheckedWait();

                        for (int i = 0; i < 10; i++)
                        {
                            ThreadPool.UnsafeQueueUserWorkItem(localWorkItemEnqueuer, 0, preferLocal: false);
                        }
                    });
                    t.IsBackground = true;
                    t.Start();

                    startTest.Set();
                    allWorkItemsCompleted.CheckedWait();
                }).Dispose();
            }).Dispose();
        }

        public static IEnumerable<object[]> IOCompletionPortCountConfigVarTest_Args =
            from x in Enumerable.Range(0, 9)
            select new object[] { x };

        // Just verifies that some basic IO operations work with different IOCP counts
        [ConditionalTheory(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported), nameof(UsePortableThreadPool))]
        [MemberData(nameof(IOCompletionPortCountConfigVarTest_Args))]
        [PlatformSpecific(TestPlatforms.Windows)]
        [ActiveIssue("https://github.com/dotnet/runtime/issues/106371")]
        public static void IOCompletionPortCountConfigVarTest(int ioCompletionPortCount)
        {
            // Avoid contaminating the main process' environment
            RemoteExecutor.Invoke(ioCompletionPortCountStr =>
            {
                int ioCompletionPortCount = int.Parse(ioCompletionPortCountStr);

                const int PretendProcessorCount = 80;

                // The actual test process below will inherit the config vars
                Environment.SetEnvironmentVariable("DOTNET_PROCESSOR_COUNT", PretendProcessorCount.ToString());
                Environment.SetEnvironmentVariable("DOTNET_SYSTEM_NET_SOCKETS_THREAD_COUNT", "7");
                if (ioCompletionPortCount != 0)
                {
                    Environment.SetEnvironmentVariable(
                        "DOTNET_ThreadPool_IOCompletionPortCount",
                        ioCompletionPortCount.ToString());
                }

                RemoteExecutor.Invoke(() =>
                {
                    RunQueueNativeOverlappedTest();
                    RunAsyncIOTest().Wait();

                    static unsafe void RunQueueNativeOverlappedTest()
                    {
                        var done = new AutoResetEvent(false);
                        for (int i = 0; i < PretendProcessorCount; i++)
                        {
                            // Queue a NativeOverlapped, wait for the callback to run
                            var overlapped = new Overlapped();
                            NativeOverlapped* nativeOverlapped = overlapped.Pack((_, _, _) => done.Set(), null);
                            try
                            {
                                ThreadPool.UnsafeQueueNativeOverlapped(nativeOverlapped);
                                done.CheckedWait();
                            }
                            finally
                            {
                                if (nativeOverlapped != null)
                                {
                                    Overlapped.Free(nativeOverlapped);
                                }
                            }
                        }
                    }

                    static async Task RunAsyncIOTest()
                    {
                        var done = new AutoResetEvent(false);

                        // Receiver
                        bool stop = false;
                        var receiveBuffer = new byte[1];
                        var listener = new TcpListener(IPAddress.Loopback, 0);
                        listener.Start();
                        var t = ThreadTestHelpers.CreateGuardedThread(
                            out Action checkForThreadErrors,
                            out Action waitForThread,
                            async () =>
                            {
                                using (listener)
                                {
                                    while (!stop)
                                    {
                                        // Accept a connection, receive a byte
                                        using var socket = await listener.AcceptSocketAsync();
                                        int bytesRead =
                                            await socket.ReceiveAsync(new ArraySegment<byte>(receiveBuffer), SocketFlags.None);
                                        Assert.Equal(1, bytesRead);
                                        done.Set(); // indicate byte received
                                    }
                                }
                            });
                        t.IsBackground = true;
                        t.Start();

                        // Sender
                        var sendBuffer = new byte[1];
                        for (int i = 0; i < PretendProcessorCount / 2; i++)
                        {
                            // Connect, send a byte
                            using var client = new TcpClient();
                            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
                            int bytesSent =
                                await client.Client.SendAsync(new ArraySegment<byte>(sendBuffer), SocketFlags.None);
                            Assert.Equal(1, bytesSent);
                            done.CheckedWait(); // wait for byte to the received
                        }

                        stop = true;
                        waitForThread();
                    }
                }).Dispose();
            }, ioCompletionPortCount.ToString()).Dispose();
        }


        [ConditionalFact(typeof(ThreadPoolTests), nameof(IsThreadingAndRemoteExecutorSupported))]
        [PlatformSpecific(TestPlatforms.Windows)]
        public static unsafe void ThreadPoolCompletedWorkItemCountTest()
        {
            // Run in a separate process to test in a clean thread pool environment such that we don't count external work items
            RemoteExecutor.Invoke(() =>
            {
                const int WorkItemCount = 4;

                int completedWorkItemCount = 0;
                using var allWorkItemsCompleted = new AutoResetEvent(false);

                IOCompletionCallback callback =
                    (errorCode, numBytes, innerNativeOverlapped) =>
                    {
                        Overlapped.Free(innerNativeOverlapped);
                        if (Interlocked.Increment(ref completedWorkItemCount) == WorkItemCount)
                        {
                            allWorkItemsCompleted.Set();
                        }
                    };
                for (int i = 0; i < WorkItemCount; i++)
                {
                    ThreadPool.UnsafeQueueNativeOverlapped(new Overlapped().Pack(callback, null));
                }

                allWorkItemsCompleted.CheckedWait();

                // Allow work items to be marked as completed during this time
                ThreadTestHelpers.WaitForCondition(() => ThreadPool.CompletedWorkItemCount >= WorkItemCount);
                Thread.Sleep(50);
                Assert.Equal(WorkItemCount, ThreadPool.CompletedWorkItemCount);
            }).Dispose();
        }

        public static bool IsThreadingAndRemoteExecutorSupported =>
            PlatformDetection.IsMultithreadingSupported && RemoteExecutor.IsSupported;

        public static bool IsThreadingAndRemoteExecutorSupportedAndNotNativeAot =>
            IsThreadingAndRemoteExecutorSupported && PlatformDetection.IsNotNativeAot;

        public static bool IsPerCoreWorkQueueWaitTimeTrackingSupported =>
            IsThreadingAndRemoteExecutorSupported && PlatformDetection.IsCoreCLR &&
            Environment.Is64BitProcess && UsePortableThreadPool;

        // Timing-sensitive tests can be too flaky on a Debug runtime, which is much slower
        public static bool IsThreadingAndRemoteExecutorSupportedAndNotDebugRuntime =>
            IsThreadingAndRemoteExecutorSupported && !PlatformDetection.IsDebugRuntime;

        private static bool GetUseWindowsThreadPool()
        {
            AppContext.TryGetSwitch("System.Threading.ThreadPool.UseWindowsThreadPool", out bool useWindowsThreadPool);
            return useWindowsThreadPool;
        }

        private static bool UseWindowsThreadPool { get; } = GetUseWindowsThreadPool();
        private static bool UsePortableThreadPool { get; } = !UseWindowsThreadPool;
    }
}
