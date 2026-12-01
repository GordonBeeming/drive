using System.Net;

namespace Drive.Client;

/// <summary>
/// Request body streamed from a caller-owned stream. <see cref="StreamContent"/> would dispose that
/// stream with the request, which would break a retry and surprise the caller.
/// </summary>
internal sealed class PackContent : HttpContent
{
    private readonly Stream _source;

    public PackContent(Stream source, string mediaType)
    {
        _source = source;
        Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
        _source.CopyToAsync(stream, cancellationToken);

    protected override bool TryComputeLength(out long length)
    {
        if (_source.CanSeek)
        {
            length = _source.Length - _source.Position;
            return true;
        }

        length = 0;
        return false;
    }
}
