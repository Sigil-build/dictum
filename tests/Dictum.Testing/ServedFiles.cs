using System.Net;

namespace Dictum.Testing;

/// <summary>
/// Serves files from memory by URL, as a download server would: 200 with the bytes, or 404 for a URL it does not hold.
/// It records every URL asked for, in order, so a test can tell what was downloaded and in which order.
/// </summary>
public sealed class ServedFiles : HttpMessageHandler
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly List<string> _requests = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<string> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    public void Add(string url, byte[] content)
    {
        lock (_gate)
        {
            _files[url] = content;
        }
    }

    /// <summary>A client on these files that leaves the handler open, so a test can hand out one per command.</summary>
    public HttpClient Client() => new(this, disposeHandler: false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = request.RequestUri!.ToString();
        byte[]? content;
        lock (_gate)
        {
            _requests.Add(url);
            _files.TryGetValue(url, out content);
        }

        return Task.FromResult(content is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content), RequestMessage = request });
    }
}
