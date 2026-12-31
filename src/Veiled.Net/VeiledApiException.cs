using System.Net;

namespace Veiled.Net;

public sealed class VeiledApiException : HttpRequestException
{
    public HttpStatusCode ApiStatusCode { get; }
    public int? ErrorCode { get; }
    public string ResponseBody { get; }
    public double? RetryAfter { get; }

    public VeiledApiException(
        HttpStatusCode statusCode,
        string message,
        string responseBody,
        int? errorCode = null,
        double? retryAfter = null)
        : base(message, null, statusCode)
    {
        ApiStatusCode = statusCode;
        ResponseBody = responseBody;
        ErrorCode = errorCode;
        RetryAfter = retryAfter;
    }
}
