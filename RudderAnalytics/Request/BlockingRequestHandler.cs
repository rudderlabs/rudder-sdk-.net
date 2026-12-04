using System;
using System.Diagnostics;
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

        public TimeSpan Timeout { get; set; }

        /// <summary>
        /// Forgets the status captured by an earlier request on this client.
        /// </summary>
        public void ResetCapturedResponse()
        {
            lock (_responseLock)
            {
                _responseStatusCode = 0;
                _responseStatusText = null;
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

        private readonly Backo _backo;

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

        internal BlockingRequestHandler(RudderClient client, TimeSpan timeout) : this(client, timeout, null, new Backo(max: 10000, jitter: 5000)) // Set maximum waiting limit to 10s and jitter to 5s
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
            return MakeRequestWithOutcome(batch, null);
        }

        public async Task<BatchRequestOutcome> MakeRequestWithOutcome(Batch batch, TimeSpan? deadlineBudget)
        {
            Stopwatch watch = new Stopwatch();
            // Each batch gets its own retry counter. Concurrent flush workers share this handler.
            Backo backo = _backo.Copy();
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
#else
                _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", BasicAuthHeader(batch.WriteKey, string.Empty));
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
#else
                    // _httpClient.DefaultRequestHeaders.Add("Content-Encoding", "gzip");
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

                // Retries with exponential backoff bounded to one retry cycle (< 1 minute by default)
                int statusCode = (int)HttpStatusCode.OK;
                string statusText = string.Empty;
                string responseStr = "";
                System.Exception lastException = null;
                bool succeeded = false;
                bool retryableFailure = false;
                long maxCycleMillis = _maxCycleMillis;
                if (deadlineBudget.HasValue)
                {
                    var budgetMillis = Math.Max(1L, (long)deadlineBudget.Value.TotalMilliseconds);
                    if (budgetMillis < maxCycleMillis)
                    {
                        maxCycleMillis = budgetMillis;
                    }
                }
                Stopwatch cycleWatch = Stopwatch.StartNew();
                int attemptsMade = 0;

                // The first attempt always runs, whatever the backoff settings.
                while (attemptsMade == 0 || !backo.HasReachedMax)
                {
                    long remainingBeforeAttempt = maxCycleMillis - cycleWatch.ElapsedMilliseconds;
                    if (attemptsMade > 0 && remainingBeforeAttempt <= 0)
                    {
                        break;
                    }
                    attemptsMade++;
                    // One deadline for the whole attempt: headers, body read and abort timer. It is the request
                    // timeout, or the remaining cycle budget when that is shorter.
                    long attemptStartMillis = cycleWatch.ElapsedMilliseconds;
                    int attemptLimitMillis = AttemptLimitMillis(remainingBeforeAttempt);
#if NET35
                    watch.Start();
                    // Each attempt owns its client, request and abort timer, so a concurrent flush on another
                    // worker can neither hit WebClient's concurrent-I/O error nor clear this attempt's deadline.
                    HttpClient ownedAttemptClient = _ownsHttpClient ? CreateAttemptClient(authorization, _client.Config.Gzip) : null;
                    IHttpClient attemptClient = ownedAttemptClient ?? _httpClient;
                    HttpClient net35Client = attemptClient as HttpClient;
                    TimeSpan previousTimeout = net35Client != null ? net35Client.Timeout : Timeout;
                    if (net35Client != null)
                    {
                        net35Client.Timeout = TimeSpan.FromMilliseconds(attemptLimitMillis);
                        net35Client.ResetCapturedResponse();
                    }

                    Timer abortTimer = null;
                    string completedErrorBody = null;
                    try
                    {
                        if (net35Client != null)
                        {
                            // ReadWriteTimeout bounds each read, so a body that trickles in can outlast it. This timer
                            // ends the attempt at its deadline.
                            abortTimer = new Timer(_ => net35Client.AbortActiveRequest(), null, attemptLimitMillis, System.Threading.Timeout.Infinite);
                        }
                        /*
                         Tls = 0xc0
                         Tls11 = 0x300
                         Tls12 = 0xc00
                          The default security protocol on the .NET version 3.5 is Tls, but Tls12 is the established standard now, hence setting it
                          manually using the below statement.
                        */
                        ServicePointManager.SecurityProtocol = (SecurityProtocolType)(0xc0 | 0x300 | 0xc00);
                        var responseBytes = attemptClient.UploadData(uri, "POST", requestData);
                        int completedStatusCode;
                        string completedStatusText;
                        if (net35Client != null
                            && net35Client.TryGetCapturedResponse(out completedStatusCode, out completedStatusText)
                            && (completedStatusCode < 200 || completedStatusCode >= 300))
                        {
                            // On Mono an error status does not throw (see HttpClient.DisableMonoErrorBodyBuffering).
                            // Classify it like the WebException that other runtimes raise.
                            completedErrorBody = Encoding.UTF8.GetString(responseBytes);
                            throw new WebException(
                                "The remote server returned an error: (" + completedStatusCode + ") " + completedStatusText + ".",
                                WebExceptionStatus.ProtocolError);
                        }
                        watch.Stop();
                        Succeed(batch, watch.ElapsedMilliseconds);
                        statusCode = 200;
                        succeeded = true;
                        break;
                    }
                    catch (WebException ex)
                    {
                        watch.Stop();
                        lastException = ex;

                        var response = ex.Response as HttpWebResponse;
                        responseStr = completedErrorBody ?? "";

                        // Classify from the status that arrived with the headers. WebClient may abort the request
                        // or lose ex.Response when the body read fails, which would otherwise look like status 0.
                        int capturedStatusCode;
                        string capturedStatusText;
                        if (net35Client != null && net35Client.TryGetCapturedResponse(out capturedStatusCode, out capturedStatusText))
                        {
                            statusCode = capturedStatusCode;
                            statusText = capturedStatusText;
                        }
                        else
                        {
                            statusCode = 0;
                            statusText = string.Empty;
                            if (response != null)
                            {
                                try
                                {
                                    statusCode = (int)response.StatusCode;
                                    statusText = response.StatusDescription ?? response.StatusCode.ToString();
                                }
                                catch (ObjectDisposedException)
                                {
                                    // The response was closed with the aborted request.
                                }
                            }
                        }

                        if (statusCode >= 200 && statusCode < 300)
                        {
                            // The server accepted the batch; only reading the success body failed. Do not send it again.
                            lastException = null;
                            Succeed(batch, watch.ElapsedMilliseconds);
                            succeeded = true;
                            break;
                        }

                        if (response != null)
                        {
                            try
                            {
                                var stream = response.GetResponseStream();
                                if (stream != null)
                                {
                                    using (var reader = new System.IO.StreamReader(stream, Encoding.UTF8))
                                    {
                                        responseStr = reader.ReadToEnd();
                                    }
                                }
                            }
                            catch
                            {
                                // Preserve HTTP status if response body stream was aborted.
                            }
                        }
                        if ((statusCode >= 500 && statusCode <= 600) || statusCode == 429 || statusCode == 0)
                        {
                            retryableFailure = true;
                            var delay = backo.AttemptTime();
                            long remainingAfterAttempt = maxCycleMillis - cycleWatch.ElapsedMilliseconds;
                            if (remainingAfterAttempt <= 0 || delay >= remainingAfterAttempt)
                            {
                                break;
                            }
                            Thread.Sleep(delay);
                            if (statusCode == 429)
                            {
                                Logger.Info($"Too many request at the moment CurrentAttempt:{backo.CurrentAttempt} Retrying to send request", new Dict
                                {
                                    { "batch id", batch.MessageId },
                                    { "statusCode", statusCode },
                                    { "duration (ms)", watch.ElapsedMilliseconds }
                                });
                            }
                            else
                            {
                                Logger.Info($"Internal RudderStack Server error CurrentAttempt:{backo.CurrentAttempt} Retrying to send request", new Dict
                                {
                                    { "batch id", batch.MessageId },
                                    { "statusCode", statusCode },
                                    { "duration (ms)", watch.ElapsedMilliseconds }
                                });
                            }
                            continue;
                        }
                        else
                        {
                            retryableFailure = false;
                            //If status code is greater or equal than 400 but not 429 should indicate is client error.
                            //All other types of HTTP Status code are not errors (Between 100 and 399)
                            break;
                        }

                    }
                    finally
                    {
                        abortTimer?.Dispose();
                        if (net35Client != null)
                        {
                            net35Client.ClearActiveRequest();
                            if (ownedAttemptClient == null)
                            {
                                net35Client.Timeout = previousTimeout;
                            }
                        }
                        ownedAttemptClient?.Dispose();
                    }

#else
                    watch.Start();

                    ByteArrayContent content = new ByteArrayContent(requestData);
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    if (_client.Config.Gzip)
                    {
                        content.Headers.ContentEncoding.Add("gzip");
                    }

                    HttpResponseMessage response = null;
                    responseStr = "";
                    statusCode = 0;
                    statusText = string.Empty;
                    bool retry = false;
                    try
                    {
                        using (var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content })
                        using (var attemptCts = new CancellationTokenSource(attemptLimitMillis))
                        {
                            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token).ConfigureAwait(false);
                            if (response != null)
                            {
                                statusCode = (int)response.StatusCode;
                                statusText = !string.IsNullOrEmpty(response.ReasonPhrase)
                                    ? response.ReasonPhrase
                                    : response.StatusCode.ToString();
                            }
                            lastException = null;

                            if (response != null && statusCode >= 200 && statusCode < 300)
                            {
                                response.Dispose();
                                watch.Stop();
                                Succeed(batch, watch.ElapsedMilliseconds);
                                succeeded = true;
                                break;
                            }

                            if (response != null && response.Content != null)
                            {
                                try
                                {
                                    // The error-body read gets only what is left of this attempt's deadline.
                                    // Disposing the response does not always end a pending read promptly, so race it with a timer.
                                    long bodyBudgetMillis = Math.Max(1L, attemptLimitMillis - (cycleWatch.ElapsedMilliseconds - attemptStartMillis));
                                    var readTask = response.Content.ReadAsStringAsync();
                                    using (var bodyTimerCts = new CancellationTokenSource())
                                    {
                                        var bodyTimer = Task.Delay(TimeSpan.FromMilliseconds(bodyBudgetMillis), bodyTimerCts.Token);
                                        var completed = await Task.WhenAny(readTask, bodyTimer).ConfigureAwait(false);
                                        bodyTimerCts.Cancel();
                                        if (completed == readTask)
                                        {
                                            responseStr = await readTask.ConfigureAwait(false);
                                        }
                                        else
                                        {
                                            ObserveFault(readTask);
                                            lastException = new TimeoutException("Timed out after " + bodyBudgetMillis + " ms while reading the response body.");
                                        }
                                    }
                                }
                                catch (System.Exception bodyEx)
                                {
                                    // Preserve the already-received HTTP status code & text if reading the error body is interrupted.
                                    lastException = bodyEx;
                                }
                                finally
                                {
                                    response.Dispose();
                                }
                            }
                        }
                    }
                    catch (TaskCanceledException e)
                    {
                        lastException = e;
                        Logger.Info("HTTP Post failed with exception of type TaskCanceledException", new Dict
                        {
                            { "batch id", batch.MessageId },
                            { "reason", e.Message },
                            { "duration (ms)", watch.ElapsedMilliseconds }
                        });
                        retry = true;
                    }
                    catch (OperationCanceledException e)
                    {
                        lastException = e;
                        Logger.Info("HTTP Post failed with exception of type OperationCanceledException", new Dict
                        {
                            { "batch id", batch.MessageId },
                            { "reason", e.Message },
                            { "duration (ms)", watch.ElapsedMilliseconds }
                        });
                        retry = true;
                    }
                    catch (HttpRequestException e)
                    {
                        lastException = e;
                        Logger.Info("HTTP Post failed with exception of type HttpRequestException", new Dict
                        {
                            { "batch id", batch.MessageId },
                            { "reason", e.Message },
                            { "duration (ms)", watch.ElapsedMilliseconds }
                        });
                        retry = true;
                    }
                    catch (System.Exception e)
                    {
                        lastException = e;
                        Logger.Info("HTTP Post failed with exception of type Exception", new Dict
                        {
                            { "batch id", batch.MessageId },
                            { "reason", e.Message },
                            { "duration (ms)", watch.ElapsedMilliseconds }
                        });
                        retry = true;
                    }

                    watch.Stop();
                    if ((statusCode >= 500 && statusCode <= 600) || statusCode == 429 || (statusCode == 0 && retry))
                    {
                        retryableFailure = true;
                        var delay = backo.AttemptTime();
                        long remainingAfterAttempt = maxCycleMillis - cycleWatch.ElapsedMilliseconds;
                        if (remainingAfterAttempt <= 0 || delay >= remainingAfterAttempt)
                        {
                            break;
                        }
                        await Task.Delay(delay).ConfigureAwait(false);
                        if (statusCode == 429)
                        {
                            Logger.Info($"Too many request at the moment CurrentAttempt:{backo.CurrentAttempt} Retrying to send request", new Dict
                            {
                                { "batch id", batch.MessageId },
                                { "statusCode", statusCode },
                                { "duration (ms)", watch.ElapsedMilliseconds }
                            });
                        }
                        else
                        {
                            Logger.Info($"Internal RudderStack Server error CurrentAttempt:{backo.CurrentAttempt} Retrying to send request", new Dict
                            {
                                { "batch id", batch.MessageId },
                                { "statusCode", statusCode },
                                { "duration (ms)", watch.ElapsedMilliseconds }
                            });
                        }
                    }
                    else
                    {
                        retryableFailure = false;
                        //HTTP status codes smaller than 500 or greater than 600 except for 429 are either Client errors or a correct status
                        //This means it should not retry
                        break;
                    }
#endif
                }

                if (!succeeded)
                {
                    string reason = ExtractServerReason(responseStr);
                    if (string.IsNullOrEmpty(reason) && lastException != null)
                    {
                        reason = lastException.Message;
                    }

                    if (responseStr.Contains("Invalid JSON"))
                    {
                        Logger.Error($"Received Invalid JSON as response back from the dataPlane with status code: {statusCode}, Please verify if the current version of your dataplane supports gzip compression of the request body");
                    }

                    Fail(batch, new APIException(statusCode, statusText, reason, lastException), watch.ElapsedMilliseconds);
                    return retryableFailure ? BatchRequestOutcome.RetryableFailure : BatchRequestOutcome.PermanentFailure;
                }

                return BatchRequestOutcome.Succeeded;
            }
            catch (System.Exception e)
            {
                watch.Stop();
                Fail(batch, e, watch.ElapsedMilliseconds);
                return BatchRequestOutcome.PermanentFailure;
            }
        }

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

        private void Fail(Batch batch, System.Exception e, long duration)
        {
            foreach (BaseAction action in batch.batch)
            {
                _client.RaiseFailure(action, e);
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
                    var reasonToken = obj["error"] ?? obj["message"];
                    if (reasonToken != null && reasonToken.Type != JTokenType.Null)
                    {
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
