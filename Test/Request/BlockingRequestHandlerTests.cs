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
using RudderStack.Model;
using RudderStack.Request;

namespace RudderStack.Test.Request
{
    [TestFixture]
    public class BlockingRequestHandlerTests
    {
        [Test]
        public async Task FailedEventCarriesStatusCodeStatusTextAndServerReason()
        {
            var mockHttp = new Mock<HttpMessageHandler>(MockBehavior.Strict);
            mockHttp.Protected().Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            ).ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                ReasonPhrase = "Unauthorized",
                Content = new StringContent("{\"error\":\"invalid write key\"}", Encoding.UTF8, "application/json")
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
            APIException captured = null;
            client.Failed += (action, ex) => captured = ex as APIException;

            var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(10), new HttpClient(mockHttp.Object), new Backo(max: 5000, jitter: 0));
            var batch = new Batch("key", new List<BaseAction> { new Track("user-1", "TestEvent", null, null) });

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var outcome = await handler.MakeRequestWithOutcome(batch, TimeSpan.FromMilliseconds(150));
            watch.Stop();

            Assert.AreEqual(BatchRequestOutcome.RetryableFailure, outcome);
            Assert.Less(watch.ElapsedMilliseconds, 1000);
            Assert.IsNotNull(captured);
            client.Dispose();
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
            client.Dispose();
        }
    }
}
