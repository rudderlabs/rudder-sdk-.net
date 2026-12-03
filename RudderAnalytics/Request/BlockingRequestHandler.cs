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
        public TimeSpan Timeout { get; set; }

        protected override WebRequest GetWebRequest(Uri address)
        {
            WebRequest w = base.GetWebRequest(address);
            var timeoutMillis = Convert.ToInt32(Timeout.TotalMilliseconds);
            if (timeoutMillis > 0)
                w.Timeout = timeoutMillis;
            return w;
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
            _backo.Reset();
            try
            {
                Uri uri = new Uri(_client.Config.DataPlaneUrl + "/v1/batch");

                // set the current request time
                batch.SentAt = DateTime.UtcNow.ToString("o");

                string json = JsonConvert.SerializeObject(batch);

                // Basic Authentication
#if NET35
                _httpClient.Headers.Set("Authorization", "Basic " + BasicAuthHeader(batch.WriteKey, string.Empty));
                _httpClient.Headers.Set("Content-Type", "application/json; charset=utf-8");
#else
                _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", BasicAuthHeader(batch.WriteKey, string.Empty));
#endif
                // Prepare request data;
                var requestData = Encoding.UTF8.GetBytes(json);

                // Compress request data if compression is set
                if (_client.Config.Gzip)
                {
#if NET35
                     _httpClient.Headers.Set(HttpRequestHeader.ContentEncoding, "gzip");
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

                while (!_backo.HasReachedMax)
                {
                    long remainingBeforeAttempt = maxCycleMillis - cycleWatch.ElapsedMilliseconds;
                    if (attemptsMade > 0 && remainingBeforeAttempt <= 0)
                    {
                        break;
                    }
                    attemptsMade++;
                    int attemptBudgetMillis = (int)Math.Max(1L, Math.Min(int.MaxValue, remainingBeforeAttempt));
#if NET35
                    watch.Start();
                    HttpClient net35Client = _httpClient as HttpClient;
                    TimeSpan previousTimeout = net35Client != null ? net35Client.Timeout : Timeout;
                    if (net35Client != null)
                    {
                        var perAttemptTimeout = Timeout.TotalMilliseconds > 0
                            ? Math.Min(Timeout.TotalMilliseconds, attemptBudgetMillis)
                            : attemptBudgetMillis;
                        net35Client.Timeout = TimeSpan.FromMilliseconds(Math.Max(1.0, perAttemptTimeout));
                    }

                    try
                    {
                        /*
                         Tls = 0xc0
                         Tls11 = 0x300
                         Tls12 = 0xc00
                          The default security protocol on the .NET version 3.5 is Tls, but Tls12 is the established standard now, hence setting it
                          manually using the below statement.
                        */
                        ServicePointManager.SecurityProtocol = (SecurityProtocolType)(0xc0 | 0x300 | 0xc00);
                        var response = Encoding.UTF8.GetString(_httpClient.UploadData(uri, "POST", requestData));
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

                        var response = (HttpWebResponse)ex.Response;
                        responseStr = "";
                        if (response != null && response.GetResponseStream() != null)
                        {
                            using (var reader = new System.IO.StreamReader(response.GetResponseStream(), Encoding.UTF8))
                            {
                                responseStr = reader.ReadToEnd();
                            }
                        }
                        statusCode = (response != null) ? (int)response.StatusCode : 0;
                        statusText = (response != null) ? (response.StatusDescription ?? response.StatusCode.ToString()) : string.Empty;
                        if ((statusCode >= 500 && statusCode <= 600) || statusCode == 429 || statusCode == 0)
                        {
                            retryableFailure = true;
                            var delay = _backo.AttemptTime();
                            long remainingAfterAttempt = maxCycleMillis - cycleWatch.ElapsedMilliseconds;
                            if (remainingAfterAttempt <= 0 || delay >= remainingAfterAttempt)
                            {
                                break;
                            }
                            Thread.Sleep(delay);
                            if (statusCode == 429)
                            {
                                Logger.Info($"Too many request at the moment CurrentAttempt:{_backo.CurrentAttempt} Retrying to send request", new Dict
                                {
                                    { "batch id", batch.MessageId },
                                    { "statusCode", statusCode },
                                    { "duration (ms)", watch.ElapsedMilliseconds }
                                });
                            }
                            else
                            {
                                Logger.Info($"Internal RudderStack Server error CurrentAttempt:{_backo.CurrentAttempt} Retrying to send request", new Dict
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
                        if (net35Client != null)
                        {
                            net35Client.Timeout = previousTimeout;
                        }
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
                    statusText = string.Empty;
                    bool retry = false;
                    try
                    {
                        using (var attemptCts = new CancellationTokenSource(attemptBudgetMillis))
                        {
                            response = await _httpClient.PostAsync(uri, content, attemptCts.Token).ConfigureAwait(false);
                            if (response != null && response.Content != null)
                            {
                                using (attemptCts.Token.Register(() => response.Dispose()))
                                {
                                    responseStr = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                                }
                            }
                            lastException = null;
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
                    statusCode = response != null ? (int)response.StatusCode : 0;
                    if (response != null)
                    {
                        statusText = !string.IsNullOrEmpty(response.ReasonPhrase)
                            ? response.ReasonPhrase
                            : response.StatusCode.ToString();
                    }

                    if (response != null && statusCode >= 200 && statusCode < 300)
                    {
                        Succeed(batch, watch.ElapsedMilliseconds);
                        succeeded = true;
                        break;
                    }
                    else
                    {
                        if ((statusCode >= 500 && statusCode <= 600) || statusCode == 429 || retry)
                        {
                            retryableFailure = true;
                            var delay = _backo.AttemptTime();
                            long remainingAfterAttempt = maxCycleMillis - cycleWatch.ElapsedMilliseconds;
                            if (remainingAfterAttempt <= 0 || delay >= remainingAfterAttempt)
                            {
                                break;
                            }
                            await Task.Delay(delay).ConfigureAwait(false);
                            if (statusCode == 429)
                            {
                                Logger.Info($"Too many request at the moment CurrentAttempt:{_backo.CurrentAttempt} Retrying to send request", new Dict
                                {
                                    { "batch id", batch.MessageId },
                                    { "statusCode", statusCode },
                                    { "duration (ms)", watch.ElapsedMilliseconds }
                                });
                            }
                            else
                            {
                                Logger.Info($"Internal RudderStack Server error CurrentAttempt:{_backo.CurrentAttempt} Retrying to send request", new Dict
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
