using Moq;
using NUnit.Framework;
using RudderStack.Flush;
using RudderStack.Model;
using RudderStack.Request;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RudderStack.Test.Flush
{
    [TestFixture]
    public class AsyncIntervalFlushHandlerTests
    {
        private const int MaxBatchSize = 512 * 1024;

        AsyncIntervalFlushHandler _handler;
        Mock<IRequestHandler> _mockRequestHandler;
        Func<Task> _requestHandlerBehavior;

        [SetUp]
        public void Init()
        {
            _requestHandlerBehavior = SingleTaskResponseBehavior(Task.CompletedTask);
            _mockRequestHandler = new Mock<IRequestHandler>();

            _mockRequestHandler.Setup(r => r.MakeRequest(It.IsAny<Batch>()))
                .Returns(() => _requestHandlerBehavior())
                .Verifiable();

            _handler = GetFlushHandler(100, 20, 2000);
            Logger.Handlers += LoggingHandler;

        }

        [TearDown]
        public void CleanUp()
        {
            _handler.Dispose();
            Logger.Handlers -= LoggingHandler;
        }

        [Test()]
        public void FlushDoesNotMakeARequestWhenThereAreNotEvents()
        {
            _handler.Flush();

            _mockRequestHandler.Verify(r => r.MakeRequest(It.IsAny<Batch>()), times: Times.Exactly(0));
        }

        [Test()]
        public void FlushMakesARequestWhenThereAreEvents()
        {
            _handler.Process(new Track(null, null, null, null));
            _handler.Flush();

            _mockRequestHandler.Verify(r => r.MakeRequest(It.IsAny<Batch>()), times: Times.Exactly(1));
        }


        [Test]
        public async Task IntervalFlushIsTriggeredPeriodically()
        {
            var interval = 600;
            _handler = GetFlushHandler(100, 20, interval);
            await Task.Delay(100);
            int trials = 5;

            for (int i = 0; i < trials; i++)
            {
                await _handler.Process(new Track(null, null, null, null));
                _mockRequestHandler.Verify(r => r.MakeRequest(It.IsAny<Batch>()), times: Times.Exactly(i));
                await Task.Delay(interval);
            }

            _mockRequestHandler.Verify(r => r.MakeRequest(It.IsAny<Batch>()), times: Times.Exactly(trials));
        }

        [Test]
        public async Task FlushSplitEventsInBatches()
        {
            var queueSize = 100;
            _handler = GetFlushHandler(queueSize, 20, 20000);
            await Task.Delay(100);

            for (int i = 0; i < queueSize; i++)
            {
                _ = _handler.Process(new Track(null, null, null, null));
            }

            _handler.Flush();

            _mockRequestHandler.Verify(r => r.MakeRequest(It.IsAny<Batch>()), times: Times.Exactly(5));
        }

        [Test]
        public async Task ProcessActionFlushWhenQueueIsFull()
        {
            var queueSize = 10;
            _handler = GetFlushHandler(queueSize, 20, 20000);
            await Task.Delay(50);

            for (int i = 0; i < queueSize + 1; i++)
            {
                _ = _handler.Process(new Track(null, null, null, null));
            }

            _mockRequestHandler.Verify(r => r.MakeRequest(It.IsAny<Batch>()), times: Times.Exactly(1));
        }

        [Test]
        public void ProcessDropsActionsThatAreBiggerThan32Kb()
        {
            _handler = GetFlushHandler(10, 20, 20000);

            var actions = GetActions(2, GetEventName(32 * 1024));

            foreach (var action in actions)
            {
                _ = _handler.Process(action);
            }

            _handler.Flush();

            _mockRequestHandler.Verify(r => r.MakeRequest(It.IsAny<Batch>()), times: Times.Never);

        }

        [Test]
        public async Task FlushWaitsForPreviousFlushesTriggeredByInterval()
        {
            var time = 1500;
            _handler = GetFlushHandler(100, 20, 500);
            _requestHandlerBehavior = MultipleTaskResponseBehavior(Task.Delay(time));

            DateTime start = DateTime.Now;
            _ = _handler.Process(new Track(null, null, null, null));

            await Task.Delay(500);

            _handler.Flush();

            TimeSpan duration = DateTime.Now.Subtract(start);

            _mockRequestHandler.Verify(r => r.MakeRequest(It.IsAny<Batch>()), times: Times.Exactly(1));
            //50 millisecons as error margin
            Assert.IsTrue(duration.CompareTo(TimeSpan.FromMilliseconds(time - 50)) >= 0);

        }

        [Test]
        public async Task IntervalFlushLimitConcurrentProcesses()
        {
            var time = 2000;
            _handler = GetFlushHandler(100, 20, 300);
            _requestHandlerBehavior = MultipleTaskResponseBehavior(Task.Delay(time), Task.CompletedTask, Task.Delay(time));

            _ = _handler.Process(new Track(null, null, null, null));
            await Task.Delay(400);

            for (int i = 0; i < 3; i++)
            {
                await _handler.Process(new Track(null, null, null, null));
                _mockRequestHandler.Verify(r => r.MakeRequest(It.IsAny<Batch>()), times: Times.Exactly(1));

                await Task.Delay(300);
            }

            _handler.Flush();

            _mockRequestHandler.Verify(r => r.MakeRequest(It.IsAny<Batch>()), times: Times.Exactly(2));

        }


        [Test]
        public async Task IntervalFlushSplitsBatchesThatAreBiggerThan512Kb()
        {
            _handler = GetFlushHandler(100, 100, 10000);

            await Task.Delay(100);

            var actions = GetActions(20, GetEventName(30 * 1024));

            foreach (var action in actions)
            {
                _ = _handler.Process(action);
            }

            _handler.Flush();

            _mockRequestHandler.Verify(r => r.MakeRequest(It.Is<Batch>(b => b.batch.Sum(a => a.Size) < MaxBatchSize)), times: Times.Exactly(2));
        }

        [Test]
        public async Task IntervalFlushSendsBatchesThatAreSmallerThan512Kb()
        {
            _handler = GetFlushHandler(1000, 1000, 10000);

            await Task.Delay(100);

            var actions = GetActions(999, GetEventName(30));

            foreach (var action in actions)
            {
                _ = _handler.Process(action);
            }

            _handler.Flush();

            _mockRequestHandler.Verify(r => r.MakeRequest(It.Is<Batch>(b => b.batch.Sum(a => a.Size) < MaxBatchSize)), times: Times.Exactly(1));


        }

        [Test]
        public async Task BatchMeetTheMaxNumberOfActions()
        {
            var flushAt = 20;
            var actionNumber = 45;
            _handler = GetFlushHandler(1000, flushAt, 10000);

            await Task.Delay(100);

            var actions = GetActions(actionNumber, GetEventName(30));

            foreach (var action in actions)
            {
                _ = _handler.Process(action);
            }

            _handler.Flush();
            _mockRequestHandler.Verify(r => r.MakeRequest(It.IsAny<Batch>()), Times.Exactly(3));
            _mockRequestHandler.Verify(r => r.MakeRequest(It.Is<Batch>(b => b.batch.Count == flushAt)), Times.Exactly(2));
            _mockRequestHandler.Verify(r => r.MakeRequest(It.Is<Batch>(b => b.batch.Count == 5)), Times.Exactly(1));
        }

        [Test]
        public void FlushCatchExceptions()
        {
            _mockRequestHandler.Setup(r => r.MakeRequest(It.IsAny<Batch>())).Throws<System.Exception>();

            _ = _handler.Process(new Track(null, null, null, null));

            _handler.Flush();

            _mockRequestHandler.Verify(r => r.MakeRequest(It.IsAny<Batch>()), times: Times.Exactly(1));
        }

        [Test]
        public async Task FlushRetainsRetryableBatchForBackgroundRecovery()
        {
            var outcomeHandler = new Mock<IOutcomeRequestHandler>();
            var callCount = 0;
            var deliveredBatches = new List<Batch>();
            outcomeHandler
                .Setup(r => r.MakeRequestWithOutcome(It.IsAny<Batch>(), It.IsAny<TimeSpan?>()))
                .Returns((Batch b, TimeSpan? budget) =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        return Task.FromResult(BatchRequestOutcome.RetryableFailure);
                    }
                    deliveredBatches.Add(b);
                    return Task.FromResult(BatchRequestOutcome.Succeeded);
                });

            _handler.Dispose();
            _handler = new AsyncIntervalFlushHandler(
                new SimpleBatchFactory("TestKey"),
                outcomeHandler.Object,
                100,
                1,
                100,
                1);

            var track = new Track("u1", "RecoverEvent", null, null);
            await _handler.Process(track);

            await _handler.FlushAsync();
            Assert.AreEqual(1, callCount);
            Assert.AreEqual(0, deliveredBatches.Count);

            // Background timer should retry the retained batch and deliver it once healthy.
            await Task.Delay(350);
            Assert.GreaterOrEqual(callCount, 2);
            Assert.AreEqual(1, deliveredBatches.Count);
            Assert.AreEqual(track.MessageId, deliveredBatches[0].batch[0].MessageId);
        }

        [Test]
        public async Task DisposeEndsRetainedBatchesWithFinalFailures()
        {
            var outcomeHandler = new Mock<IOutcomeRequestHandler>();
            outcomeHandler
                .Setup(r => r.MakeRequestWithOutcome(It.IsAny<Batch>(), It.IsAny<TimeSpan?>()))
                .Returns(Task.FromResult(BatchRequestOutcome.RetryableFailure));

            _handler.Dispose();
            _handler = new AsyncIntervalFlushHandler(
                new SimpleBatchFactory("TestKey"),
                outcomeHandler.Object,
                100,
                1,
                60000,
                1);

            var track = new Track("u1", "RetainedEvent", null, null);
            await _handler.Process(track);
            await _handler.FlushAsync();

            _handler.Dispose();

            outcomeHandler.Verify(r => r.Close(), Times.Once());
            outcomeHandler.Verify(r => r.FailRetained(It.Is<Batch>(b => b.batch[0].MessageId == track.MessageId)), Times.Once());
        }

        [Test]
        public async Task UnrelatedOversizedFailureDoesNotStopSuccessfulFlush()
        {
            var outcomeHandler = new Mock<IOutcomeRequestHandler>();
            var sent = 0;
            outcomeHandler
                .Setup(r => r.MakeRequestWithOutcome(It.IsAny<Batch>(), It.IsAny<TimeSpan?>()))
                .Returns(async (Batch b, TimeSpan? budget) =>
                {
                    sent++;
                    if (sent == 1)
                    {
                        // Simulate another thread submitting an oversized action while batch 1 is in flight.
                        await _handler.Process(new Track("u-big", GetEventName(33 * 1024), null, null));
                    }
                    return BatchRequestOutcome.Succeeded;
                });

            var oversizedReported = 0;
            _handler.Dispose();
            _handler = new AsyncIntervalFlushHandler(
                new SimpleBatchFactory("TestKey"),
                outcomeHandler.Object,
                100,
                1,
                60000,
                1,
                (a, e) => oversizedReported++);

            await _handler.Process(new Track("u1", "e1", null, null));
            await _handler.Process(new Track("u2", "e2", null, null));

            await _handler.FlushAsync();

            Assert.AreEqual(1, oversizedReported);
            Assert.AreEqual(2, sent);
        }

        [Test]
        public async Task DisposeAfterTimedFlushWaitDoesNotThrowWhenActiveWorkerCompletes()
        {
            var started = new TaskCompletionSource<bool>();
            var release = new TaskCompletionSource<bool>();
            var outcomeHandler = new Mock<IOutcomeRequestHandler>();
            outcomeHandler
                .Setup(r => r.MakeRequestWithOutcome(It.IsAny<Batch>(), It.IsAny<TimeSpan?>()))
                .Returns(async (Batch b, TimeSpan? budget) =>
                {
                    started.TrySetResult(true);
                    await release.Task;
                    return BatchRequestOutcome.Succeeded;
                });

            _handler.Dispose();
            _handler = new AsyncIntervalFlushHandler(
                new SimpleBatchFactory("TestKey"),
                outcomeHandler.Object,
                2,
                1,
                60000,
                1,
                null,
                flushWaitTimeoutMillis: 40);

            await _handler.Process(new Track("u1", "e1", null, null));
            var worker = _handler.PerformFlush();
            await started.Task;

            // Flush returns early after the short wait timeout while the worker holds the semaphore.
            await _handler.FlushAsync();

            // Dispose while the worker is still active, then let the worker finish cleanly.
            _handler.Dispose();
            release.TrySetResult(true);
            await worker;
        }

        [Test]
        public async Task RepeatedlyFailingRetainedBatchDoesNotStarveFreshBatches()
        {
            var outcomeHandler = new Mock<IOutcomeRequestHandler>();
            var deliveredEventNames = new List<string>();
            outcomeHandler
                .Setup(r => r.MakeRequestWithOutcome(It.IsAny<Batch>(), It.IsAny<TimeSpan?>()))
                .Returns((Batch b, TimeSpan? budget) =>
                {
                    var track = b.batch[0] as Track;
                    if (track != null && track.EventName == "FailingA")
                    {
                        return Task.FromResult(BatchRequestOutcome.RetryableFailure);
                    }
                    if (track != null)
                    {
                        deliveredEventNames.Add(track.EventName);
                    }
                    return Task.FromResult(BatchRequestOutcome.Succeeded);
                });

            _handler.Dispose();
            _handler = new AsyncIntervalFlushHandler(
                new SimpleBatchFactory("TestKey"),
                outcomeHandler.Object,
                100,
                1,
                80,
                1);

            await _handler.Process(new Track("u1", "FailingA", null, null));
            await _handler.Process(new Track("u2", "FreshB", null, null));
            await _handler.Process(new Track("u3", "FreshC", null, null));

            // First flush attempts FailingA and retains it; subsequent background timer tick
            // retries FailingA and still delivers FreshB and FreshC instead of starving them.
            await _handler.FlushAsync();
            await Task.Delay(300);

            CollectionAssert.Contains(deliveredEventNames, "FreshB");
            CollectionAssert.Contains(deliveredEventNames, "FreshC");
        }

        private string GetEventName(int size)
        {
            return string.Join("", Enumerable.Range(0, size).Select(_ => "a"));
        }

        private List<BaseAction> GetActions(int actionsNumber, string eventName)
        {
            return new List<BaseAction>(Enumerable.Range(0, actionsNumber).Select(n => new Track("user", eventName, null, null)));
        }

        private AsyncIntervalFlushHandler GetFlushHandler(int maxQueueSize, int maxBatchSize, int flushIntervalInMillis, int threads = 1)
        {
            return new AsyncIntervalFlushHandler(new SimpleBatchFactory("TestKey"), _mockRequestHandler.Object, maxQueueSize, maxBatchSize, flushIntervalInMillis, threads);
        }

        private Func<Task> SingleTaskResponseBehavior(Task task)
        {
            return () => task;
        }

        private Func<Task> MultipleTaskResponseBehavior(params Task[] tasks)
        {
            var response = new Queue<Task>(tasks);
            return () => response.Count > 0 ? response.Dequeue() : null;
        }
        static void LoggingHandler(Logger.Level level, string message, IDictionary<string, object> args)
        {
            if (args != null)
            {
                foreach (string key in args.Keys)
                {
                    message += String.Format(" {0}: {1},", "" + key, "" + args[key]);
                }
            }
            Console.WriteLine(String.Format("[FlushTests] [{0}] {1}", level, message));
        }
    }
}
