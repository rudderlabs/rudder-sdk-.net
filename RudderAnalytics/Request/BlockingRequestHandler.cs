using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Net;
#if NET35
#else
using System.Net.Http;
using System.Net.Http.Headers;
#endif
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RudderStack.Exception;
using RudderStack.Model;
using RudderStack.Stats;
using System.IO;
using System.IO.Compression;
#if NET35
using System.Reflection;
#endif

namespace RudderStack.Request
{
#if NET35
    internal interface IHttpClient
    {
        WebHeaderCollection Headers { get; set; }
        IWebProxy Proxy { get; set; }
        byte[] UploadData(Uri address, string method, byte[] data);
    }

    internal class HttpClient : WebClient, IHttpClient
    {
        private WebRequest _activeRequest;
        private readonly object _responseLock = new object();
        private int _responseStatusCode;
        private string _responseStatusText;
        internal string RetryAfter { get; private set; }

        public TimeSpan Timeout { get; set; }

        /// <summary>
        /// Sends the request and reads only the diagnostic prefix of an error response.
        /// </summary>
        byte[] IHttpClient.UploadData(Uri address, string method, byte[] data)
        {
            var request = GetWebRequest(address);
            request.Method = method;
            request.ContentLength = data.Length;
            using (var upload = request.GetRequestStream())
            {
                upload.Write(data, 0, data.Length);
            }
            using (var response = (HttpWebResponse)GetWebResponse(request))
            {
                if ((int)response.StatusCode >= 200 && (int)response.StatusCode < 300)
                {
                    return new byte[0];
                }

                using (var stream = response.GetResponseStream())
                {
                    return BlockingRequestHandler.ReadDiagnosticPrefix(stream);
                }
            }
        }

        public void ResetCapturedResponse()
        {
            lock (_responseLock)
            {
                _responseStatusCode = 0;
                _responseStatusText = null;
                RetryAfter = null;
            }
        }

        /// <summary>
        /// Returns the HTTP status that arrived with the response headers, before WebClient read the body.
        /// A later body read failure or abort does not change this status.
        /// </summary>
        public bool TryGetCapturedResponse(out int statusCode, out string statusText)
        {
            lock (_responseLock)
            {
                statusCode = _responseStatusCode;
                statusText = _responseStatusText ?? string.Empty;
                return statusCode != 0;
            }
        }

        public void AbortActiveRequest()
        {
            var req = Interlocked.Exchange(ref _activeRequest, null);
            if (req != null)
            {
                try
                {
                    req.Abort();
                }
                catch
                {
                    // Ignore abort races if request already completed.
                }
            }
        }

        public void ClearActiveRequest()
        {
            Interlocked.Exchange(ref _activeRequest, null);
        }

        protected override WebRequest GetWebRequest(Uri address)
        {
            WebRequest w = base.GetWebRequest(address);
            var timeoutMillis = Convert.ToInt32(Timeout.TotalMilliseconds);
            if (timeoutMillis > 0)
            {
                w.Timeout = timeoutMillis;
                var httpRequest = w as HttpWebRequest;
                if (httpRequest != null)
                {
                    // Bound each response-body read as well, not only the wait for headers.
                    httpRequest.ReadWriteTimeout = timeoutMillis;
                }
            }
            DisableMonoErrorBodyBuffering(w as HttpWebRequest);
            Interlocked.Exchange(ref _activeRequest, w);
            return w;
        }

        /// <summary>
        /// Mono's internal <c>HttpWebRequest.ThrowOnError</c>. When it is true (the default), Mono reads the whole
        /// error body before it reports a 4xx or 5xx status, so a stalled error body hides the status.
        /// Null on other runtimes.
        /// </summary>
        private static readonly PropertyInfo MonoThrowOnError = FindMonoThrowOnError();

        private static PropertyInfo FindMonoThrowOnError()
        {
            if (Type.GetType("Mono.Runtime") == null)
            {
                return null;
            }
            try
            {
                var property = typeof(HttpWebRequest).GetProperty("ThrowOnError", BindingFlags.Instance | BindingFlags.NonPublic);
                return property != null && property.PropertyType == typeof(bool) && property.CanWrite ? property : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// On Mono, makes the request return an error response as soon as its headers arrive, like .NET Framework
        /// reports the status. The handler then classifies the captured status. Other runtimes are not changed.
        /// </summary>
        private static void DisableMonoErrorBodyBuffering(HttpWebRequest request)
        {
            if (request == null || MonoThrowOnError == null)
            {
                return;
            }
            try
            {
                MonoThrowOnError.SetValue(request, false, null);
            }
            catch
            {
                // Keep Mono's default behaviour.
            }
        }

        protected override WebResponse GetWebResponse(WebRequest request)
        {
            try
            {
                var response = base.GetWebResponse(request);
                CaptureResponse(response);
                return response;
            }
            catch (WebException ex)
            {
                CaptureResponse(ex.Response);
                throw;
            }
        }

        private void CaptureResponse(WebResponse response)
        {
            var httpResponse = response as HttpWebResponse;
            if (httpResponse == null)
            {
                return;
            }

            try
            {
                var statusCode = (int)httpResponse.StatusCode;
                var statusText = httpResponse.StatusDescription;
                lock (_responseLock)
                {
                    _responseStatusCode = statusCode;
                    RetryAfter = httpResponse.Headers["Retry-After"];
                    _responseStatusText = string.IsNullOrEmpty(statusText) ? httpResponse.StatusCode.ToString() : statusText;
                }
            }
            catch (ObjectDisposedException)
            {
                // The response was closed before its status could be read.
            }
        }
    }
#else
    class WebProxy : System.Net.IWebProxy
    {
        private string _proxy;

        public WebProxy(string proxy)
        {
            _proxy = proxy;
            GetProxy(new Uri(proxy)); // ** What does this do?
        }

        public System.Net.ICredentials Credentials
        {
            get; set;
        }

        public Uri GetProxy(Uri destination)
        {
            if (!String.IsNullOrWhiteSpace(destination.ToString()))
                return destination;
            else
                return new Uri("");
        }

        public bool IsBypassed(Uri host)
        {
            if (!String.IsNullOrWhiteSpace(host.ToString()))
                return true;
            else
                return false;
        }
    }
#endif

    internal class BlockingRequestHandler : IOutcomeRequestHandler
    {
        internal const long DefaultMaxCycleMillis = 45000L;

        /// <summary>
        /// RudderStack client to mark statistics
        /// </summary>
        private readonly RudderClient _client;

        private const int MaxAttempts = 10;
        internal const int DiagnosticByteLimit = 64 * 1024;
        private readonly Backo _backo;
        private readonly Dictionary<Batch, RetryState> _pending = new Dictionary<Batch, RetryState>();

        // One dispatcher per client. Overlapping flushes share the notification for the same attempt.
        private Task _lastNotification;

        // Set when the client is disposed. Then no retry starts and no retrying report is queued.
        private volatile bool _closed;
#if !NET35
        // Only a queued worker calls Close(). Direct sends own their retry waits until
        // they complete. The source has no wait handle or active registration after that.
        private readonly CancellationTokenSource _closing = new CancellationTokenSource();
#endif

        private sealed class RetryState
        {
            internal readonly Stopwatch Age = new Stopwatch();
            internal readonly Backo Backoff;
            internal readonly long LifetimeMillis;
            internal int Attempts;
            internal long NextAttemptMillis;
            internal AttemptResult LastFailure;
            internal AttemptResult ReportedFailure;
            internal Task Notification;

            internal RetryState(Backo backoff, long lifetimeMillis)
            {
                Backoff = backoff;
                LifetimeMillis = lifetimeMillis;
            }

            internal APIException Describe(DeliveryFailureKind kind)
            {
                var failure = LastFailure;
                string detail = failure.Status == 0 ? failure.Error?.Message : failure.Body;
                return new APIException(failure.Status, failure.Text, detail, failure.Error,
                    kind, Attempts, Age.Elapsed, failure.RetryReason);
            }
        }

        private sealed class AttemptResult
        {
            internal int Status;
            internal string Text;
            internal string Body;
            internal long RetryAfterMillis;
            internal System.Exception Error;
            internal bool Accepted => Status >= 200 && Status < 300;
            internal bool Retryable => Status == 0 || Status == 408 || Status == 429 || (Status >= 500 && Status < 600);
            internal string RetryReason
            {
                get
                {
                    if (Status == 401) return "invalid-write-key";
                    if (Status != 0) return "server-" + Status;
                    bool timeout = Error is OperationCanceledException || Error is TimeoutException;
#if NET35
                    var webError = Error as WebException;
                    timeout |= webError != null && (webError.Status == WebExceptionStatus.Timeout ||
                                                    webError.Status == WebExceptionStatus.RequestCanceled);
#endif
                    return timeout ? "client-timeout" : "client-network";
                }
            }
        }

        private readonly long _maxCycleMillis;

#if NET35
        private readonly IHttpClient _httpClient;

        /// <summary>
        /// True when this handler created its own WebClient. WebClient allows one request at a time,
        /// so the handler then gives every attempt its own client, request and abort timer.
        /// </summary>
        private readonly bool _ownsHttpClient;
#else
        private readonly HttpClient _httpClient;
#endif
        /// <summary>
        /// The maximum amount of time to wait before calling
        /// the HTTP flush a timeout failure.
        /// </summary>
        public TimeSpan Timeout { get; set; }

        internal BlockingRequestHandler(RudderClient client, TimeSpan timeout) : this(client, timeout, null,
            new Backo(max: !client.Config.Async && client.Config.MaxRetryTime.HasValue
                ? (int)Math.Min(int.MaxValue, Math.Max(0, client.Config.MaxRetryTime.Value.TotalMilliseconds))
                : 10000, jitter: 5000))
        {
        }
        internal BlockingRequestHandler(RudderClient client, TimeSpan timeout, Backo backo) : this(client, timeout, null, backo)
        {
        }
#if NET35

        internal BlockingRequestHandler(RudderClient client, TimeSpan timeout, IHttpClient httpClient, Backo backo, long maxCycleMillis = DefaultMaxCycleMillis)
#else
        internal BlockingRequestHandler(RudderClient client, TimeSpan timeout, HttpClient httpClient, Backo backo, long maxCycleMillis = DefaultMaxCycleMillis)
#endif
        {
            this._client = client;
            _backo = backo;
            _maxCycleMillis = maxCycleMillis > 0 ? maxCycleMillis : DefaultMaxCycleMillis;

            this.Timeout = timeout;

            if (httpClient != null)
            {
                _httpClient = httpClient;
            }
            // Create HttpClient instance in .Net 3.5
#if NET35
            _ownsHttpClient = httpClient == null;
            if (httpClient == null)
                _httpClient = new HttpClient { Timeout = Timeout };
#else
            var handler = new HttpClientHandler();
#endif

            // Set proxy information
            if (!string.IsNullOrEmpty(_client.Config.Proxy))
            {
#if NET35
                _httpClient.Proxy = new WebProxy(_client.Config.Proxy);
#else
                handler.Proxy = new WebProxy(_client.Config.Proxy);
                handler.UseProxy = true;
#endif
            }

            // Initialize HttpClient instance with given configuration
#if !NET35
            if (httpClient == null)
                _httpClient = new HttpClient(handler) { Timeout = Timeout };
#endif
            // Send user agent in the form of {library_name}/{library_version} as per RFC 7231.
            var szUserAgent = _client.Config.UserAgent;
#if NET35
            _httpClient.Headers.Set("User-Agent", szUserAgent);
#else
            _httpClient.DefaultRequestHeaders.Add("User-Agent", szUserAgent);
#endif
        }

        public Task MakeRequest(Batch batch)
        {
            return Send(batch, null, false);
        }

        public Task<BatchRequestOutcome> MakeRequestWithOutcome(Batch batch, TimeSpan? deadlineBudget)
        {
            return Send(batch, deadlineBudget, true);
        }

        public bool CanRetryBefore(Batch batch, int remainingMillis)
        {
            lock (_pending)
            {
                RetryState state;
                return _pending.TryGetValue(batch, out state) &&
                    Math.Min(state.NextAttemptMillis, state.LifetimeMillis) - state.Age.ElapsedMilliseconds < remainingMillis;
            }
        }

        public void Close()
        {
            // Stop new delay registrations before cancelling and disposing the source.
            lock (_pending)
            {
                if (_closed) return;
                _closed = true;
            }
#if !NET35
            _closing.Cancel();
            _closing.Dispose();
#endif
        }

        public void FailRetained(Batch batch)
        {
            RetryState state;
            Task notification;
            lock (_pending)
            {
                if (!_pending.TryGetValue(batch, out state)) return;
                _pending.Remove(batch);
                state.Age.Stop();
                notification = state.Notification;
            }
            var failure = state.LastFailure != null
                ? state.Describe(DeliveryFailureKind.RetryExhausted)
                : new APIException(0, string.Empty, "The client was disposed before the batch was sent.",
                    new ObjectDisposedException(nameof(RudderClient)), DeliveryFailureKind.RetryExhausted,
                    state.Attempts, state.Age.Elapsed, string.Empty);
            // Record the loss even if the process exits before the callbacks run.
            foreach (var action in batch.batch) _client.Statistics.IncrementFailed();
            Action report = () =>
            {
                try
                {
                    Fail(batch, failure, (long)failure.Elapsed.TotalMilliseconds, alreadyCounted: true);
                }
                catch (System.Exception)
                {
                    // A throwing application log handler must not stop the other final reports.
                }
            };
            // Run handlers on the thread pool, so a blocked handler cannot stall Dispose().
            // Keep the final report after a retrying report that is still queued for the same batch.
            if (notification != null && !notification.IsCompleted)
                notification.ContinueWith(_ => report(), TaskScheduler.Default);
            else
                Task.Factory.StartNew(report, CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default);
        }

        public void QueuePendingFailures()
        {
            if (_closed) return;
            lock (_pending)
            {
                foreach (var entry in _pending)
                {
                    var batch = entry.Key;
                    var state = entry.Value;
                    if (state.LastFailure == null) continue;
                    // Report only the latest new failure, even if the next attempt has started.
                    if (state.ReportedFailure == state.LastFailure) continue;

                    var failure = state.Describe(DeliveryFailureKind.Retrying);
                    Action report = () =>
                    {
                        try
                        {
                            Fail(batch, failure, (long)failure.Elapsed.TotalMilliseconds);
                        }
                        catch (System.Exception)
                        {
                            // Even a throwing application log handler must not break the notification chain.
                        }
                    };
                    state.ReportedFailure = state.LastFailure;
                    _lastNotification = _lastNotification == null || _lastNotification.IsCompleted
                        ? Task.Factory.StartNew(report, CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default)
                        : _lastNotification.ContinueWith(_ => report(), TaskScheduler.Default);
                    state.Notification = _lastNotification;
                }
            }
        }

        private async Task FinishPending(Batch batch, RetryState state)
        {
            Task notification;
            lock (_pending)
            {
                _pending.Remove(batch);
                state.Age.Stop();
                notification = state.Notification;
            }
            // Only the delivery worker waits. Its slot bounds final outcomes behind a blocked handler.
            if (notification != null) await notification.ConfigureAwait(false);
        }

        private async Task<BatchRequestOutcome> Send(Batch batch, TimeSpan? deadlineBudget, bool queued)
        {
            var cycleWatch = Stopwatch.StartNew();
            long cycleMillis = Math.Min(_maxCycleMillis, (long)(deadlineBudget?.TotalMilliseconds ?? _maxCycleMillis));
            RetryState state;
            lock (_pending)
            {
                if (!_pending.TryGetValue(batch, out state))
                {
                    var lifetime = queued
                        ? _client.Config.MaxRetryTime ?? TimeSpan.FromSeconds(300)
                        : TimeSpan.FromMilliseconds(cycleMillis);
                    state = new RetryState(_backo.Copy(), Math.Max(0L, (long)lifetime.TotalMilliseconds));
                    _pending.Add(batch, state);
                }
            }
            try
            {
                Uri uri = new Uri(_client.Config.DataPlaneUrl + "/v1/batch");

                // set the current request time
                batch.SentAt = DateTime.UtcNow.ToString("o");

                string json = JsonConvert.SerializeObject(batch);

                // Basic Authentication
#if NET35
                string authorization = "Basic " + BasicAuthHeader(batch.WriteKey, string.Empty);
                if (!_ownsHttpClient)
                {
                    _httpClient.Headers.Set("Authorization", authorization);
                    _httpClient.Headers.Set("Content-Type", "application/json; charset=utf-8");
                }
#endif
                // Prepare request data;
                var requestData = Encoding.UTF8.GetBytes(json);

                // Compress request data if compression is set
                if (_client.Config.Gzip)
                {
#if NET35
                    if (!_ownsHttpClient)
                    {
                        _httpClient.Headers.Set(HttpRequestHeader.ContentEncoding, "gzip");
                    }
#endif

                    // Compress request data with GZip
                    using (MemoryStream memory = new MemoryStream())
                    {
                        using (GZipStream gzip = new GZipStream(memory, CompressionMode.Compress, true))
                        {
                            gzip.Write(requestData, 0, requestData.Length);
                        }
                        requestData = memory.ToArray();
                    }
                }

                Logger.Info("Sending analytics request to RudderStack ..", new Dict
                {
                    { "batch id", batch.MessageId },
                    { "json size", json.Length },
                    { "batch size", batch.batch.Count }
                });

                while (true)
                {
                    long remainingLifetime = state.LifetimeMillis - state.Age.ElapsedMilliseconds;
                    long remainingCycle = cycleMillis - cycleWatch.ElapsedMilliseconds;
                    long delay = Math.Max(0, state.NextAttemptMillis - state.Age.ElapsedMilliseconds);
                    if (state.Attempts > 0)
                    {
                        // After Dispose(), end the batch with a final failure instead of another retry.
                        if (_closed || remainingLifetime <= delay)
                            break;
                        if (remainingCycle <= delay)
                        {
                            if (queued) return BatchRequestOutcome.RetryableFailure;
                            break;
                        }
                        if (delay > 0)
                        {
#if NET35
                            Thread.Sleep((int)delay);
#else
                            try
                            {
                                Task wait;
                                lock (_pending)
                                {
                                    if (_closed) break;
                                    wait = Task.Delay((int)delay, _closing.Token);
                                }
                                await wait.ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                // Dispose() ended the wait. The next loop pass reports the final failure.
                            }
#endif
                            // A late timer must recheck both deadlines before starting another request.
                            continue;
                        }
                        // Direct sends retain the existing backoff stopping condition.
                        if (!queued && state.Backoff.HasReachedMax)
                            break;
                    }
                    else if (queued && remainingCycle <= 0)
                    {
                        return BatchRequestOutcome.RetryableFailure;
                    }

                    // MaxRetryTime bounds retries only. The first attempt keeps the full request timeout within the cycle.
                    int limit = AttemptLimitMillis(state.Attempts == 0
                        ? remainingCycle
                        : Math.Min(remainingLifetime, remainingCycle));
                    lock (_pending)
                    {
                        state.Age.Start();
                        state.Attempts++;
                    }
#if NET35
                    var result = SendAttempt(uri, authorization, requestData, limit);
#else
                    var result = await SendAttempt(uri, batch.WriteKey, requestData, limit).ConfigureAwait(false);
#endif
                    if (result.Accepted)
                    {
                        await FinishPending(batch, state).ConfigureAwait(false);
                        Succeed(batch, state.Age.ElapsedMilliseconds);
                        return BatchRequestOutcome.Succeeded;
                    }

                    if (result.Body != null && result.Body.Contains("Invalid JSON"))
                    {
                        Logger.Error("The data plane returned Invalid JSON. Verify support for gzip request bodies.");
                    }
                    result.Body = ExtractServerReason(result.Body);
                    lock (_pending)
                    {
                        state.LastFailure = result;
                        if (!result.Retryable || state.Attempts >= MaxAttempts)
                        {
                            _pending.Remove(batch);
                            break;
                        }
                        long delayMillis = Math.Max(result.RetryAfterMillis, state.Backoff.AttemptTime());
                        state.NextAttemptMillis = state.Age.ElapsedMilliseconds + delayMillis;
                    }
                }

                await FinishPending(batch, state).ConfigureAwait(false);
                var kind = state.LastFailure.Retryable ? DeliveryFailureKind.RetryExhausted : DeliveryFailureKind.Terminal;
                Fail(batch, state.Describe(kind), state.Age.ElapsedMilliseconds);
                return BatchRequestOutcome.PermanentFailure;
            }
            catch (System.Exception e)
            {
                await FinishPending(batch, state).ConfigureAwait(false);
                Fail(batch, e, state.Age.ElapsedMilliseconds);
                return BatchRequestOutcome.PermanentFailure;
            }
        }

#if NET35
        private AttemptResult SendAttempt(Uri uri, string authorization, byte[] data, int limit)
        {
            var result = new AttemptResult();
            using (var owned = _ownsHttpClient ? CreateAttemptClient(authorization, _client.Config.Gzip) : null)
            {
                var transport = owned ?? _httpClient;
                var client = transport as HttpClient;
                if (client != null)
                {
                    client.Timeout = TimeSpan.FromMilliseconds(limit);
                    client.ResetCapturedResponse();
                }
                using (var timer = new Timer(_ => client?.AbortActiveRequest(), null, limit, System.Threading.Timeout.Infinite))
                {
                    try
                    {
                        ServicePointManager.SecurityProtocol = (SecurityProtocolType)(0xc0 | 0x300 | 0xc00);
                        var bytes = transport.UploadData(uri, "POST", data);
                        result.Status = 200;
                        if (client != null && client.TryGetCapturedResponse(out result.Status, out result.Text) && !result.Accepted)
                            result.Body = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, DiagnosticByteLimit));
                    }
                    catch (System.Exception ex)
                    {
                        result.Error = ex;
                        if (client != null) client.TryGetCapturedResponse(out result.Status, out result.Text);
                        using (var response = (ex as WebException)?.Response as HttpWebResponse)
                        {
                            if (response != null)
                            {
                                try
                                {
                                    result.Status = (int)response.StatusCode;
                                    result.Text = string.IsNullOrEmpty(response.StatusDescription)
                                        ? response.StatusCode.ToString()
                                        : response.StatusDescription;
                                    using (var stream = response.GetResponseStream())
                                    {
                                        var bytes = ReadDiagnosticPrefix(stream);
                                        result.Body = Encoding.UTF8.GetString(bytes);
                                    }
                                }
                                catch (System.Exception bodyError)
                                {
                                    result.Error = bodyError;
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (client != null)
                        {
                            result.RetryAfterMillis = ParseRetryAfter(client.RetryAfter);
                            client.ClearActiveRequest();
                        }
                    }
                }
            }
            return result;
        }

        internal static byte[] ReadDiagnosticPrefix(Stream stream)
        {
            using (var body = new MemoryStream())
            {
                var buffer = new byte[4096];
                while (stream != null && body.Length < DiagnosticByteLimit)
                {
                    int read = stream.Read(buffer, 0, Math.Min(buffer.Length, DiagnosticByteLimit - (int)body.Length));
                    if (read == 0) break;
                    body.Write(buffer, 0, read);
                }
                return body.ToArray();
            }
        }
#else
        private async Task<AttemptResult> SendAttempt(Uri uri, string writeKey, byte[] data, int limit)
        {
            var result = new AttemptResult();
            using (var deadline = new CancellationTokenSource(limit))
            using (var request = new HttpRequestMessage(HttpMethod.Post, uri))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", BasicAuthHeader(writeKey, string.Empty));
                request.Content = new ByteArrayContent(data);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                if (_client.Config.Gzip) request.Content.Headers.ContentEncoding.Add("gzip");
                try
                {
                    using (var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                        deadline.Token).ConfigureAwait(false))
                    {
                        result.Status = (int)response.StatusCode;
                        result.Text = string.IsNullOrEmpty(response.ReasonPhrase)
                            ? response.StatusCode.ToString()
                            : response.ReasonPhrase;
                        IEnumerable<string> values;
                        if (response.Headers.TryGetValues("Retry-After", out values))
                        {
                            using (var headers = values.GetEnumerator())
                            {
                                if (headers.MoveNext()) result.RetryAfterMillis = ParseRetryAfter(headers.Current);
                            }
                        }
                        if (!result.Accepted && response.Content != null)
                        {
                            var read = ReadDiagnosticPrefix(response.Content, deadline.Token);
                            // Older transports can ignore cancellation during a body read.
                            var expired = new TaskCompletionSource<bool>();
                            using (deadline.Token.Register(() => expired.TrySetResult(true)))
                            {
                                if (await Task.WhenAny(read, expired.Task).ConfigureAwait(false) == read)
                                    result.Body = await read.ConfigureAwait(false);
                                else
                                {
                                    ObserveFault(read);
                                    result.Error = new TimeoutException("Timed out while reading the response body.");
                                }
                            }
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    result.Error = ex;
                }
            }
            return result;
        }

        private static async Task<string> ReadDiagnosticPrefix(HttpContent content, CancellationToken token)
        {
#if NET5_0_OR_GREATER
            var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
#else
            var stream = await content.ReadAsStreamAsync().ConfigureAwait(false);
#endif
            using (var body = new MemoryStream())
            {
                var buffer = new byte[4096];
                while (body.Length < DiagnosticByteLimit)
                {
                    int count = Math.Min(buffer.Length, DiagnosticByteLimit - (int)body.Length);
                    int read = await stream.ReadAsync(buffer, 0, count, token).ConfigureAwait(false);
                    if (read == 0) break;
                    await body.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                }
                // Decode only the captured prefix. Preserve the response charset and BOM handling.
                var charset = content.Headers.ContentType?.CharSet;
                var encoding = string.IsNullOrEmpty(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset.Trim('"'));
                body.Position = 0;
                using (var reader = new StreamReader(body, encoding, true))
                {
                    return await reader.ReadToEndAsync().ConfigureAwait(false);
                }
            }
        }
#endif

#if NET35
        private HttpClient CreateAttemptClient(string authorization, bool gzip)
        {
            var attemptClient = new HttpClient { Timeout = Timeout };
            if (!string.IsNullOrEmpty(_client.Config.Proxy))
            {
                attemptClient.Proxy = new WebProxy(_client.Config.Proxy);
            }
            attemptClient.Headers.Set("User-Agent", _client.Config.UserAgent);
            attemptClient.Headers.Set("Authorization", authorization);
            attemptClient.Headers.Set("Content-Type", "application/json; charset=utf-8");
            if (gzip)
            {
                attemptClient.Headers.Set(HttpRequestHeader.ContentEncoding, "gzip");
            }
            return attemptClient;
        }
#else
        private static void ObserveFault(Task task)
        {
            task.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }
#endif

        /// <summary>
        /// The time limit of one attempt: the request timeout, or the remaining cycle budget when that is shorter.
        /// </summary>
        private int AttemptLimitMillis(long remainingCycleMillis)
        {
            long limit = remainingCycleMillis;
            // An infinite timeout is -1 ms, so it does not pass this check.
            if (Timeout > TimeSpan.Zero)
            {
                limit = Math.Min(limit, (long)Timeout.TotalMilliseconds);
            }
            return (int)Math.Max(1L, Math.Min(int.MaxValue, limit));
        }

        // Retry-After delay-seconds is supported on all targets. Invalid headers use the normal backoff.
        private static long ParseRetryAfter(string header)
        {
            long seconds;
            return long.TryParse(header?.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out seconds)
                ? Math.Min(seconds, TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerSecond) * 1000
                : 0;
        }

        private void Fail(Batch batch, System.Exception e, long duration, bool alreadyCounted = false)
        {
            foreach (BaseAction action in batch.batch)
            {
                if (alreadyCounted) _client.NotifyFailure(action, e);
                else _client.RaiseFailure(action, e);
            }

            Logger.Info("RudderStack request failed.", new Dict
            {
                { "batch id", batch.MessageId },
                { "reason", e.Message },
                { "duration (ms)", duration }
            });
        }

        private void Succeed(Batch batch, long duration)
        {
            foreach (BaseAction action in batch.batch)
            {
                _client.Statistics.IncrementSucceeded();
                _client.RaiseSuccess(action);
            }

            Logger.Info("RudderStack request successful.", new Dict
            {
                { "batch id", batch.MessageId },
                { "duration (ms)", duration }
            });
        }

        private static string ExtractServerReason(string responseStr)
        {
            if (string.IsNullOrEmpty(responseStr))
            {
                return string.Empty;
            }

            var trimmed = responseStr.Trim();
            if (trimmed.Length == 0)
            {
                return string.Empty;
            }

            try
            {
                var token = JToken.Parse(trimmed);
                if (token is JObject obj)
                {
                    foreach (var key in new[] { "error", "message" })
                    {
                        var reasonToken = obj[key];
                        if (reasonToken == null || reasonToken.Type == JTokenType.Null) continue;
                        var extracted = reasonToken.Type == JTokenType.String
                            ? reasonToken.Value<string>()
                            : reasonToken.ToString(Formatting.None);
                        if (!string.IsNullOrEmpty(extracted) && extracted.Trim().Length > 0)
                        {
                            return extracted.Trim();
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Fall back to raw response body when the server did not return JSON.
            }

            return trimmed;
        }

        private string BasicAuthHeader(string user, string pass)
        {
            string val = user + ":" + pass;
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(val));
        }
    }
}
