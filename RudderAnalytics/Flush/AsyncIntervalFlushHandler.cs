using RudderStack.Model;
using RudderStack.Request;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace RudderStack.Flush
{

    internal class AsyncIntervalFlushHandler : IAsyncFlushHandler
    {
        /// <summary>
        /// Our servers only accept payloads smaller than 32KB
        /// </summary>
        private const int ActionMaxSize = 32 * 1024;

        /// <summary>
        /// Our servers only accept request smaller than 512KB we left 12kb as margin error
        /// </summary>
        private const int BatchMaxSize = 500 * 1024;

        private const int DefaultFlushWaitTimeoutMillis = 55000;

        private readonly ConcurrentQueue<BaseAction> _queue;
        private readonly int _maxBatchSize;
        private readonly IBatchFactory _batchFactory;
        private readonly IRequestHandler _requestHandler;
        private readonly FailedHandler _onFailure;
        private readonly Func<int> _getFailedCount;
        private readonly int _flushWaitTimeoutMillis;
        private readonly int _maxQueueSize;
        private readonly CancellationTokenSource _continue;
        private readonly int _flushIntervalInMillis;
        private readonly int _threads;
        private readonly Semaphore _semaphore;
        private Timer _timer;

        internal AsyncIntervalFlushHandler(IBatchFactory batchFactory,
            IRequestHandler requestHandler,
            int maxQueueSize,
            int maxBatchSize,
            int flushIntervalInMillis,
            int threads,
            FailedHandler onFailure = null,
            Func<int> getFailedCount = null,
            int flushWaitTimeoutMillis = DefaultFlushWaitTimeoutMillis)
        {
            _queue = new ConcurrentQueue<BaseAction>();
            _batchFactory = batchFactory;
            _requestHandler = requestHandler;
            _onFailure = onFailure;
            _getFailedCount = getFailedCount;
            _flushWaitTimeoutMillis = flushWaitTimeoutMillis > 0 ? flushWaitTimeoutMillis : DefaultFlushWaitTimeoutMillis;
            _maxQueueSize = maxQueueSize;
            _maxBatchSize = maxBatchSize;
            _continue = new CancellationTokenSource();
            _flushIntervalInMillis = flushIntervalInMillis;
            _threads = threads;
            _semaphore = new Semaphore(_threads, _threads);

            RunInterval();
        }

        private void RunInterval()
        {
            var initialDelay = _queue.Count == 0 ? _flushIntervalInMillis : 0;
            _timer = new Timer(new TimerCallback(async (b) => await PerformFlush()), new { }, initialDelay, _flushIntervalInMillis);
        }


        private async Task PerformFlush(bool stopOnBatchFailure = false)
        {
            if (!_semaphore.WaitOne(1))
            {
                Logger.Debug("Skipping flush. Workload limit has been reached");
                return;
            }

            try
            {
                await FlushImpl(stopOnBatchFailure).ConfigureAwait(false);
            }
            catch
            {
                Logger.Error("Flush couldn't be completed");
            }
            finally
            {
                _semaphore.Release();
            }
        }

        /// <summary>
        /// Blocks until queued messages are flushed, or returns after one retry cycle when delivery fails.
        /// </summary>
        public void Flush()
        {
            FlushAsync().GetAwaiter().GetResult();
        }

        public async Task FlushAsync()
        {
            await PerformFlush(stopOnBatchFailure: true).ConfigureAwait(false);
            WaitWorkersToBeReleased(_flushWaitTimeoutMillis);
        }

        private void WaitWorkersToBeReleased(int timeoutMillis)
        {
            var acquired = 0;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                for (var i = 0; i < _threads; i++)
                {
                    var remaining = (int)Math.Max(0, timeoutMillis - watch.ElapsedMilliseconds);
                    if (!_semaphore.WaitOne(remaining))
                    {
                        break;
                    }
                    acquired++;
                }
            }
            finally
            {
                if (acquired > 0)
                {
                    _semaphore.Release(acquired);
                }
            }
        }

        private async Task FlushImpl(bool stopOnBatchFailure = false)
        {
            var current = new List<BaseAction>();
            var currentSize = 0;
            while (!_queue.IsEmpty && !_continue.Token.IsCancellationRequested)
            {
                do
                {
                    if (!_queue.TryDequeue(out var action)) break;

                    Logger.Debug("Dequeued action in async loop.", new Dict{
                            { "message id", action.MessageId },
                            { "queue size", _queue.Count }
                         });

                    current.Add(action);
                    currentSize += action.Size;
                } while (!_queue.IsEmpty && current.Count < _maxBatchSize && !_continue.Token.IsCancellationRequested && currentSize < BatchMaxSize - ActionMaxSize);

                if (current.Count > 0)
                {
                    // we have a batch that we're trying to send
                    Batch batch = _batchFactory.Create(current);

                    Logger.Debug("Created flush batch.", new Dict {
                        { "batch size", current.Count }
                    });

                    var failedBefore = _getFailedCount != null ? _getFailedCount() : 0;

                    // make the request here
                    await _requestHandler.MakeRequest(batch).ConfigureAwait(false);

                    // mark the current batch as null
                    current = new List<BaseAction>();
                    currentSize = 0;

                    if (stopOnBatchFailure && _getFailedCount != null && _getFailedCount() > failedBefore)
                    {
                        break;
                    }
                }
            }
        }

        public async Task Process(BaseAction action)
        {
            action.Size = ActionSizeCalculator.Calculate(action);

            if (action.Size > ActionMaxSize)
            {
                Logger.Error($"Action was dropped cause is bigger than {ActionMaxSize} bytes");
                try
                {
                    _onFailure?.Invoke(action, new ArgumentException($"Action exceeds {ActionMaxSize} bytes"));
                }
                catch (System.Exception exception)
                {
                    Logger.Error("Failure handler threw while reporting an oversized action", new Dict
                    {
                        { "message id", action.MessageId },
                        { "exception type", exception.GetType().Name }
                    });
                }
                return;
            }

            _queue.Enqueue(action);

            Logger.Debug("Enqueued action in async loop.", new Dict{
                            { "message id", action.MessageId },
                            { "queue size", _queue.Count }
                         });

            if (_queue.Count >= _maxQueueSize)
            {
                Logger.Debug("Queue is full. Performing a flush");
                _ = PerformFlush();
            }

        }

        public void Dispose()
        {
            Logger.Debug("Disposing AsyncIntervalFlushHandler");
            _timer?.Dispose();
#if !NET35
            _semaphore?.Dispose();
#endif
            _continue?.Cancel();
        }

    }
}
