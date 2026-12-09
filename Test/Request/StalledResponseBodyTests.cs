using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using RudderStack.Exception;
using RudderStack.Model;
using RudderStack.Request;

namespace RudderStack.Test.Request
{
    // Uses a real loopback server that sends the status line and headers at once and then
    // never sends the declared body, so the SDK must bound the body read itself.
    [TestFixture]
    public class StalledResponseBodyTests
    {
        private sealed class StalledBodyServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly string _statusLine;
            private readonly int _headerDelayMillis;
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private int _requests;

            public StalledBodyServer(string statusLine, int headerDelayMillis = 0)
            {
                _statusLine = statusLine;
                _headerDelayMillis = headerDelayMillis;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Task.Run(AcceptLoop);
            }

            public string Url => "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;

            public int Requests => Volatile.Read(ref _requests);

            private async Task AcceptLoop()
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient socket;
                    try
                    {
                        socket = await _listener.AcceptTcpClientAsync();
                    }
                    catch
                    {
                        return;
                    }
                    _ = Task.Run(() => Serve(socket));
                }
            }

            private async Task Serve(TcpClient socket)
            {
                using (socket)
                {
                    var stream = socket.GetStream();
                    var buffer = new byte[8192];
                    var received = new StringBuilder();
                    // Read the request headers; the client sends a small body that is not needed here.
                    while (!received.ToString().Contains("\r\n\r\n"))
                    {
                        int read;
                        try
                        {
                            read = await stream.ReadAsync(buffer, 0, buffer.Length, _stop.Token);
                        }
                        catch
                        {
                            return;
                        }
                        if (read == 0)
                        {
                            return;
                        }
                        received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }
                    Interlocked.Increment(ref _requests);
                    if (_headerDelayMillis > 0)
                    {
                        try
                        {
                            await Task.Delay(_headerDelayMillis, _stop.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                    }
                    var head = Encoding.ASCII.GetBytes(_statusLine + "\r\nContent-Type: application/json\r\nContent-Length: 64\r\n\r\n");
                    await stream.WriteAsync(head, 0, head.Length);
                    await stream.FlushAsync();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }

            public void Dispose()
            {
                _stop.Cancel();
                _listener.Stop();
            }
        }

        private static RudderClient NewClient(string url)
        {
            return new RudderClient("key", new RudderConfig(url).SetTimeout(TimeSpan.FromSeconds(2)));
        }

        [Test]
        public void StalledUnauthorizedBodyIsBoundedByRequestTimeoutAndStaysPermanent()
        {
            using (var server = new StalledBodyServer("HTTP/1.1 401 Unauthorized"))
            {
                var client = NewClient(server.Url);
                APIException captured = null;
                client.Failed += (action, ex) => captured = ex as APIException;

                client.Track("user-1", "StalledUnauthorizedBody");
                var watch = Stopwatch.StartNew();
                client.Flush();
                watch.Stop();

                Assert.Less(watch.ElapsedMilliseconds, 10000, "Flush must not wait for the stalled body beyond the request timeout.");
                Assert.IsNotNull(captured);
                Assert.AreEqual(401, captured.StatusCode);
                Assert.AreEqual("Unauthorized", captured.StatusText);
                Assert.AreEqual(1, server.Requests, "A permanent 401 must not be retried.");
                client.Dispose();
            }
        }

        [Test]
        public void StalledSuccessBodyIsAcceptedOnce()
        {
            using (var server = new StalledBodyServer("HTTP/1.1 200 OK"))
            {
                var client = NewClient(server.Url);
                System.Exception failure = null;
                client.Failed += (action, ex) => failure = ex;

                client.Track("user-1", "StalledSuccessBody");
                var watch = Stopwatch.StartNew();
                client.Flush();
                watch.Stop();

                Assert.Less(watch.ElapsedMilliseconds, 10000);
                Assert.IsNull(failure);
                Assert.AreEqual(1, client.Statistics.Succeeded);
                Assert.AreEqual(1, server.Requests, "An accepted batch must not be sent again.");
                client.Dispose();
            }
        }

        [Test]
        public void ErrorBodyReadSharesTheAttemptDeadline()
        {
            // Headers arrive after 1.6 s of a 2 s request timeout. The body read gets only the 0.4 s that is left.
            using (var server = new StalledBodyServer("HTTP/1.1 401 Unauthorized", 1600))
            {
                var client = NewClient(server.Url);
                APIException captured = null;
                client.Failed += (action, ex) => captured = ex as APIException;

                client.Track("user-1", "SlowHeadersStalledBody");
                var watch = Stopwatch.StartNew();
                client.Flush();
                watch.Stop();

                Assert.Less(watch.ElapsedMilliseconds, 3000, "Headers and body read must share one request timeout.");
                Assert.IsNotNull(captured);
                Assert.AreEqual(401, captured.StatusCode);
                Assert.AreEqual(1, server.Requests);
                client.Dispose();
            }
        }

        [Test]
        public void FirstAttemptRunsWhenBackoffMaxIsZero()
        {
            using (var server = new StalledBodyServer("HTTP/1.1 200 OK"))
            {
                var client = new RudderClient("key", new RudderConfig(server.Url));
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(2), (HttpClient)null, new Backo(max: 0, jitter: 0));
                var batch = new Batch("key", new List<BaseAction> { new Track("user-1", "FirstAttempt", null, null) });

                var outcome = handler.MakeRequestWithOutcome(batch, null).GetAwaiter().GetResult();

                Assert.AreEqual(BatchRequestOutcome.Succeeded, outcome);
                Assert.AreEqual(1, server.Requests);
                client.Dispose();
            }
        }

        [Test]
        public void BatchesDoNotShareTheConfiguredBackoff()
        {
            using (var server = new StalledBodyServer("HTTP/1.1 503 Service Unavailable"))
            {
                var client = new RudderClient("key", new RudderConfig(server.Url));
                var configured = new Backo(min: 10, max: 40, jitter: 0);
                var handler = new BlockingRequestHandler(client, TimeSpan.FromMilliseconds(200), (HttpClient)null, configured);
                var batch = new Batch("key", new List<BaseAction> { new Track("user-1", "OwnBackoff", null, null) });

                var outcome = handler.MakeRequestWithOutcome(batch, null).GetAwaiter().GetResult();

                Assert.AreEqual(BatchRequestOutcome.PermanentFailure, outcome);
                Assert.Greater(server.Requests, 1);
                // A concurrent batch reads the configured instance. One batch's retries must not use it up.
                Assert.AreEqual(0, configured.CurrentAttempt);
                Assert.IsFalse(configured.HasReachedMax);
                client.Dispose();
            }
        }
    }
}
