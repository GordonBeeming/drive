namespace Drive.Cli;

internal static class ApiUrl
{
    /// <summary>
    /// Validates an API address. Credentials and tokens travel to it, so it must be https; plain http is
    /// accepted only for this machine, where the Aspire development API listens.
    /// </summary>
    public static Uri Parse(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || string.IsNullOrEmpty(uri.Host))
        {
            throw new UsageException($"'{text}' is not a valid API address. Use something like https://drive.example.com.");
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
        {
            throw new UsageException("The API address must use https, because your password and tokens are sent to it. Plain http is allowed only for localhost.");
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new UsageException("The API address must not have a query string or fragment.");
        }

        // Routes are absolute paths from the host, so a path here would be silently dropped.
        if (uri.AbsolutePath != "/")
        {
            throw new UsageException("The API address must not have a path; give the base address only, without /v1.");
        }

        return new Uri(uri.GetLeftPart(UriPartial.Authority));
    }
}
