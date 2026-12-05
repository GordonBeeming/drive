namespace Drive.Contracts.Errors;

/// <summary>
/// An RFC 9457 problem details body, sent with media type <c>application/problem+json</c>. The
/// <see cref="Code"/> is the stable member clients branch on. The optional members are populated only
/// for the codes that document them. Nothing here ever carries internal detail, a token or file content.
/// </summary>
/// <param name="Type">A <c>urn:drive:error:{code}</c> URI.</param>
/// <param name="Title">A short, fixed summary for the code.</param>
/// <param name="Status">The HTTP status.</param>
/// <param name="Detail">A human-readable explanation specific to this occurrence.</param>
/// <param name="Instance">The request path.</param>
/// <param name="Code">One of <see cref="ErrorCodes"/>.</param>
/// <param name="MissingChunks">For <c>chunks_missing</c>.</param>
/// <param name="MinimumClientVersion">For <c>client_too_old</c>.</param>
/// <param name="Limit">For <c>limit_exceeded</c>: the limit that was breached.</param>
/// <param name="RetryAfterSeconds">For <c>rate_limited</c> and <c>storage_unavailable</c>.</param>
public sealed record ApiProblem(
    string Type,
    string Title,
    int Status,
    string? Detail,
    string? Instance,
    string Code,
    IReadOnlyList<ContentHash>? MissingChunks = null,
    string? MinimumClientVersion = null,
    long? Limit = null,
    int? RetryAfterSeconds = null)
{
    /// <summary>Builds the problem for a defined code, using the catalog's status and title.</summary>
    public static ApiProblem For(string code, string? detail = null, string? instance = null)
    {
        if (!ErrorCatalog.TryGet(code, out var status, out var title))
        {
            throw new ArgumentException($"'{code}' is not a defined error code.", nameof(code));
        }

        return new ApiProblem(ErrorCatalog.TypeUri(code), title, status, detail, instance, code);
    }
}

/// <summary>
/// Thrown by an <see cref="Client.IDriveApi"/> implementation when the API answers with a problem
/// (or, for a non-problem failure, a synthesised one).
/// </summary>
public sealed class DriveApiException : Exception
{
    public DriveApiException(ApiProblem problem)
        : base(problem?.Detail ?? problem?.Title)
    {
        ArgumentNullException.ThrowIfNull(problem);
        Problem = problem;
    }

    public ApiProblem Problem { get; }

    /// <summary>Shorthand for <c>Problem.Code</c>.</summary>
    public string Code => Problem.Code;

    /// <summary>Shorthand for <c>Problem.Status</c>.</summary>
    public int Status => Problem.Status;
}
