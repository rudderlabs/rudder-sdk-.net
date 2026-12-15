using RudderStack.Model;
using RudderStack.Request;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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

        private const int DefaultFlushWaitTimeoutMillis = 45000;

        private readonly ConcurrentQueue<BaseAction> _queue;
        private readonly ConcurrentQueue<Batch> _retryBatches;
        private readonly int _maxBatchSize;
        private readonly IBatchFactory _batchFactory;
        private readonly IRequestHandler _requestHandler;
        private readonly FailedHandler _onFailure;
        private readonly int _flushWaitTimeoutMillis;
        private readonly int _maxQueueSize;
        private readonly CancellationTokenSource _continue;
        private readonly int _flushIntervalInMillis;
        private readonly int _threads;
        private readonly Semaphore _semaphore;
        private readonly object _semaphoreLock = new object();
        private int _semaphoreUsers;
        private bool _disposed;
        private bool _semaphoreDisposed;
        private Timer _timer;

        internal AsyncIntervalFlushHandler(IBatchFactory batchFactory,
            IRequestHandler requestHandler,
            int maxQueueSize,
            int maxBatchSize,
            int flushIntervalInMillis,
            int threads,
            FailedHandler onFailure = null,
            int flushWaitTimeoutMillis = DefaultFlushWaitTimeoutMillis)
        {
            _queue = new ConcurrentQueue<BaseAction>();
            _retryBatches = new ConcurrentQueue<Batch>();
            _batchFactory = batchFactory;
            _requestHandler = requestHandler;
            _onFailure = onFailure;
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
            var initialDelay = _queue.Count == 0 && _retryBatches.IsEmpty ? _flushIntervalInMillis : 0;
            _timer = new Timer(new TimerCallback(async (b) => await PerformFlush().ConfigureAwait(false)), new { }, initialDelay, _flushIntervalInMillis);
        }

        private bool TryEnterSemaphoreScope()
        {
            lock (_semaphoreLock)
            {
                if (_disposed)
                {
                    return false;
                }
                _semaphoreUsers++;
                return true;
            }
        }

        private void ExitSemaphoreScope()
        {
            bool shouldDispose = false;
            lock (_semaphoreLock)
            {
                _semaphoreUsers--;
                if (_semaphoreUsers == 0) Monitor.PulseAll(_semaphoreLock);
                if (_semaphoreUsers == 0 && _disposed && !_semaphoreDisposed)
                {
                    _semaphoreDisposed = true;
                    shouldDispose = true;
                }
            }
            if (shouldDispose)
            {
#if !NET35
                _semaphore?.Dispose();
#endif
            }
        }

        internal Task PerformFlush() => PerformFlush(null, 0);

        private async Task PerformFlush(Stopwatch flushWatch, int flushDeadlineMillis)
        {
            if (!TryEnterSemaphoreScope())
            {
                return;
            }

            bool acquired = false;
            try
            {
                var waitMillis = flushWatch == null ? 1 : (int)Math.Max(0, flushDeadlineMillis - flushWatch.ElapsedMilliseconds);
                if (!_semaphore.WaitOne(waitMillis))
                {
                    Logger.Debug("Skipping flush. Workload limit has been reached");
                    return;
                }
                acquired = true;

                await FlushImpl(flushWatch, flushDeadlineMillis).ConfigureAwait(false);
            }
            catch
            {
                Logger.Error("Flush couldn't be completed");
            }
            finally
            {
                if (acquired)
                {
                    _semaphore.Release();
                }
                ExitSemaphoreScope();
            }
        }

        /// <summary>
        /// Waits for queued delivery for up to 45 seconds. Pending retries continue while the client is open.
        /// </summary>
        public void Flush()
        {
#if NET35
            // AsyncBridge's GetResult requires the task to have already completed.
            var task = FlushAsync();
            ((IAsyncResult)task).AsyncWaitHandle.WaitOne();
            task.GetAwaiter().GetResult();
#else
            FlushAsync().GetAwaiter().GetResult();
#endif
        }

        public async Task FlushAsync()
        {
            var flushWatch = Stopwatch.StartNew();
            var completed = new TaskCompletionSource<bool>();
            using (var deadline = new Timer(_ => completed.TrySetResult(false), null,
                _flushWaitTimeoutMillis, Timeout.Infinite))
            {
                // In particular, net35 HTTP and semaphore waits can block synchronously.
                // Keep the caller deadline independent of the worker and its timers.
                async Task RunWorker()
                {
                    try
                    {
                        int remaining;
                        do
                        {
                            await PerformFlush(flushWatch, _flushWaitTimeoutMillis).ConfigureAwait(false);
                            WaitForWorkers(flushWatch);
                            remaining = (int)Math.Max(0, _flushWaitTimeoutMillis - flushWatch.ElapsedMilliseconds);
                        } while (!_continue.Token.IsCancellationRequested && remaining > 0 && HasWorkBefore(remaining));
                        completed.TrySetResult(true);
                    }
                    catch (System.Exception ex)
                    {
                        completed.TrySetException(ex);
                    }
                }
#if NET35
                ThreadPool.QueueUserWorkItem(async _ => await RunWorker().ConfigureAwait(false));
#else
                // Run even after cancellation so the worker can complete the waiting flush.
                _ = Task.Run(RunWorker, CancellationToken.None);
#endif
                await completed.Task.ConfigureAwait(false);
            }
            (_requestHandler as IOutcomeRequestHandler)?.QueuePendingFailures();
        }

        private bool HasWorkBefore(int remainingMillis)
        {
            if (!_queue.IsEmpty) return true;
            var handler = _requestHandler as IOutcomeRequestHandler;
            if (handler == null) return false;
            foreach (var batch in _retryBatches)
            {
                if (handler.CanRetryBefore(batch, remainingMillis)) return true;
            }
            return false;
        }

        private void WaitForWorkers(Stopwatch flushWatch)
        {
            lock (_semaphoreLock)
            {
                while (_semaphoreUsers > 0)
                {
                    int remaining = (int)Math.Max(0, _flushWaitTimeoutMillis - flushWatch.ElapsedMilliseconds);
                    if (remaining == 0) break;
                    Monitor.Wait(_semaphoreLock, remaining);
                }
            }
        }

        private async Task FlushImpl(Stopwatch flushWatch, int flushDeadlineMillis)
        {
            var current = new List<BaseAction>();
            var currentSize = 0;
            var remainingRetryBatches = _retryBatches.Count;
            while ((remainingRetryBatches > 0 || !_queue.IsEmpty) && !_continue.Token.IsCancellationRequested)
            {
                if (flushWatch != null && flushDeadlineMillis > 0 && flushWatch.ElapsedMilliseconds >= flushDeadlineMillis)
                {
                    break;
                }

                Batch batch = null;
                if (remainingRetryBatches > 0 && _retryBatches.TryDequeue(out batch))
                {
                    remainingRetryBatches--;
                }
                else
                {
                    remainingRetryBatches = 0;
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
                        batch = _batchFactory.Create(current);

                        Logger.Debug("Created flush batch.", new Dict {
                            { "batch size", current.Count }
                        });

                        current = new List<BaseAction>();
                        currentSize = 0;
                    }
                }

                if (batch != null)
                {
                    BatchRequestOutcome outcome;
                    if (_requestHandler is IOutcomeRequestHandler outcomeHandler)
                    {
                        TimeSpan? remainingBudget = null;
                        if (flushWatch != null && flushDeadlineMillis > 0)
                        {
                            var remainingMillis = Math.Max(1L, flushDeadlineMillis - flushWatch.ElapsedMilliseconds);
                            remainingBudget = TimeSpan.FromMilliseconds(remainingMillis);
                        }

                        outcome = await outcomeHandler.MakeRequestWithOutcome(batch, remainingBudget).ConfigureAwait(false);
                    }
                    else
                    {
                        await _requestHandler.MakeRequest(batch).ConfigureAwait(false);
                        outcome = BatchRequestOutcome.Succeeded;
                    }

                    if (outcome == BatchRequestOutcome.RetryableFailure)
                    {
                        Retain(batch);
                    }
                }
            }
        }

        /// <summary>
        /// Retains a retryable batch for background recovery on the next flush interval.
        /// After Dispose(), reports the batch as a final failure instead.
        /// </summary>
        private void Retain(Batch batch)
        {
            lock (_semaphoreLock)
            {
                if (!_disposed)
                {
                    _retryBatches.Enqueue(batch);
                    return;
                }
            }
            (_requestHandler as IOutcomeRequestHandler)?.FailRetained(batch);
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
            bool shouldDispose = false;
            lock (_semaphoreLock)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                if (_semaphoreUsers == 0 && !_semaphoreDisposed)
                {
                    _semaphoreDisposed = true;
                    shouldDispose = true;
                }
            }

            Logger.Debug("Disposing AsyncIntervalFlushHandler");
            _timer?.Dispose();
            _continue?.Cancel();
            // Give every retained batch one final outcome. Retain() handles batches that a worker returns later.
            var outcomeHandler = _requestHandler as IOutcomeRequestHandler;
            if (outcomeHandler != null)
            {
                outcomeHandler.Close();
                Batch retained;
                while (_retryBatches.TryDequeue(out retained))
                {
                    outcomeHandler.FailRetained(retained);
                }
            }
            if (shouldDispose)
            {
#if !NET35
                _semaphore?.Dispose();
#endif
            }
        }

    }
}
