using Drive.Contracts.Errors;

namespace Drive.Client;

/// <summary>
/// The API could not be reached or did not answer in time. It is separate from
/// <see cref="Drive.Contracts.Errors.DriveApiException"/>, which means the API answered and said no.
/// </summary>
public sealed class DriveConnectionException : Exception, IConnectionFailure
{
    public DriveConnectionException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    /// <summary>The message is already written for a person and never contains a token or a body.</summary>
    public string Reason => Message;

    /// <summary>True when the failure was a local timeout rather than a refused or dropped connection.</summary>
    public bool IsTimeout { get; init; }
}
