namespace Drive.Contracts.Errors;

/// <summary>
/// Marks an exception that means the API could not be reached or did not answer in time, as opposed to an answer
/// that said no. Callers that must tell "try again later" from "refused" test for this interface instead of
/// matching a client exception by name. <c>DriveConnectionException</c> in <c>Drive.Client</c> implements it.
/// </summary>
public interface IConnectionFailure
{
    /// <summary>A short description that is safe to show a person.</summary>
    string Reason { get; }

    /// <summary>
    /// True when the call ran out of time (a local timeout while connecting, waiting for the answer or reading it), false
    /// when the API was refused or unreachable. A timed-out batch may well have been applied on the server, and the same
    /// batch at the same size is likely to time out again; an unreachable API says the device is offline.
    /// </summary>
    bool IsTimeout { get; }
}
