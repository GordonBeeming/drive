using Drive.Contracts;
using Drive.Contracts.Errors;

namespace Drive.Api.Infrastructure;

/// <summary>
/// An expected failure that becomes a problem details response. The detail is written for the caller,
/// so it never carries anything internal.
/// </summary>
public sealed class ApiException : Exception
{
    public ApiException(string code, string? detail = null)
        : base(detail ?? code)
    {
        Code = code;
        Detail = detail;
    }

    public string Code { get; }

    public string? Detail { get; }

    public IReadOnlyList<ContentHash>? MissingChunks { get; init; }

    public long? Limit { get; init; }

    public int? RetryAfterSeconds { get; init; }

    public static ApiException NotFound() => new(ErrorCodes.NotFound, "The resource was not found.");

    public static ApiException Invalid(string detail) => new(ErrorCodes.InvalidRequest, detail);

    public static ApiException TooMany(string detail, long limit) => new(ErrorCodes.LimitExceeded, detail) { Limit = limit };
}
