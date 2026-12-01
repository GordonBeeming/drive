using System.Text.Json;
using Drive.Contracts;
using Drive.Contracts.Errors;

namespace Drive.Api.Infrastructure;

public static class Problems
{
    public static ApiProblem Build(HttpContext context, string code, string? detail = null) =>
        ApiProblem.For(code, detail, context.Request.Path.Value);

    public static async Task WriteAsync(HttpContext context, ApiProblem problem)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = problem.Status;
        context.Response.ContentType = DriveMediaTypes.ProblemJson;
        if (problem.RetryAfterSeconds is { } retry)
        {
            context.Response.Headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        await JsonSerializer.SerializeAsync(
            context.Response.Body,
            problem,
            DriveJsonContext.Default.ApiProblem,
            context.RequestAborted).ConfigureAwait(false);
    }

    public static ApiProblem From(HttpContext context, ApiException ex) =>
        Build(context, ex.Code, ex.Detail) with
        {
            MissingChunks = ex.MissingChunks,
            Limit = ex.Limit,
            RetryAfterSeconds = ex.RetryAfterSeconds,
        };
}
