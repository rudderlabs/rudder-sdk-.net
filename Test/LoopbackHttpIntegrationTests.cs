using Newtonsoft.Json.Linq;
using NUnit.Framework;
using RudderStack.Exception;
using RudderStack.Model;
using RudderStack.Request;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace RudderStack.Test
{
    [TestFixture]
    public class LoopbackHttpIntegrationTests
    {
        private const string WriteKey = "loopback-key";
        private TcpListener _listener;
        private HttpClient _http;
        private RudderClient _client;

        [SetUp]
        public void SetUp()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _http = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(2)
            };
            var config = new RudderConfig(dataPlaneUrl: $"http://{_listener.LocalEndpoint}", flushInterval: 3600);
            var handler = new RequestHandler();
            _client = new RudderClient(WriteKey, config, handler);
            handler.Inner = new BlockingRequestHandler(_client, _http.Timeout, _http,
                new Backo(min: 10, max: 10, jitter: 0));
        }

        // The real handler needs the client for callbacks. Bind it after constructing the client.
        // Forward the outcome API so Flush uses queued delivery and its retry budget.
        private sealed class RequestHandler : IOutcomeRequestHandler
        {
            public BlockingRequestHandler Inner { get; set; }
            public Task MakeRequest(Batch batch) => Inner.MakeRequest(batch);
            public Task<BatchRequestOutcome> MakeRequestWithOutcome(Batch batch, TimeSpan? deadlineBudget) =>
                Inner.MakeRequestWithOutcome(batch, deadlineBudget);
            public bool CanRetryBefore(Batch batch, int remainingMillis) => Inner.CanRetryBefore(batch, remainingMillis);
            public void QueuePendingFailures() => Inner.QueuePendingFailures();
            public void FailRetained(Batch batch) => Inner.FailRetained(batch);
            public void Close() => Inner.Close();
        }

        [TearDown]
        public void TearDown()
        {
            _listener.Stop();
            _client.Dispose();
            _http.Dispose();
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task FlushSendsPendingTrackAndIdentifyInOneAuthenticatedBatch(bool gzip)
        {
            _client.Config.SetGzip(gzip);
            _client.Track("user-1", "Order Completed", new Properties { { "quantity", 2 } });
            _client.Identify("user-1", new Traits { { "plan", "pro" } });

            Assert.That(_listener.Pending(), Is.False);
            var requests = await FlushAndCapture(HttpStatusCode.OK, gzip);

            Assert.That(requests, Has.Count.EqualTo(1));
            Assert.That(_client.Statistics.Succeeded, Is.EqualTo(2));
            var payload = requests[0];
            Assert.That(payload["sentAt"].Type, Is.EqualTo(JTokenType.Date));
            var batch = (JArray)payload["batch"];
            Assert.That(batch, Has.Count.EqualTo(2));
            Assert.That((string)batch[0]["type"], Is.EqualTo("track"));
            Assert.That((string)batch[0]["userId"], Is.EqualTo("user-1"));
            Assert.That((string)batch[0]["event"], Is.EqualTo("Order Completed"));
            Assert.That((int)batch[0]["properties"]["quantity"], Is.EqualTo(2));
            Assert.That((string)batch[1]["type"], Is.EqualTo("identify"));
            Assert.That((string)batch[1]["userId"], Is.EqualTo("user-1"));
            Assert.That((string)batch[1]["traits"]["plan"], Is.EqualTo("pro"));
        }

        [TestCase(HttpStatusCode.ServiceUnavailable)]
        [TestCase(HttpStatusCode.TooManyRequests)]
        public async Task TransientErrorRetriesTheSameBatchAndSucceeds(HttpStatusCode status)
        {
            _client.Track("user-1", "Order Completed");

            var requests = await FlushAndCapture(status);

            Assert.That(requests, Has.Count.EqualTo(2));
            Assert.That((string)requests[0]["batch"][0]["event"], Is.EqualTo("Order Completed"));
            Assert.That(JToken.DeepEquals(requests[0], requests[1]), Is.True);
            Assert.That(_client.Statistics.Succeeded, Is.EqualTo(1));
            Assert.That(_client.Statistics.Failed, Is.Zero);
        }

        [Test]
        public async Task BadRequestReportsFailureWithoutRetrying()
        {
            var failures = new List<(BaseAction Action, System.Exception Error)>();
            _client.Failed += (action, error) => failures.Add((action, error));
            _client.Track("user-1", "Order Completed");

            var requests = await FlushAndCapture(HttpStatusCode.BadRequest);

            Assert.That(requests, Has.Count.EqualTo(1));
            Assert.That(_client.Statistics.Succeeded, Is.Zero);
            Assert.That(_client.Statistics.Failed, Is.EqualTo(1));
            Assert.That(failures, Has.Count.EqualTo(1));
            var (failed, error) = failures[0];
            Assert.That(failed, Is.TypeOf<Track>());
            Assert.That(failed.MessageId, Is.EqualTo((string)requests[0]["batch"][0]["messageId"]));
            Assert.That(error, Is.TypeOf<APIException>());
            var failure = (APIException)error;
            Assert.That(failure.StatusCode, Is.EqualTo(400));
            Assert.That(failure.Reason, Is.EqualTo("invalid event"));
            Assert.That(failure.Kind, Is.EqualTo(DeliveryFailureKind.Terminal));
            Assert.That(failure.IsFinal, Is.True);
            Assert.That(failure.Attempts, Is.EqualTo(1));
            Assert.That(failure.RetryReason, Is.EqualTo("server-400"));
        }

        private async Task<List<JObject>> FlushAndCapture(HttpStatusCode firstStatus, bool gzip = true)
        {
            var requests = new List<JObject>();
            var timeout = Task.Delay(TimeSpan.FromSeconds(10));
            Task<TcpClient> accept = null;
            var flush = Task.Run(_client.Flush);
            try
            {
                while (!flush.IsCompleted)
                {
                    accept = _listener.AcceptTcpClientAsync();
                    var completed = await Task.WhenAny(flush, accept, timeout);
                    if (completed == flush) break;
                    Assert.That(completed, Is.SameAs(accept), "Timed out waiting for Flush or an HTTP request");

                    using var connection = await accept;
                    accept = null;
                    connection.ReceiveTimeout = 2000;
                    connection.SendTimeout = 2000;
                    using var stream = connection.GetStream();
                    requests.Add(ReadRequest(stream, gzip));
                    var status = requests.Count == 1 ? firstStatus : HttpStatusCode.OK;
                    var body = status == HttpStatusCode.BadRequest ? "{\"error\":\"invalid event\"}" : "";
                    var response = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {(int)status} {status}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                    stream.Write(response, 0, response.Length);
                }
            }
            finally
            {
                // A failed wire assertion must also release the sender before teardown.
                _listener.Stop();
                if (accept != null)
                {
                    // Flush can finish while the server is waiting for a possible retry.
                    try
                    {
                        (await accept).Dispose();
                    }
                    catch (ObjectDisposedException) { }
                    catch (SocketException e) when (e.SocketErrorCode == SocketError.OperationAborted ||
                                                    e.SocketErrorCode == SocketError.Interrupted)
                    { }
                }
                await Task.WhenAny(flush, timeout);
            }
            await flush;
            return requests;
        }

        private static JObject ReadRequest(NetworkStream stream, bool expectGzip)
        {
            // Latin-1 maps each byte to one character, including buffered gzip bytes after the headers.
            using var reader = new StreamReader(stream, Encoding.Latin1, false, 1024, leaveOpen: true);
            Assert.That(reader.ReadLine(), Is.EqualTo("POST /v1/batch HTTP/1.1"));
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string line;
            while (!string.IsNullOrEmpty(line = reader.ReadLine()))
            {
                var parts = line.Split(':', 2);
                headers.Add(parts[0], parts[1].Trim());
            }

            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(WriteKey + ":"));
            Assert.That(headers["Authorization"], Is.EqualTo("Basic " + credentials));
            Assert.That(headers["Content-Type"], Is.EqualTo("application/json"));
            headers.TryGetValue("Content-Encoding", out var encoding);
            Assert.That(encoding, Is.EqualTo(expectGzip ? "gzip" : null));

            var body = new char[int.Parse(headers["Content-Length"])];
            Assert.That(reader.ReadBlock(body, 0, body.Length), Is.EqualTo(body.Length));
            using var bytes = new MemoryStream(Encoding.Latin1.GetBytes(body));
            using var gzip = encoding == "gzip" ? new GZipStream(bytes, CompressionMode.Decompress) : null;
            using var json = new StreamReader((Stream)gzip ?? bytes);
            return JObject.Parse(json.ReadToEnd());
        }
    }
}
