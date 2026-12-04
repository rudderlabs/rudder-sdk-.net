using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RudderStack.Model;

namespace RudderStack
{
    /// <summary>
    /// Config required to initialize the client
    /// </summary>
    public class RudderConfig
    {
        /// <summary>
        /// The REST API endpoint
        /// </summary>
        internal string DataPlaneUrl { get; set; }

        internal string UserAgent { get; set; }

        internal string Proxy { get; set; }

        internal int MaxQueueSize { get; set; }

        internal int FlushAt { get; set; }

        internal bool Async { get; set; }

        internal bool Gzip { get; set; }

        internal TimeSpan Timeout { get; set; }

        internal TimeSpan? MaxRetryTime { get; set; }

        internal int FlushIntervalInMillis { get; private set; }

        public bool Send { get; set; }

        internal int Threads { get; set; }

        /// <summary>
        /// Initializes a new <see cref="RudderConfig"/> with the required data plane URL.
        /// </summary>
        /// <param name="dataPlaneUrl">Required data plane URL endpoint.</param>
        /// <param name="proxy"></param>
        /// <param name="timeout"></param>
        /// <param name="maxQueueSize">Queue size</param>
        /// <param name="flushAt">Number of items in a batch to upload</param>
        /// <param name="async">Sets whether the flushing to the server is synchronous or asynchronous</param>
        /// <param name="threads">Count of concurrent internal threads to post data from queue</param>
        /// <param name="flushInterval">The frequency, in seconds, to send data to RudderStack</param>
        /// <param name="gzip">Compress data w/ gzip before dispatch</param>
        /// <param name="send">Send data to RudderStack</param>
        /// <param name="userAgent">Sets User Agent Header</param>
        /// <param name="maxRetryTime">Maximum queued retry lifetime, or the backoff limit for direct sends.</param>
        public RudderConfig(
            string dataPlaneUrl,
            string proxy = null,
            TimeSpan? timeout = null,
            int maxQueueSize = 10000,
            int flushAt = 20,
            bool async = true,
            int threads = 1,
            double flushInterval = 10,
            bool gzip = true,
            bool send = true,
            string userAgent = null,
            TimeSpan? maxRetryTime = null
            )
        {
            this.DataPlaneUrl = ValidateDataPlaneUrl(dataPlaneUrl);
            this.Proxy = proxy ?? "";
            this.Timeout = timeout ?? TimeSpan.FromSeconds(5);
            this.MaxQueueSize = maxQueueSize;
            this.FlushAt = flushAt;
            this.Async = async;
            this.FlushIntervalInMillis = (int)(flushInterval * 1000);
            this.Gzip = gzip;
            this.Send = send;
            this.UserAgent = userAgent ?? GetDefaultUserAgent();
            this.Threads = threads;
            this.MaxRetryTime = maxRetryTime;
        }

        internal static string ValidateDataPlaneUrl(string dataPlaneUrl)
        {
            if (string.IsNullOrEmpty(dataPlaneUrl) || dataPlaneUrl.Trim().Length == 0)
            {
                throw new ArgumentException("Please supply a valid dataPlaneUrl to initialize.", nameof(dataPlaneUrl));
            }

            var trimmed = dataPlaneUrl.Trim();
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri parsed)
                || (!string.Equals(parsed.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(parsed.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                || string.IsNullOrEmpty(parsed.Host)
                || !string.IsNullOrEmpty(parsed.Query)
                || !string.IsNullOrEmpty(parsed.Fragment))
            {
                throw new ArgumentException("Please supply a valid HTTP or HTTPS dataPlaneUrl without query parameters or fragments to initialize.", nameof(dataPlaneUrl));
            }

            var normalized = trimmed.TrimEnd('/');
            if (!Uri.TryCreate(normalized + "/v1/batch", UriKind.Absolute, out _))
            {
                throw new ArgumentException("Please supply a valid HTTP or HTTPS dataPlaneUrl with a host to initialize.", nameof(dataPlaneUrl));
            }

            return normalized;
        }

        private static string GetDefaultUserAgent()
        {
            var lib = new RudderContext()["library"] as Dict;
            return $"{lib["name"]}/{lib["version"]}";
        }


        /// <summary>
        /// Sets the API data plane URL.
        /// </summary>
        /// <param name="host">Data plane URL</param>
        /// <returns></returns>
        public RudderConfig SetHost(string host)
        {
            this.DataPlaneUrl = ValidateDataPlaneUrl(host);
            return this;
        }

        /// <summary>
        /// Gets the configured API data plane URL.
        /// </summary>
        /// <returns></returns>
        public string GetHost()
        {
            return this.DataPlaneUrl;
        }

        /// <summary>
        /// Set the proxy server Uri
        /// </summary>
        /// <param name="proxy">Proxy server Uri</param>
        /// <returns></returns>
        public RudderConfig SetProxy(string proxy)
        {
            this.Proxy = proxy;
            return this;
        }

        /// <summary>
        /// Get the proxy server Uri
        /// </summary>
        /// <returns></returns>
        public string GetProxy()
        {
            return Proxy;
        }

        /// <summary>
        /// Sets the maximum amount of timeout on the HTTP request flushes to the server.
        /// </summary>
        /// <param name="timeout"></param>
        /// <returns></returns>
        public RudderConfig SetTimeout(TimeSpan timeout)
        {
            this.Timeout = timeout;
            return this;
        }

        /// <summary>
        /// Gets the maximum amount of timeout on the HTTP request flushes to the server.
        /// </summary>
        /// <returns></returns>
        public TimeSpan GetTimeout()
        {
            return Timeout;
        }

        /// <summary>
        /// Sets the elapsed retry budget for queued batches. In direct mode, sets the backoff limit.
        /// </summary>
        /// <param name="maxRetryTime">Retry time. Foreground queue waits are limited to 45 seconds.</param>
        /// <returns></returns>
        public RudderConfig SetMaxRetryTime(TimeSpan maxRetryTime)
        {
            this.MaxRetryTime = maxRetryTime;
            return this;
        }

        /// <summary>
        /// Gets the configured retry time for the selected delivery mode.
        /// </summary>
        /// <returns></returns>
        public TimeSpan? GetMaxRetryTime()
        {
            return MaxRetryTime;
        }

        /// <summary>
        /// Sets the maximum amount of items that can be in the queue before no more are accepted.
        /// </summary>
        /// <param name="maxQueueSize"></param>
        /// <returns></returns>
        public RudderConfig SetMaxQueueSize(int maxQueueSize)
        {
            this.MaxQueueSize = maxQueueSize;
            return this;
        }

        /// <summary>
        /// Gets the maximum amount of items that can be in the queue before no more are accepted.
        /// </summary>
        /// <returns></returns>
        public int GetMaxQueueSize()
        {
            return MaxQueueSize;
        }

        /// <summary>
        /// Sets the maximum amount of messages to send per batch
        /// </summary>
        /// <param name="maxBatchSize"></param>
        /// <returns></returns>
        [Obsolete("Use the new method SetFlushAt")]
        public RudderConfig SetMaxBatchSize(int maxBatchSize)
        {
            return SetFlushAt(maxBatchSize);
        }

        /// <summary>
        /// Sets the maximum amount of messages to send per batch
        /// </summary>
        /// <param name="flushAt"></param>
        /// <returns></returns>
        public RudderConfig SetFlushAt(int flushAt)
        {
            this.FlushAt = flushAt;
            return this;
        }

        /// <summary>
        /// Gets the maximum amount of messages to send per batch
        /// </summary>
        /// <returns></returns>
        public int GetFlushAt()
        {
            return FlushAt;
        }

        /// <summary>
        /// Count of concurrent internal threads to post data from queue
        /// </summary>
        /// <param name="threads"></param>
        /// <returns></returns>
        public RudderConfig SetThreads(int threads)
        {
            Threads = threads;
            return this;
        }

        /// <summary>
        /// Gets Count of concurrent internal threads to post data from queue
        /// </summary>
        /// <returns></returns>
        public int GetThreads()
        {
            return Threads;
        }

        /// <summary>
        /// Sets whether the flushing to the server is synchronous or asynchronous.
        ///
        /// True is the default and will allow your calls to Analytics.Client.Identify(...), Track(...), etc
        /// to return immediately and to be queued to be flushed on a different thread.
        ///
        /// False is convenient for testing but should not be used in production. False will cause the
        /// HTTP requests to happen immediately.
        ///
        /// </summary>
        /// <param name="async">True for async flushing, false for blocking flushing</param>
        /// <returns></returns>
        public RudderConfig SetAsync(bool async)
        {
            this.Async = async;
            return this;
        }

        /// <summary>
        /// Gets whether the flushing to the server is synchronous or asynchronous.
        /// </summary>
        /// <returns></returns>
        public bool GetAsync()
        {
            return Async;
        }


        /// <summary>
        /// Sets the API request header uses GZip option.
        /// Enable this when the network is the bottleneck for your application (typically in client side applications).
        /// If useGZip is set, it compresses request content with GZip algorithm
        /// </summary>
        /// <param name="gzip">True to compress request header, false for no compression</param>
        /// <returns></returns>
        public RudderConfig SetGzip(bool gzip)
        {
            this.Gzip = gzip;
            return this;
        }

        /// <summary>
        /// Gets if the API request header uses GZip option.
        /// If useGZip is set, it compresses request content with GZip algorithm
        /// </summary>
        /// <returns></returns>
        public bool GetGzip()
        {
            return Gzip;
        }

        public RudderConfig SetUserAgent(string userAgent)
        {
            this.UserAgent = userAgent;
            return this;
        }

        public string GetUserAgent()
        {
            return UserAgent;
        }

        /// <summary>
        /// Don’t send data to RudderStack
        /// </summary>
        /// <param name="send"></param>
        /// <returns></returns>
        public RudderConfig SetSend(bool send)
        {
            this.Send = send;
            return this;
        }

        /// <summary>
        /// Gets if it Sends data to Rudderstack
        /// </summary>
        /// <returns></returns>
        public bool GetSend()
        {
            return Send;
        }

        /// <summary>
        /// Set the interval in seconds at which the client should flush events. 
        /// </summary>
        /// <param name="interval"></param>
        /// <returns></returns>
        public RudderConfig SetFlushInterval(double interval)
        {
            this.FlushIntervalInMillis = (int)(interval * 1000);
            return this;
        }

        /// <summary>
        /// Get the interval in seconds at which the client should flush events. 
        /// </summary>
        /// <returns></returns>
        public int GetFlushInterval()
        {
            return Convert.ToInt32(FlushIntervalInMillis / 1000);
        }
    }
}
