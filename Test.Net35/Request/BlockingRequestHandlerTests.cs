using Moq;
using NUnit.Framework;
using RudderStack;
using RudderStack.Exception;
using RudderStack.Flush;
using RudderStack.Model;
using RudderStack.Request;
using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;

namespace RudderStack.Test.Request
{
    [TestFixture]
    public class BlockingRequestHandlerTests
    {
        private Mock<IHttpClient> _mockHttpClient;
        private Mock<WebHeaderCollection> _mockHeaders;
        private RudderClient _client;

        private BlockingRequestHandler _handler;

        [SetUp]
        public void Init()
        {
            _mockHttpClient = new Mock<IHttpClient>(MockBehavior.Strict);
            _mockHeaders = new Mock<WebHeaderCollection>(MockBehavior.Strict);
            _mockHeaders.Setup(x => x.Set(It.IsAny<string>(), It.IsAny<string>())).Verifiable();

            _mockHttpClient.Setup(x => x.UploadData(It.IsAny<Uri>(), "POST", It.IsAny<byte[]>())).Returns(new byte[] { });
            _mockHttpClient.Setup(x => x.Headers).Returns(() => _mockHeaders.Object);

            _client = new RudderClient("foo", "https://dataplane.test");
            _handler = new BlockingRequestHandler(_client, new TimeSpan(0, 0, 10), _mockHttpClient.Object, new Backo(max: 500, jitter: 0));
        }


        [Test]
        public void FlushReturnsWhileRetryHandlerIsBlocked()
        {
            ClientThrowWebException(HttpStatusCode.ServiceUnavailable);
            var handler = new BlockingRequestHandler(_client, TimeSpan.FromSeconds(5),
                _mockHttpClient.Object, new Backo(min: 5000, max: 5000, jitter: 0));
            using (var flush = new AsyncIntervalFlushHandler(new SimpleBatchFactory("key"), handler,
                100, 1, 60000, 1, flushWaitTimeoutMillis: 100))
            using (var entered = new ManualResetEvent(false))
            using (var release = new ManualResetEvent(false))
            using (var finished = new ManualResetEvent(false))
            {
                APIException captured = null;
                _client.Failed += (action, ex) =>
                {
                    captured = (APIException)ex;
                    entered.Set();
                    release.WaitOne();
                    finished.Set();
                };
                flush.Process(new Track("user", "event", null, null)).GetAwaiter().GetResult();
                var caller = new Thread(flush.Flush);
                caller.Start();
                try
                {
                    Assert.IsTrue(entered.WaitOne(3000));
                    Assert.IsTrue(caller.Join(1000), "Flush waited for the blocked handler");
                    Assert.AreEqual(DeliveryFailureKind.Retrying, captured.Kind);
                    Assert.IsFalse(captured.IsFinal);
                    Assert.AreEqual(0, _client.Statistics.Failed);
                }
                finally
                {
                    release.Set();
                    caller.Join(3000);
                    finished.WaitOne(3000);
                }
            }
        }

        [Test]
        public void RequestIncludesRequiredHeaders()
        {
            var batch = GetBatch();

            _handler.MakeRequest(batch).GetAwaiter().GetResult();

            _mockHeaders.Verify(x => x.Set("Authorization", It.IsAny<string>()), Times.Once);
            _mockHeaders.Verify(x => x.Set("Content-Type", "application/json; charset=utf-8"), Times.Once);
        }

        [Test]
        public void RequestIncludesGzipHeaderWhenCompressRequestIsTrue()
        {
            var batch = GetBatch();
            _client.Config.SetGzip(true);

            _handler.MakeRequest(batch).GetAwaiter().GetResult();
            _mockHeaders.Verify(x => x.Set("Content-Encoding", "gzip"), Times.Once);
        }

        [Test]
        public void RequestIncludesUserAgentHeader()
        {
            _mockHeaders.Verify(x => x.Set("User-Agent", _client.Config.UserAgent), Times.Once);
        }

        [Test]
        public void MakeRequestWith200StatusCode()
        {
            //Arrange
            var batch = GetBatch();

            //Act
            _handler.MakeRequest(batch).GetAwaiter().GetResult();

            //Assert
            Assert.AreEqual(1, _client.Statistics.Succeeded);
            Assert.AreEqual(0, _client.Statistics.Failed);
            AssertSendAsyncWasCalled();
        }

        [Test]
        public void MakeRequestWith5xxStatusCode()
        {
            var batch = GetBatch();
            ClientThrowWebException(HttpStatusCode.InternalServerError);

            _handler.MakeRequest(batch).GetAwaiter().GetResult();

            Assert.AreEqual(0, _client.Statistics.Succeeded);
            Assert.AreEqual(1, _client.Statistics.Failed);
            AssertSendAsyncWasCalled(4);
        }

        [Test]
        public void MakeRequestWith429StatusCode()
        {
            //Arrange
            var batch = GetBatch();
            ClientThrowWebException((HttpStatusCode)429);

            //Act
            _handler.MakeRequest(batch).GetAwaiter().GetResult();

            //Assert
            Assert.AreEqual(0, _client.Statistics.Succeeded);
            Assert.AreEqual(1, _client.Statistics.Failed);
            AssertSendAsyncWasCalled(4);
        }


        [Test]
        public void MakeRequestWith4xxStatusCode()
        {
            //Arrange
            var batch = GetBatch();
            ClientThrowWebException(HttpStatusCode.NotFound);

            //Act
            _handler.MakeRequest(batch).GetAwaiter().GetResult();

            //Assert
            Assert.AreEqual(0, _client.Statistics.Succeeded);
            Assert.AreEqual(1, _client.Statistics.Failed);
            AssertSendAsyncWasCalled(1);
        }
        [Test]
        public void MakeRequestWithErrorStatusCodeRetryUntilSuccess()
        {
            //Arrange
            MultipleHttpResponseBehavior(
                HttpStatusCode.InternalServerError,
                HttpStatusCode.RequestTimeout,
                (HttpStatusCode)429,
                new byte[] { });

            var batch = GetBatch();

            //Act
            _handler.MakeRequest(batch).GetAwaiter().GetResult();

            //Assert
            Assert.AreEqual(1, _client.Statistics.Succeeded);
            Assert.AreEqual(0, _client.Statistics.Failed);
            AssertSendAsyncWasCalled(4);
        }
        [Test]
        public void MakeRequestWithErrorStatusCodeRetryUntil4xxErrorExcept429()
        {
            //Arrange
            MultipleHttpResponseBehavior(
                HttpStatusCode.InternalServerError,
                HttpStatusCode.NotImplemented,
                (HttpStatusCode)429,
                HttpStatusCode.NotFound);

            var batch = GetBatch();

            //Act
            _handler.MakeRequest(batch).GetAwaiter().GetResult();

            //Assert
            Assert.AreEqual(0, _client.Statistics.Succeeded);
            Assert.AreEqual(1, _client.Statistics.Failed);
            AssertSendAsyncWasCalled(4);
        }


        private void ClientThrowWebException(HttpStatusCode httpStatusCode)
        {
            HttpWebResponse response = Mock.Of<HttpWebResponse>(x => x.StatusCode == httpStatusCode);
            _mockHttpClient
                .Setup(x => x.UploadData(It.IsAny<Uri>(), "POST", It.IsAny<byte[]>()))
                .Throws(new WebException("", null, WebExceptionStatus.UnknownError, response));
        }

        private void MultipleHttpResponseBehavior(params object[] results)
        {
            var seq = _mockHttpClient.SetupSequence(x => x.UploadData(It.IsAny<Uri>(), "POST", It.IsAny<byte[]>()));
            foreach (var r in results)
            {
                if (r is HttpStatusCode httpStatusCode)
                {
                    HttpWebResponse response = Mock.Of<HttpWebResponse>(x => x.StatusCode == httpStatusCode);
                    seq.Throws(new WebException("", null, WebExceptionStatus.UnknownError, response));
                }
                else if (r is byte[] wr)
                    seq.Returns(wr);
            }
        }

        private void AssertSendAsyncWasCalled(int times = 1)
        {
            _mockHttpClient
                .Verify(x => x.UploadData(It.IsAny<Uri>(), "POST", It.IsAny<byte[]>()), Times.Exactly(times));
        }

        private Batch GetBatch()
        {
            return new Batch("", new List<BaseAction> { new Track("user", "TestEvent", null, null) });
        }
    }
}
