using System.Net;

namespace TOEICMaster.Tests.TestDoubles;

internal static class TruncatedHttpResponse
{
    public const string TransportDetail = "Connection closed before the provider response was complete.";

    public static HttpResponseMessage Ok()
    {
        var content = new StreamContent(new TruncatedStream());
        content.Headers.ContentLength = 100;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class TruncatedStream() : MemoryStream("{"u8.ToArray())
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position < Length
                ? base.ReadAsync(buffer, cancellationToken)
                : ValueTask.FromException<int>(new HttpIOException(HttpRequestError.ResponseEnded, TransportDetail));
    }
}
