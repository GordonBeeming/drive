using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Drive.Contracts;
using Drive.Contracts.Errors;

namespace Drive.Api.Tests.Infrastructure;

/// <summary>A thin typed wrapper over <see cref="HttpClient"/> that speaks the contract's JSON.</summary>
public sealed class ApiClient(HttpClient http)
{
    public const string ClientVersion = "0.1.0";

    public HttpClient Http { get; } = http;

    public string? AccessToken { get; set; }

    public string? ClientVersionHeader { get; set; } = ClientVersion;

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (ClientVersionHeader is not null)
        {
            request.Headers.Add(DriveHeaders.ClientVersion, ClientVersionHeader);
        }

        if (AccessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        }

        if (body is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(body, body.GetType(), DriveJsonContext.Default),
                Encoding.UTF8,
                DriveMediaTypes.Json);
        }
        else if (content is not null)
        {
            request.Content = content;
        }

        return await Http.SendAsync(request);
    }

    public async Task<T> SendAsync<T>(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await SendAsync(method, path, body);
        await EnsureAsync(response, expected);
        return await ReadAsync<T>(response);
    }

    public Task<T> GetAsync<T>(string path) => SendAsync<T>(HttpMethod.Get, path);

    public Task<T> PostAsync<T>(string path, object body, HttpStatusCode expected = HttpStatusCode.OK) =>
        SendAsync<T>(HttpMethod.Post, path, body, expected);

    public Task<T> PutAsync<T>(string path) => SendAsync<T>(HttpMethod.Put, path);

    public async Task NoContentAsync(HttpMethod method, string path, object? body = null)
    {
        using var response = await SendAsync(method, path, body);
        await EnsureAsync(response, HttpStatusCode.NoContent);
    }

    /// <summary>Sends the request and asserts it fails with this status and error code; returns the problem.</summary>
    public async Task<ApiProblem> ExpectAsync(HttpMethod method, string path, int status, string code, object? body = null, HttpContent? content = null)
    {
        using var response = await SendAsync(method, path, body, content);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True((int)response.StatusCode == status, $"{method} {path}: expected {status} {code} but got {(int)response.StatusCode}: {text}");
        Assert.Equal(DriveMediaTypes.ProblemJson, response.Content.Headers.ContentType?.MediaType);
        var problem = JsonSerializer.Deserialize(text, DriveJsonContext.Default.ApiProblem)!;
        Assert.Equal(code, problem.Code);
        Assert.Equal(status, problem.Status);
        return problem;
    }

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return (T)JsonSerializer.Deserialize(text, typeof(T), DriveJsonContext.Default)!;
    }

    public static async Task EnsureAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode != expected)
        {
            Assert.Fail($"Expected {(int)expected} but got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }
    }
}
