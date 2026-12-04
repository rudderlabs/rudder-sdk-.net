using System;

namespace RudderStack.Exception
{
    public enum DeliveryFailureKind
    {
        Terminal,
        Retrying,
        RetryExhausted
    }

    public class APIException : System.Exception
    {
        public string Code { get; set; }

        public int StatusCode { get; }

        public string StatusText { get; }

        public string Reason { get; }

        public DeliveryFailureKind Kind { get; }
        public bool IsFinal => Kind != DeliveryFailureKind.Retrying;
        public int Attempts { get; }
        public TimeSpan Elapsed { get; }
        public string RetryReason { get; }
        public string ServerMessage { get; }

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
            ServerMessage = StatusCode == 0 ? string.Empty : Reason;
        }

        public APIException(int statusCode, string statusText, string reason, System.Exception innerException = null)
            : base(FormatMessage(statusCode, statusText, reason), innerException)
        {
            StatusCode = statusCode;
            Code = statusCode.ToString();
            StatusText = statusText ?? string.Empty;
            Reason = reason ?? string.Empty;
            ServerMessage = StatusCode == 0 ? string.Empty : Reason;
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
