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
    }
}
