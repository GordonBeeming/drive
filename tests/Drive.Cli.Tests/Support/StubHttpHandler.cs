using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Drive.Contracts;
using Drive.Contracts.Errors;

namespace Drive.Cli.Tests.Support;

public sealed record RecordedRequest(
    HttpMethod Method,
    string PathAndQuery,
    string? Authorization,
    string? ClientVersion,
    string? ContentType,
    long? ContentLength,
    byte[] Body);

/// <summary>A scripted <see cref="HttpMessageHandler"/> that records what it was sent.</summary>
public sealed class StubHttpHandler(Func<RecordedRequest, int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    private readonly List<RecordedRequest> _requests = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToList();
            }
        }
    }

    public int Count => Requests.Count;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var recorded = new RecordedRequest(
            request.Method,
            request.RequestUri?.PathAndQuery ?? string.Empty,
            request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues(DriveHeaders.ClientVersion, out var versions) ? versions.Single() : null,
            request.Content?.Headers.ContentType?.MediaType,
            request.Content?.Headers.ContentLength,
            body);

        int number;
        lock (_gate)
        {
            _requests.Add(recorded);
            number = _requests.Count;
        }

        return await respond(recorded, number, cancellationToken);
    }

    public static Task<HttpResponseMessage> Json<T>(HttpStatusCode status, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        Task.FromResult(new HttpResponseMessage(status) { Content = JsonContent.Create(value, info) });

    public static Task<HttpResponseMessage> Problem(string code, string? detail = null, int? retryAfterSeconds = null)
    {
        ErrorCatalog.TryGet(code, out var status, out _);
        var problem = ApiProblem.For(code, detail) with { RetryAfterSeconds = retryAfterSeconds };
        return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = JsonContent.Create(problem, DriveJsonContext.Default.ApiProblem, new MediaTypeHeaderValue(DriveMediaTypes.ProblemJson)),
        });
    }

    public static Task<HttpResponseMessage> Status(HttpStatusCode status, string? html = null) =>
        Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(html ?? "<html>bad gateway</html>", System.Text.Encoding.UTF8, "text/html"),
        });
}
