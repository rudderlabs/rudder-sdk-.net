using NUnit.Framework;
using RudderStack.Exception;
using RudderStack.Model;
using RudderStack.Request;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace RudderStack.Test.Request
{
    // Real loopback server: sends the status line and headers, then either stalls the declared
    // body or completes it after a delay. The SDK must classify from the received status.
    [TestFixture]
    public class StalledResponseBodyTests
    {
        private sealed class LoopbackServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly string _statusLine;
            private readonly int _headerDelayMillis;
            private readonly bool _sendBody;
            private readonly string _body;
            private readonly int _trickleIntervalMillis;
            private readonly ManualResetEvent _stop = new ManualResetEvent(false);
            private readonly List<TcpClient> _sockets = new List<TcpClient>();
            private int _requests;
            internal readonly List<string> AuthorizationHeaders = new List<string>();

            // trickleIntervalMillis > 0 sends the declared body one byte at a time at that interval.
            public LoopbackServer(string statusLine, int headerDelayMillis, bool sendBody, int trickleIntervalMillis = 0, string body = "{\"ok\":true}")
            {
                _statusLine = statusLine;
                _headerDelayMillis = headerDelayMillis;
                _sendBody = sendBody;
                _body = body;
                _trickleIntervalMillis = trickleIntervalMillis;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                new Thread(AcceptLoop) { IsBackground = true }.Start();
            }

            public string Url
            {
                get { return "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port; }
            }

            public int Requests
            {
                get { return Thread.VolatileRead(ref _requests); }
            }

            private void AcceptLoop()
            {
                while (true)
                {
                    TcpClient socket;
                    try
                    {
                        socket = _listener.AcceptTcpClient();
                    }
                    catch
                    {
                        return;
                    }
                    lock (_sockets)
                    {
                        _sockets.Add(socket);
                    }
                    new Thread(() => Serve(socket)) { IsBackground = true }.Start();
                }
            }

            private void Serve(TcpClient socket)
            {
                try
                {
                    var stream = socket.GetStream();
                    var buffer = new byte[8192];
                    var received = new StringBuilder();
                    while (received.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0)
                    {
                        int read = stream.Read(buffer, 0, buffer.Length);
                        if (read == 0)
                        {
                            return;
                        }
                        received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }
                    var headers = received.ToString().Split(new[] { "\r\n" }, StringSplitOptions.None);
                    lock (AuthorizationHeaders)
                    {
                        foreach (var header in headers)
                        {
                            if (header.Length == 0) break;
                            if (header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                                AuthorizationHeaders.Add(header.Substring("Authorization:".Length).Trim());
                        }
                    }
                    Interlocked.Increment(ref _requests);
                    if (_statusLine == null || _stop.WaitOne(_headerDelayMillis))
                    {
                        _stop.WaitOne();
                        return;
                    }
                    var body = _body;
                    var head = Encoding.ASCII.GetBytes(_statusLine + "\r\nContent-Type: application/json\r\nContent-Length: " +
                        (_sendBody ? body.Length : 64) + "\r\nConnection: close\r\n\r\n");
                    stream.Write(head, 0, head.Length);
                    stream.Flush();
                    if (_sendBody)
                    {
                        var bytes = Encoding.ASCII.GetBytes(body);
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush();
                        return;
                    }
                    if (_trickleIntervalMillis > 0)
                    {
                        for (var i = 0; i < 64; i++)
                        {
                            if (_stop.WaitOne(_trickleIntervalMillis))
                            {
                                return;
                            }
                            stream.WriteByte((byte)'x');
                            stream.Flush();
                        }
                        return;
                    }
                    _stop.WaitOne();
                }
                catch
                {
                    // Client aborted the connection.
                }
                finally
                {
                    socket.Close();
                }
            }

            public void Dispose()
            {
                _stop.Set();
                _listener.Stop();
                lock (_sockets)
                {
                    foreach (var socket in _sockets)
                    {
                        socket.Close();
                    }
                    _sockets.Clear();
                }
            }
        }

        private static RudderClient NewClient(string url)
        {
            return new RudderClient("key", new RudderConfig(url).SetTimeout(TimeSpan.FromSeconds(2)));
        }

        [Test]
        public void StalledSuccessBodyIsAcceptedOnce()
        {
            using (var server = new LoopbackServer("HTTP/1.1 200 OK", 0, false))
            {
                var client = NewClient(server.Url);
                System.Exception failure = null;
                client.Failed += (action, ex) => failure = ex;

                client.Track("user-1", "StalledSuccessBody");
                var watch = Stopwatch.StartNew();
                client.Flush();
                watch.Stop();

                Assert.Less(watch.ElapsedMilliseconds, 15000);
                Assert.IsNull(failure);
                Assert.AreEqual(1, client.Statistics.Succeeded);
                Assert.AreEqual(1, server.Requests, "An accepted batch must not be sent again.");
                client.Dispose();
            }
        }

        // Mono reads the whole error body before it reports the status, unless the SDK turns that off
        // (see HttpClient.DisableMonoErrorBodyBuffering). .NET Framework reports the status first.
        [Test]
        public void StalledUnauthorizedBodyStaysPermanent()
        {
            using (var server = new LoopbackServer("HTTP/1.1 401 Unauthorized", 0, false))
            {
                var client = NewClient(server.Url);
                APIException captured = null;
                client.Failed += (action, ex) => captured = ex as APIException;

                client.Track("user-1", "StalledUnauthorizedBody");
                var watch = Stopwatch.StartNew();
                client.Flush();
                watch.Stop();

                Assert.Less(watch.ElapsedMilliseconds, 5000, "The 2 s request timeout must end the stalled body read.");
                Assert.IsNotNull(captured);
                Assert.AreEqual(401, captured.StatusCode);
                Assert.IsEmpty(captured.Reason);
                Assert.AreEqual(1, server.Requests, "A permanent 401 must not be retried.");
                client.Dispose();
            }
        }

        [Test]
        public void SendsOneBasicAuthorizationHeaderPerRequest()
        {
            using (var server = new LoopbackServer("HTTP/1.1 200 OK", 0, true))
            using (var client = new RudderClient("key", new RudderConfig(server.Url, async: false)))
            {
                client.Track("user", "first");
                client.Track("user", "second");
                var auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("key:"));
                CollectionAssert.AreEqual(new[] { auth, auth }, server.AuthorizationHeaders);
                Assert.AreEqual(2, client.Statistics.Succeeded);
            }
        }

        [Test]
        public void ReadsAtMost64KiBOfAnErrorBody()
        {
            using (var server = new LoopbackServer("HTTP/1.1 401 Unauthorized", 0, true,
                body: new string('x', 128 * 1024)))
            using (var client = NewClient(server.Url))
            {
                APIException captured = null;
                client.Failed += (action, ex) => captured = (APIException)ex;
                client.Track("user", "large error");
                client.Flush();
                Assert.AreEqual(401, captured.StatusCode);
                Assert.AreEqual(new string('x', 64 * 1024), captured.ServerMessage);
                Assert.AreEqual(1, server.Requests);
            }
        }

        [Test]
        public void ConcurrentAttemptsEachKeepTheirOwnDeadline()
        {
            // The server never sends headers. The 10s request timeout is longer than the 1.5s cycle budget,
            // so only each attempt's own abort timer can end it on time.
            using (var server = new LoopbackServer(null, 0, false))
            {
                var client = new RudderClient("key", new RudderConfig(server.Url));
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(10), (IHttpClient)null, new Backo(max: 500, jitter: 0), 1500);
                var elapsed = new long[2];
                var outcomes = new BatchRequestOutcome[2];
                var workers = new Thread[2];
                for (var i = 0; i < 2; i++)
                {
                    var index = i;
                    workers[i] = new Thread(() =>
                    {
                        var batch = new Batch("key", new List<BaseAction> { new Track("user-1", "Worker" + index, null, null) });
                        var watch = Stopwatch.StartNew();
                        outcomes[index] = handler.MakeRequestWithOutcome(batch, null).GetAwaiter().GetResult();
                        elapsed[index] = watch.ElapsedMilliseconds;
                    });
                }

                workers[0].Start();
                Thread.Sleep(150);
                workers[1].Start();
                workers[0].Join();
                workers[1].Join();

                for (var i = 0; i < 2; i++)
                {
                    Assert.AreEqual(BatchRequestOutcome.RetryableFailure, outcomes[i]);
                    Assert.Less(elapsed[i], 5000, "Attempt " + i + " must end at its own cycle deadline.");
                }
                client.Dispose();
            }
        }

        [Test]
        public void TricklingErrorBodyIsBoundedByRequestTimeout()
        {
            // One body byte every 180 ms resets ReadWriteTimeout on each read. The 1 s request timeout must still end the attempt.
            using (var server = new LoopbackServer("HTTP/1.1 401 Unauthorized", 0, false, 180))
            {
                var client = new RudderClient("key", new RudderConfig(server.Url).SetTimeout(TimeSpan.FromSeconds(1)));
                APIException captured = null;
                client.Failed += (action, ex) => captured = ex as APIException;

                client.Track("user-1", "TricklingBody");
                var watch = Stopwatch.StartNew();
                client.Flush();
                watch.Stop();

                Assert.Less(watch.ElapsedMilliseconds, 3000, "The attempt must end at the request timeout.");
                Assert.IsNotNull(captured);
                Assert.AreEqual(401, captured.StatusCode);
                Assert.AreEqual(1, server.Requests);
                client.Dispose();
            }
        }

        [Test]
        public void FirstAttemptRunsWhenBackoffMaxIsZero()
        {
            using (var server = new LoopbackServer("HTTP/1.1 200 OK", 0, true))
            {
                var client = new RudderClient("key", new RudderConfig(server.Url));
                var handler = new BlockingRequestHandler(client, TimeSpan.FromSeconds(2), (IHttpClient)null, new Backo(max: 0, jitter: 0));
                var batch = new Batch("key", new List<BaseAction> { new Track("user-1", "FirstAttempt", null, null) });

                var outcome = handler.MakeRequestWithOutcome(batch, null).GetAwaiter().GetResult();

                Assert.AreEqual(BatchRequestOutcome.Succeeded, outcome);
                Assert.AreEqual(1, server.Requests);
                client.Dispose();
            }
        }
    }
}
