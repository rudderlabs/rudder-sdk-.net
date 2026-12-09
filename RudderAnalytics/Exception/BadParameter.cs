using System;

namespace RudderStack.Exception
{
    /// <summary>
    /// The kind of delivery failure that an <see cref="APIException"/> reports.
    /// </summary>
    public enum DeliveryFailureKind
    {
        /// <summary>
        /// The data plane rejected the batch, or the request failed in a way that a retry cannot fix.
        /// The SDK does not retry the batch. This is a final failure.
        /// </summary>
        Terminal,

        /// <summary>
        /// An attempt failed and the SDK keeps the batch for a later retry. This is not a final failure.
        /// A final <see cref="Terminal"/> or <see cref="RetryExhausted"/> failure, or a success, follows.
        /// </summary>
        Retrying,

        /// <summary>
        /// The batch used all of its attempts or its retry time, or the client was disposed while the
        /// batch waited for a retry. This is a final failure.
        /// </summary>
        RetryExhausted
    }

    public class APIException : System.Exception
    {
        public string Code { get; set; }

        public int StatusCode { get; }

        public string StatusText { get; }

        public string Reason { get; }

        /// <summary>
        /// The kind of delivery failure. See <see cref="DeliveryFailureKind"/>.
        /// </summary>
        public DeliveryFailureKind Kind { get; }

        /// <summary>
        /// True when this is the last outcome for the event. False for a <see cref="DeliveryFailureKind.Retrying"/>
        /// report: the SDK still owns the batch, so do not resend the event.
        /// </summary>
        public bool IsFinal => Kind != DeliveryFailureKind.Retrying;

        /// <summary>
        /// The number of HTTP attempts that the SDK started for the batch.
        /// </summary>
        public int Attempts { get; }

        /// <summary>
        /// The time from the first attempt of the batch to this report.
        /// </summary>
        public TimeSpan Elapsed { get; }

        /// <summary>
        /// The reason of the last failed attempt, for example <c>server-503</c>, <c>invalid-write-key</c>,
        /// <c>client-timeout</c> or <c>client-network</c>. Empty when the client was disposed before the first attempt.
        /// </summary>
        public string RetryReason { get; }

        internal APIException(int statusCode, string statusText, string reason, System.Exception error,
            DeliveryFailureKind kind, int attempts, TimeSpan elapsed, string retryReason)
            : this(statusCode, statusText, reason, error)
        {
            Kind = kind;
            Attempts = attempts;
            Elapsed = elapsed;
            RetryReason = retryReason;
        }

        public APIException(string code, string message) : base($"Status Code: {code}, Message: {message}")
        {
            Code = code;
            int parsed;
            StatusCode = int.TryParse(code, out parsed) ? parsed : 0;
            StatusText = string.Empty;
            Reason = message ?? string.Empty;
        }

        public APIException(int statusCode, string statusText, string reason, System.Exception innerException = null)
            : base(FormatMessage(statusCode, statusText, reason), innerException)
        {
            StatusCode = statusCode;
            Code = statusCode.ToString();
            StatusText = statusText ?? string.Empty;
            Reason = reason ?? string.Empty;
        }

        private static string FormatMessage(int statusCode, string statusText, string reason)
        {
            var statusPart = string.IsNullOrEmpty(statusText)
                ? $"Status Code: {statusCode}"
                : $"Status Code: {statusCode} {statusText}";
            return string.IsNullOrEmpty(reason)
                ? statusPart
                : $"{statusPart}, Reason: {reason}";
        }
    }
}
