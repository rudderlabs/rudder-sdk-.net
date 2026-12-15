using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Moq.Protected;
using NUnit.Framework;
using RudderStack.Exception;
using RudderStack.Flush;
using Newtonsoft.Json.Linq;
using RudderStack.Model;
using RudderStack.Request;

namespace RudderStack.Test.Request
{
    [TestFixture]
    public class BlockingRequestHandlerTests
    {
        [TestCase("{\"error\":null,\"message\":\"invalid write key\"}")]
        [TestCase("{\"error\":\" \",\"message\":\"invalid write key\"}")]
        [TestCase("{\"error\":\"invalid write key\"}")]
        public async Task FailedEventCarriesStatusCodeStatusTextAndServerReason(string body)
        {
            var mockHttp = new Mock<HttpMessageHandler>(MockBehavior.Strict);
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            ).ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                ReasonPhrase = "Unauthorized",
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });

            var client = new RudderClient("bad-key", new RudderConfig("https://dataplane.test"));
            APIException captured = null;
            client.Failed += (action, ex) => captured = ex as APIException;

            var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(5), new HttpClient(mockHttp.Object), new Backo(max: 500, jitter: 0));
            var batch = new Batch("bad-key", new List<BaseAction> { new Track("user-1", "TestEvent", null, null) });

            await handler.MakeRequest(batch);

            Assert.IsNotNull(captured);
            Assert.AreEqual(401, captured.StatusCode);
            Assert.AreEqual("401", captured.Code);
            Assert.AreEqual("Unauthorized", captured.StatusText);
            Assert.AreEqual("invalid write key", captured.Reason);
            StringAssert.Contains("401", captured.Message);
            StringAssert.Contains("Unauthorized", captured.Message);
            StringAssert.Contains("invalid write key", captured.Message);
            client.Dispose();
        }

        [Test]
        public async Task FailedEventCarriesTransportReasonWhenUnreachable()
        {
            var mockHttp = new Mock<HttpMessageHandler>(MockBehavior.Strict);
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            ).ThrowsAsync(new HttpRequestException("Connection refused"));

            var client = new RudderClient("key", new RudderConfig("https://dataplane.test"));
            APIException captured = null;
            client.Failed += (action, ex) => captured = ex as APIException;

            var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(5), new HttpClient(mockHttp.Object), new Backo(max: 200, jitter: 0));
            var batch = new Batch("key", new List<BaseAction> { new Track("user-1", "TestEvent", null, null) });

            await handler.MakeRequest(batch);

            Assert.IsNotNull(captured);
            Assert.AreEqual(0, captured.StatusCode);
            Assert.AreEqual("Connection refused", captured.Reason);
            Assert.IsInstanceOf<HttpRequestException>(captured.InnerException);
            StringAssert.Contains("Connection refused", captured.Message);
            client.Dispose();
        }

        [Test]
        public async Task PreservesServerInvalidJsonDetailInReason()
        {
            var mockHttp = new Mock<HttpMessageHandler>(MockBehavior.Strict);
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            ).ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                ReasonPhrase = "Bad Request",
                Content = new StringContent("{\"error\":\"Invalid JSON: events[0].context must be an object\"}", Encoding.UTF8, "application/json")
            });

            var client = new RudderClient("key", new RudderConfig("https://dataplane.test"));
            APIException captured = null;
            client.Failed += (action, ex) => captured = ex as APIException;

            var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(5), new HttpClient(mockHttp.Object), new Backo(max: 200, jitter: 0));
            var batch = new Batch("key", new List<BaseAction> { new Track("user-1", "TestEvent", null, null) });

            var outcome = await handler.MakeRequestWithOutcome(batch, null);

            Assert.AreEqual(BatchRequestOutcome.PermanentFailure, outcome);
            Assert.IsNotNull(captured);
            Assert.AreEqual(400, captured.StatusCode);
            Assert.AreEqual("Invalid JSON: events[0].context must be an object", captured.Reason);
            client.Dispose();
        }

        [Test]
        public async Task CancelsStalledHttpRequestWhenDeadlineBudgetExpires()
        {
            var mockHttp = new Mock<HttpMessageHandler>(MockBehavior.Strict);
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            ).Returns(async (HttpRequestMessage req, CancellationToken ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });

            var client = new RudderClient("key", new RudderConfig("https://dataplane.test"));
            var captured = new TaskCompletionSource<APIException>();
            client.Failed += (action, ex) => captured.TrySetResult((APIException)ex);

            var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(10), new HttpClient(mockHttp.Object), new Backo(max: 5000, jitter: 0));
            var batch = new Batch("key", new List<BaseAction> { new Track("user-1", "TestEvent", null, null) });

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var outcome = await handler.MakeRequestWithOutcome(batch, TimeSpan.FromMilliseconds(150));
            watch.Stop();

            handler.QueuePendingFailures();
            Assert.AreEqual(BatchRequestOutcome.RetryableFailure, outcome);
            Assert.Less(watch.ElapsedMilliseconds, 1000);
            Assert.IsFalse((await captured.Task.WaitAsync(TimeSpan.FromSeconds(3))).IsFinal);
            client.Dispose();
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task Retains408AcrossFlushesThenReportsOneFinalOutcome(bool recover)
        {
            var ids = new List<string>();
            var attemptTimes = new List<long>();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var mockHttp = new Mock<HttpMessageHandler>();
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Returns(async (HttpRequestMessage request, CancellationToken token) =>
                {
                    var json = JObject.Parse(await request.Content.ReadAsStringAsync());
                    ids.Add((string)json["batch"][0]["messageId"]);
                    attemptTimes.Add(watch.ElapsedMilliseconds);
                    if (ids.Count == 1)
                    {
                        var response = new HttpResponseMessage(HttpStatusCode.RequestTimeout);
                        response.Headers.TryAddWithoutValidation("Retry-After", "1");
                        return response;
                    }
                    if (recover) return new HttpResponseMessage(HttpStatusCode.OK);
                    // The last attempt fails before receiving headers.
                    throw new HttpRequestException("offline");
                });

            var config = new RudderConfig("https://dataplane.test", gzip: false);
            using (var client = new RudderClient("key", config))
            using (var http = new HttpClient(mockHttp.Object))
            {
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(1), http,
                    new Backo(min: 200, max: 200, jitter: 0));
                var failures = new List<APIException>();
                var notified = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.Failed += (action, ex) =>
                {
                    failures.Add((APIException)ex);
                    notified.TrySetResult(true);
                };
                using (var flush = new AsyncIntervalFlushHandler(new SimpleBatchFactory("key"), handler,
                    100, 1, 60000, 1, flushWaitTimeoutMillis: 100))
                {
                    var track = new Track("user", "event", null, null);
                    await flush.Process(track);
                    await flush.FlushAsync();
                    Assert.AreEqual(1, ids.Count);
                    await notified.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    var pending = failures[0];
                    Assert.AreEqual(DeliveryFailureKind.Retrying, pending.Kind);
                    Assert.IsFalse(pending.IsFinal);
                    Assert.AreEqual(1, pending.Attempts);
                    Assert.AreEqual("server-408", pending.RetryReason);
                    Assert.AreEqual(0, client.Statistics.Failed);

                    await flush.PerformFlush();
                    Assert.GreaterOrEqual(attemptTimes[1] - attemptTimes[0], 999);
                    await flush.FlushAsync();
                    Assert.That(ids, Is.All.EqualTo(track.MessageId));
                    Assert.AreEqual(track.MessageId, ids[0]);
                    Assert.AreEqual(recover ? 2 : 10, ids.Count);
                    Assert.AreEqual(recover ? 1 : 2, failures.Count);
                    Assert.AreEqual(recover ? 1 : 0, client.Statistics.Succeeded);
                    Assert.AreEqual(recover ? 0 : 1, client.Statistics.Failed);
                    if (!recover)
                    {
                        var final = failures[1];
                        Assert.AreEqual(DeliveryFailureKind.RetryExhausted, final.Kind);
                        Assert.IsTrue(final.IsFinal);
                        Assert.AreEqual(ids.Count, final.Attempts);
                        Assert.Greater(final.Elapsed, pending.Elapsed);
                        Assert.AreEqual(0, final.StatusCode);
                        Assert.IsEmpty(final.StatusText);
                        Assert.AreEqual("offline", final.Reason);
                    }
                }
            }
        }

        [Test]
        public async Task FlushSendsReadyBatchWhenAnotherBatchHasALaterRetry()
        {
            var sends = 0;
            var mockHttp = new Mock<HttpMessageHandler>();
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(() =>
                {
                    if (++sends > 1) return new HttpResponseMessage(HttpStatusCode.OK);
                    var response = new HttpResponseMessage(HttpStatusCode.RequestTimeout);
                    response.Headers.TryAddWithoutValidation("Retry-After", "90");
                    return response;
                });
            using (var client = new RudderClient("key", new RudderConfig("https://dataplane.test")))
            using (var http = new HttpClient(mockHttp.Object))
            {
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(1), http, new Backo());
                using (var flush = new AsyncIntervalFlushHandler(new SimpleBatchFactory("key"), handler,
                    100, 1, 60000, 1))
                {
                    var notified = new TaskCompletionSource<string>();
                    client.Failed += (action, ex) => notified.TrySetResult(action.MessageId);
                    client.Succeeded += action => throw new InvalidOperationException("test hook failure");
                    var deferred = new Track("user", "deferred", null, null);
                    await flush.Process(deferred);
                    await flush.Process(new Track("user", "ready", null, null));
                    await flush.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.AreEqual(2, sends);
                    Assert.AreEqual(1, client.Statistics.Succeeded);
                    Assert.AreEqual(0, client.Statistics.Failed);
                    Assert.AreEqual(deferred.MessageId, await notified.Task.WaitAsync(TimeSpan.FromSeconds(3)));
                }
            }
        }

        [TestCase(true, true)]
        [TestCase(false, false)]
        public async Task BlockedRetryHandlerDoesNotExtendFlushOrOvertakeFinalOutcome(bool synchronous, bool recover)
        {
            var startedRetry = new TaskCompletionSource<bool>();
            var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var mockHttp = new Mock<HttpMessageHandler>();
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Returns(() =>
                {
                    if (++calls == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                    startedRetry.SetResult(true);
                    return response.Task;
                });
            using (var client = new RudderClient("key", new RudderConfig("https://dataplane.test")))
            using (var http = new HttpClient(mockHttp.Object))
            using (var release = new ManualResetEventSlim())
            {
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(5), http,
                    new Backo(min: 1, jitter: 0));
                using (var flush = new AsyncIntervalFlushHandler(new SimpleBatchFactory("key"), handler,
                    100, 1, 60000, 1, flushWaitTimeoutMillis: 100))
                {
                    var entered = new TaskCompletionSource<APIException>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var notifications = new System.Collections.Concurrent.ConcurrentQueue<string>();
                    client.Succeeded += action => notifications.Enqueue("Succeeded");
                    client.Failed += (action, ex) =>
                    {
                        var failure = (APIException)ex;
                        if (!failure.IsFinal)
                        {
                            notifications.Enqueue("Retrying");
                            entered.TrySetResult(failure);
                            flush.Flush(); // Reentrant flush shares this in-progress notification.
                            release.Wait();
                            notifications.Enqueue("Released");
                        }
                        else notifications.Enqueue(failure.Kind.ToString());
                    };
                    await flush.Process(new Track("user", "event", null, null));
                    var worker = flush.PerformFlush();
                    await startedRetry.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    var foreground = synchronous ? Task.Run(flush.Flush) : Task.Run(flush.FlushAsync);
                    try
                    {
                        var failure = await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                        await foreground.WaitAsync(TimeSpan.FromSeconds(1));
                        Assert.AreEqual(DeliveryFailureKind.Retrying, failure.Kind);
                        Assert.AreEqual(503, failure.StatusCode);
                        Assert.AreEqual(2, failure.Attempts);
                        await flush.FlushAsync().WaitAsync(TimeSpan.FromSeconds(1));
                        Assert.AreEqual(0, client.Statistics.Failed);
                        response.SetResult(new HttpResponseMessage(recover ? HttpStatusCode.OK : HttpStatusCode.BadRequest));
                        Assert.ThrowsAsync<TimeoutException>(async () => await worker.WaitAsync(TimeSpan.FromMilliseconds(250)));
                        CollectionAssert.AreEqual(new[] { "Retrying" }, notifications);
                    }
                    finally
                    {
                        release.Set();
                        response.TrySetResult(new HttpResponseMessage(HttpStatusCode.OK));
                        await worker.WaitAsync(TimeSpan.FromSeconds(3));
                        await foreground.WaitAsync(TimeSpan.FromSeconds(3));
                    }
                    Assert.AreEqual(2, calls);
                    CollectionAssert.AreEqual(new[] { "Retrying", "Released", recover ? "Succeeded" : "Terminal" }, notifications);
                    Assert.AreEqual(recover ? 1 : 0, client.Statistics.Succeeded);
                    Assert.AreEqual(recover ? 0 : 1, client.Statistics.Failed);
                }
            }
        }

        [Test]
        public async Task FlushHandsOffSecondBatchWhileFirstBatchHandlerIsBlocked()
        {
            var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var mockHttp = new Mock<HttpMessageHandler>();
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(() =>
                {
                    if (++calls <= 2) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    accepted.SetResult(true);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                });

            using (var client = new RudderClient("key", new RudderConfig("https://dataplane.test")))
            using (var http = new HttpClient(mockHttp.Object))
            using (var release = new ManualResetEventSlim())
            {
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(1), http,
                    new Backo(min: 200, max: 200, jitter: 0));
                using (var flush = new AsyncIntervalFlushHandler(new SimpleBatchFactory("key"), handler,
                    100, 1, 60000, 1, flushWaitTimeoutMillis: 100))
                {
                    var first = new Track("user", "first", null, null);
                    var second = new Track("user", "second", null, null);
                    var secondBatch = new Batch("key", new List<BaseAction> { second });
                    var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var notifications = new System.Collections.Concurrent.ConcurrentQueue<string>();
                    client.Failed += (action, ex) =>
                    {
                        notifications.Enqueue(action.MessageId);
                        if (action == first)
                        {
                            entered.TrySetResult(true);
                            release.Wait();
                        }
                    };
                    client.Succeeded += action => notifications.Enqueue("Succeeded");

                    var slice = TimeSpan.FromMilliseconds(50);
                    await handler.MakeRequestWithOutcome(new Batch("key", new List<BaseAction> { first }), slice);
                    Task retry = null;
                    try
                    {
                        await Task.Run(flush.FlushAsync).WaitAsync(TimeSpan.FromSeconds(1));
                        await entered.Task.WaitAsync(TimeSpan.FromSeconds(1));
                        await handler.MakeRequestWithOutcome(secondBatch, slice);
                        for (var i = 0; i < 10; i++)
                            await flush.FlushAsync().WaitAsync(TimeSpan.FromSeconds(1));

                        retry = handler.MakeRequestWithOutcome(secondBatch, null);
                        await accepted.Task.WaitAsync(TimeSpan.FromSeconds(2));
                        CollectionAssert.AreEqual(new[] { first.MessageId }, notifications);
                    }
                    finally
                    {
                        release.Set();
                        if (retry != null) await retry.WaitAsync(TimeSpan.FromSeconds(2));
                    }
                    CollectionAssert.AreEqual(new[] { first.MessageId, second.MessageId, "Succeeded" }, notifications);
                }
            }
        }

        [Test]
        public async Task ZeroMaxRetryTimeKeepsTheFullTimeoutForTheFirstAttempt()
        {
            var mockHttp = new Mock<HttpMessageHandler>();
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Returns(async (HttpRequestMessage request, CancellationToken token) =>
                {
                    await Task.Delay(100, token);
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("down") };
                });
            using (var client = new RudderClient("key", new RudderConfig("https://dataplane.test")
                .SetMaxRetryTime(TimeSpan.Zero)))
            using (var http = new HttpClient(mockHttp.Object))
            {
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(5), http, new Backo(jitter: 0));
                var batch = new Batch("key", new List<BaseAction> { new Track("user", "event", null, null) });
                APIException failure = null;
                client.Failed += (action, ex) => failure = (APIException)ex;
                Assert.AreEqual(BatchRequestOutcome.PermanentFailure, await handler.MakeRequestWithOutcome(batch, null));
                Assert.AreEqual(503, failure.StatusCode);
                Assert.AreEqual("server-503", failure.RetryReason);
                Assert.AreEqual(DeliveryFailureKind.RetryExhausted, failure.Kind);
                Assert.AreEqual(1, failure.Attempts);
            }
        }

        [Test]
        public async Task EmptyReasonPhraseFallsBackToTheStatusName()
        {
            var mockHttp = new Mock<HttpMessageHandler>();
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.Unauthorized) { ReasonPhrase = "" });
            using (var client = new RudderClient("key", new RudderConfig("https://dataplane.test")))
            using (var http = new HttpClient(mockHttp.Object))
            {
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(1), http, new Backo());
                APIException failure = null;
                client.Failed += (action, ex) => failure = (APIException)ex;
                await handler.MakeRequest(new Batch("key", new List<BaseAction> { new Track("user", "event", null, null) }));
                Assert.AreEqual(401, failure.StatusCode);
                Assert.AreEqual(HttpStatusCode.Unauthorized.ToString(), failure.StatusText);
            }
        }

        [Test]
        public async Task FlushDuringRetryDoesNotRepeatThePreviousFailure()
        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var mockHttp = new Mock<HttpMessageHandler>();
            mockHttp.Protected().SetupSequence<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
                .Returns(() =>
                {
                    started.TrySetResult(true);
                    return response.Task;
                });
            using (var client = new RudderClient("key", new RudderConfig("https://dataplane.test")))
            using (var http = new HttpClient(mockHttp.Object))
            {
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(5), http,
                    new Backo(min: 500, jitter: 0));
                var batch = new Batch("key", new List<BaseAction> { new Track("user", "event", null, null) });
                var reports = 0;
                client.Failed += (action, ex) => Interlocked.Increment(ref reports);
                Assert.AreEqual(BatchRequestOutcome.RetryableFailure,
                    await handler.MakeRequestWithOutcome(batch, TimeSpan.FromMilliseconds(200)));
                using (var flush = new AsyncIntervalFlushHandler(new SimpleBatchFactory("key"), handler,
                    100, 1, 60000, 1, flushWaitTimeoutMillis: 100))
                {
                    await flush.FlushAsync().WaitAsync(TimeSpan.FromSeconds(1));
                    var retry = handler.MakeRequestWithOutcome(batch, null);
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    await flush.FlushAsync().WaitAsync(TimeSpan.FromSeconds(1));
                    response.SetResult(new HttpResponseMessage(HttpStatusCode.OK));
                    // Success waits for all pending reports for this batch.
                    Assert.AreEqual(BatchRequestOutcome.Succeeded, await retry);
                    Assert.AreEqual(1, reports);
                }
                handler.Close();
            }
        }

        [Test]
        public async Task RepeatedFlushWithoutANewAttemptReportsTheFailedAttemptOnce()
        {
            var mockHttp = new Mock<HttpMessageHandler>();
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("down") });
            using (var client = new RudderClient("key", new RudderConfig("https://dataplane.test")))
            using (var http = new HttpClient(mockHttp.Object))
            {
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(1), http,
                    new Backo(min: 10000, jitter: 0));
                var batch = new Batch("key", new List<BaseAction> { new Track("user", "event", null, null) });
                var reports = 0;
                client.Failed += (action, ex) => Interlocked.Increment(ref reports);
                Assert.AreEqual(BatchRequestOutcome.RetryableFailure,
                    await handler.MakeRequestWithOutcome(batch, TimeSpan.FromMilliseconds(200)));

                handler.QueuePendingFailures();
                await Task.Delay(200);
                handler.QueuePendingFailures();
                await Task.Delay(200);

                Assert.AreEqual(1, reports);
                handler.Close();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ClosedHandlerCountsLossBeforeReportingOneFinalFailure(bool pendingReport)
        {
            var mockHttp = new Mock<HttpMessageHandler>();
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("down") });
            using (var client = new RudderClient("key", new RudderConfig("https://dataplane.test")))
            using (var http = new HttpClient(mockHttp.Object))
            {
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(1), http,
                    new Backo(min: 10000, jitter: 0));
                var batch = new Batch("key", new List<BaseAction> { new Track("user", "event", null, null) });
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var final = new TaskCompletionSource<APIException>(TaskCreationOptions.RunContinuationsAsynchronously);
                int retrying = 0, finals = 0, callbackThread = 0;
                client.Failed += (action, ex) =>
                {
                    var failure = (APIException)ex;
                    if (!failure.IsFinal)
                    {
                        Interlocked.Increment(ref retrying);
                        entered.TrySetResult(true);
                        release.Task.Wait(TimeSpan.FromSeconds(10));
                        return;
                    }
                    callbackThread = Thread.CurrentThread.ManagedThreadId;
                    Interlocked.Increment(ref finals);
                    final.TrySetResult(failure);
                };
                Assert.AreEqual(BatchRequestOutcome.RetryableFailure,
                    await handler.MakeRequestWithOutcome(batch, TimeSpan.FromMilliseconds(200)));

                // A blocked retrying callback prevents the final report from starting.
                // Counting inside that final report would leave the count at zero.
                if (pendingReport)
                {
                    handler.QueuePendingFailures();
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                }
                var caller = Thread.CurrentThread.ManagedThreadId;
                try
                {
                    handler.Close();
                    handler.QueuePendingFailures();
                    handler.FailRetained(batch);
                    if (pendingReport) Assert.IsFalse(final.Task.IsCompleted);
                    Assert.AreEqual(1, client.Statistics.Failed);
                    handler.FailRetained(batch);
                }
                finally
                {
                    release.TrySetResult(true);
                }
                var failure = await final.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if (!pendingReport) Assert.AreNotEqual(caller, callbackThread);
                Assert.AreEqual(pendingReport ? 1 : 0, retrying);
                Assert.AreEqual(1, finals);
                Assert.AreEqual(DeliveryFailureKind.RetryExhausted, failure.Kind);
                Assert.AreEqual(503, failure.StatusCode);
                Assert.AreEqual(1, client.Statistics.Failed);
                Assert.IsFalse(handler.CanRetryBefore(batch, int.MaxValue));
            }
        }

        [Test]
        public async Task DisposedBatchWithoutAnAttemptHasNoRetryReason()
        {
            var mockHttp = new Mock<HttpMessageHandler>();
            using (var client = new RudderClient("key", new RudderConfig("https://dataplane.test")))
            using (var http = new HttpClient(mockHttp.Object))
            {
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(1), http, new Backo());
                var batch = new Batch("key", new List<BaseAction> { new Track("user", "event", null, null) });
                var failure = new TaskCompletionSource<APIException>();
                client.Failed += (action, ex) => failure.TrySetResult((APIException)ex);
                Assert.AreEqual(BatchRequestOutcome.RetryableFailure,
                    await handler.MakeRequestWithOutcome(batch, TimeSpan.Zero));

                handler.Close();
                handler.FailRetained(batch);

                var final = await failure.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.AreEqual(DeliveryFailureKind.RetryExhausted, final.Kind);
                Assert.AreEqual(0, final.Attempts);
                Assert.IsEmpty(final.RetryReason);
                mockHttp.Protected().Verify("SendAsync", Times.Never(),
                    ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
            }
        }

        [Test]
        public async Task ExpiredRetainedBatchReportsLatestFailureWithoutAnotherRequest()
        {
            var mockHttp = new Mock<HttpMessageHandler>();
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("down")
                });
            using (var client = new RudderClient("key", new RudderConfig("https://dataplane.test")
                .SetMaxRetryTime(TimeSpan.FromMilliseconds(400))))
            using (var http = new HttpClient(mockHttp.Object))
            {
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(1), http,
                    new Backo(min: 200, jitter: 0));
                var batch = new Batch("key", new List<BaseAction> { new Track("user", "event", null, null) });
                APIException failure = null;
                client.Failed += (action, ex) => failure = (APIException)ex;
                Assert.AreEqual(BatchRequestOutcome.RetryableFailure,
                    await handler.MakeRequestWithOutcome(batch, TimeSpan.FromMilliseconds(100)));
                await Task.Delay(450);
                Assert.AreEqual(BatchRequestOutcome.PermanentFailure, await handler.MakeRequestWithOutcome(batch, null));
                Assert.AreEqual(DeliveryFailureKind.RetryExhausted, failure.Kind);
                Assert.AreEqual(1, failure.Attempts);
                Assert.AreEqual(503, failure.StatusCode);
                Assert.AreEqual("down", failure.Reason);
                mockHttp.Protected().Verify("SendAsync", Times.Once(),
                    ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
            }
        }

        private sealed class DiagnosticStream : System.IO.MemoryStream
        {
            internal long BytesRead;
            internal DiagnosticStream() : base(new byte[128 * 1024]) { }

            protected override void Dispose(bool disposing)
            {
                if (CanRead) BytesRead = Position;
                base.Dispose(disposing);
            }
        }

        [Test]
        public async Task ErrorBodyReadStopsAt64KiB()
        {
            var body = new DiagnosticStream();
            var mockHttp = new Mock<HttpMessageHandler>();
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(body) });
            using (var client = new RudderClient("key", new RudderConfig("https://dataplane.test")))
            using (var http = new HttpClient(mockHttp.Object))
            {
                APIException failure = null;
                client.Failed += (action, ex) => failure = (APIException)ex;
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(1), http, new Backo());
                await handler.MakeRequest(new Batch("key", new List<BaseAction> { new Track("user", "event", null, null) }));
                Assert.AreEqual(64 * 1024, body.BytesRead);
                Assert.AreEqual(64 * 1024, failure.Reason.Length);
                Assert.AreEqual(DeliveryFailureKind.Terminal, failure.Kind);
            }
        }

        private sealed class SlowBodyContent : HttpContent
        {
            private readonly int _delayMillis;

            public SlowBodyContent(int delayMillis)
            {
                _delayMillis = delayMillis;
            }

            protected override async Task SerializeToStreamAsync(System.IO.Stream stream, TransportContext context)
            {
                await Task.Delay(_delayMillis);
                var bytes = Encoding.UTF8.GetBytes("{\"error\":\"late\"}");
                await stream.WriteAsync(bytes, 0, bytes.Length);
            }

            protected override bool TryComputeLength(out long length)
            {
                length = -1;
                return false;
            }
        }

        [Test]
        public async Task SlowResponseBodyPreserves200SuccessAnd401PermanentFailure()
        {
            var statusToReturn = HttpStatusCode.OK;
            var mockHttp = new Mock<HttpMessageHandler>(MockBehavior.Strict);
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            ).ReturnsAsync(() => new HttpResponseMessage(statusToReturn)
            {
                ReasonPhrase = statusToReturn == HttpStatusCode.OK ? "OK" : "Unauthorized",
                Content = new SlowBodyContent(1500)
            });

            var client = new RudderClient("key", new RudderConfig("https://dataplane.test"));
            APIException captured = null;
            client.Failed += (action, ex) => captured = ex as APIException;

            var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(5), new HttpClient(mockHttp.Object), new Backo(max: 200, jitter: 0));
            var batch1 = new Batch("key", new List<BaseAction> { new Track("user-1", "OkSlowBody", null, null) });
            var okOutcome = await handler.MakeRequestWithOutcome(batch1, TimeSpan.FromMilliseconds(150));

            Assert.AreEqual(BatchRequestOutcome.Succeeded, okOutcome);
            Assert.IsNull(captured);

            statusToReturn = HttpStatusCode.Unauthorized;
            var batch2 = new Batch("key", new List<BaseAction> { new Track("user-1", "UnauthSlowBody", null, null) });
            var unauthOutcome = await handler.MakeRequestWithOutcome(batch2, TimeSpan.FromMilliseconds(150));

            Assert.AreEqual(BatchRequestOutcome.PermanentFailure, unauthOutcome);
            Assert.IsNotNull(captured);
            Assert.AreEqual(401, captured.StatusCode);
            Assert.AreEqual("Unauthorized", captured.StatusText);
            Assert.IsEmpty(captured.Reason);
            Assert.IsNotNull(captured.InnerException);
            client.Dispose();
        }
    }
}
