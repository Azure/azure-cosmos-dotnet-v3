//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Threading.Tasks;
    using Microsoft.Azure.Cosmos.Timers;
    using Microsoft.Azure.Documents;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestClass]
    public class TimerWheelCoreTests
    {
        [TestMethod]
        public void CreatesTimerWheel()
        {
            using TimerWheel wheel = TimerWheel.CreateTimerWheel(TimeSpan.FromMilliseconds(50), 1);
            Assert.IsNotNull(wheel);
        }

        [DataTestMethod]
        [DataRow(0, 1)]
        [DataRow(-1, 1)]
        [DataRow(50, 0)]
        [DataRow(50, -1)]
        [ExpectedException(typeof(ArgumentOutOfRangeException))]
        public void InvalidConstructor(int resolutionInMs, int buckets)
        {
            new TimerWheelCore(TimeSpan.FromMilliseconds(resolutionInMs), buckets);
        }

        [TestMethod]
        public void CreatesTimer()
        {
            using TimerWheelCore wheel = new TimerWheelCore(TimeSpan.FromMilliseconds(30), 10);
            TimerWheelTimer timer = wheel.CreateTimer(TimeSpan.FromMilliseconds(90));
            Assert.IsNotNull(timer);
        }

        [DataTestMethod]
        [DataRow(0)]
        [DataRow(-1)]
        [DataRow(1)]
        [DataRow(35)]
        [DataRow(330)]
        [ExpectedException(typeof(ArgumentOutOfRangeException))]
        public void InvalidTimeout(int timeout)
        {
            using TimerWheelCore wheel = new TimerWheelCore(TimeSpan.FromMilliseconds(30), 10);
            wheel.CreateTimer(TimeSpan.FromMilliseconds(timeout));
        }

        [TestMethod]
        public void IndexMovesAsTimerPasses()
        {
            using TimerWheelCore wheel = new TimerWheelCore(TimeSpan.FromMilliseconds(30), 3, timer: null); // deactivate timer to fire manually
            TimerWheelTimer timer = wheel.CreateTimer(TimeSpan.FromMilliseconds(90));
            Task timerTask = timer.StartTimerAsync();
            wheel.OnTimer(null);
            Assert.AreEqual(TaskStatus.WaitingForActivation, timerTask.Status);
            wheel.OnTimer(null);
            Assert.AreEqual(TaskStatus.WaitingForActivation, timerTask.Status);
            TimerWheelTimer secondTimer = wheel.CreateTimer(TimeSpan.FromMilliseconds(60));
            Task secondTimerTask = secondTimer.StartTimerAsync();
            wheel.OnTimer(null);
            Assert.AreEqual(TaskStatus.RanToCompletion, timerTask.Status);
            wheel.OnTimer(null);
            Assert.AreEqual(TaskStatus.RanToCompletion, secondTimerTask.Status);
        }

        [TestMethod]
        public void DisposedCannotCreateTimers()
        {
            TimerWheelCore wheel = new TimerWheelCore(TimeSpan.FromMilliseconds(30), 3);
            TimerWheelTimer timer = wheel.CreateTimer(TimeSpan.FromMilliseconds(90));
            Assert.IsNotNull(timer);
            wheel.Dispose();
            Assert.ThrowsException<ObjectDisposedException>(() => wheel.CreateTimer(TimeSpan.FromMilliseconds(90)));
        }

        [TestMethod]
        public void DisposedCannotStartTimers()
        {
            TimerWheelCore wheel = new TimerWheelCore(TimeSpan.FromMilliseconds(30), 3);
            TimerWheelTimer timer = wheel.CreateTimer(TimeSpan.FromMilliseconds(90));
            Assert.IsNotNull(timer);
            wheel.Dispose();
            Assert.ThrowsException<ObjectDisposedException>(() => timer.StartTimerAsync());
        }

        [TestMethod]
        public void DisposeCancelsTimers()
        {
            TimerWheelCore wheel = new TimerWheelCore(TimeSpan.FromMilliseconds(30), 3);
            TimerWheelTimer timer = wheel.CreateTimer(TimeSpan.FromMilliseconds(90));
            Task timerTask = timer.StartTimerAsync();
            wheel.Dispose();
            Assert.AreEqual(TaskStatus.Canceled, timerTask.Status);
        }

        [TestMethod]
        public void SubscribeForTimeouts_TimeoutExceedingIntMaxTicks_DoesNotOverflow()
        {
            // 220s = 2,200,000,000 ticks > int.MaxValue (2,147,483,647).
            using TimerWheelCore wheel = new TimerWheelCore(TimeSpan.FromSeconds(1), buckets: 300);
            TimerWheelTimer timer = wheel.CreateTimer(TimeSpan.FromSeconds(220));
            Task timerTask = timer.StartTimerAsync();
            Assert.AreEqual(TaskStatus.WaitingForActivation, timerTask.Status);
            wheel.Dispose();
            Assert.AreEqual(TaskStatus.Canceled, timerTask.Status);
        }

        [TestMethod]
        public async Task ConcurrentSubscribeAndDispose_NeverLeavesTimerHungAsync()
        {
            for (int iteration = 0; iteration < 100; iteration++)
            {
                TimerWheelCore wheel = new TimerWheelCore(TimeSpan.FromSeconds(5), buckets: 2);
                TimerWheelTimer timer = wheel.CreateTimer(TimeSpan.FromSeconds(5));
                using System.Threading.Barrier barrier = new System.Threading.Barrier(2);

                Task subscribeTask = Task.Run(async () =>
                {
                    barrier.SignalAndWait();
                    try
                    {
                        await timer.StartTimerAsync();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    catch (TaskCanceledException)
                    {
                    }
                });

                Task disposeTask = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    wheel.Dispose();
                });

                Task all = Task.WhenAll(subscribeTask, disposeTask);
                Task completed = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(2)));
                Assert.AreSame(all, completed, $"TimerWheelCore hung on concurrent SubscribeForTimeouts + Dispose (iteration {iteration}).");
            }
        }

        [TestMethod]
        [Timeout(10000)]
        public async Task TimeoutFires()
        {
            const int timerTimeout = 2000;
            const int resolution = 500;
            using TimerWheelCore wheel = new TimerWheelCore(TimeSpan.FromMilliseconds(resolution), 10); // 10 buckets of 500 ms go up to 5000ms
            TimerWheelTimer timer = wheel.CreateTimer(TimeSpan.FromMilliseconds(timerTimeout));
            ValueStopwatch stopwatch = ValueStopwatch.StartNew();
            await timer.StartTimerAsync();
            stopwatch.Stop();
        }

        [TestMethod]
        [Timeout(10000)]
        public async Task TimeoutFires_SameTimeout()
        {
            const int timerTimeout = 2000;
            const int resolution = 500;
            using TimerWheelCore wheel = new TimerWheelCore(TimeSpan.FromMilliseconds(resolution), 10); // 10 buckets of 500 ms go up to 5000ms
            TimerWheelTimer timer = wheel.CreateTimer(TimeSpan.FromMilliseconds(timerTimeout));
            TimerWheelTimer timer2 = wheel.CreateTimer(TimeSpan.FromMilliseconds(timerTimeout));
            ValueStopwatch stopwatch = ValueStopwatch.StartNew();
            await Task.WhenAll(timer.StartTimerAsync(), timer2.StartTimerAsync());
            stopwatch.Stop();
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task MultipleTimeouts()
        {
            const int timerTimeout = 1000;
            const int buckets = 20;
            const int resolution = 500;
            using TimerWheelCore wheel = new TimerWheelCore(TimeSpan.FromMilliseconds(resolution), buckets); // 20 buckets of 500 ms go up to 10000ms
            List<Task<(int, long)>> tasks = new List<Task<(int, long)>>();
            for (int i = 0; i < 10; i++)
            {
                int estimatedTimeout = (i + 1) * timerTimeout;
                TimerWheelTimer timer = wheel.CreateTimer(TimeSpan.FromMilliseconds(estimatedTimeout));
                tasks.Add(Task.Run(async () =>
                {
                    ValueStopwatch stopwatch = ValueStopwatch.StartNew();
                    await timer.StartTimerAsync();
                    stopwatch.Stop();
                    return (estimatedTimeout, stopwatch.ElapsedMilliseconds);
                }));
            }

            await Task.WhenAll(tasks);
        }
    }
}