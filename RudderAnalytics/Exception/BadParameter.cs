using System;

namespace RudderStack.Exception
{
    public class APIException : System.Exception
    {
        public string Code { get; set; }

        public int StatusCode { get; }

        public string StatusText { get; }

        public string Reason { get; }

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
