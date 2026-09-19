using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

internal sealed class RetryHandler(byte[] partial, byte[] complete) : HttpMessageHandler
{
    public int Requests { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Requests == 1 ? partial : complete),
        });
    }
}
