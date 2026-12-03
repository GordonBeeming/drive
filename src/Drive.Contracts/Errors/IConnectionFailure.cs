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
}
