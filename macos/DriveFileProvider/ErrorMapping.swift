import FileProvider
import Foundation

/// Maps every failure the shim can see to an NSFileProviderError the system understands.
/// `.serverUnreachable` matters most: it makes macOS retry later and show the item as
/// offline instead of surfacing a hard failure.
func fileProviderError(from error: Error) -> Error {
    if let client = error as? DaemonClientError {
        switch client {
        case .noContainer, .unreachable, .transport:
            return NSFileProviderError(.serverUnreachable)
        case .mismatchedReply:
            return NSFileProviderError(.cannotSynchronize)
        case .remote(let remote):
            switch remote.code {
            case .notFound: return NSFileProviderError(.noSuchItem)
            case .exists: return NSFileProviderError(.filenameCollision)
            case .versionConflict: return NSFileProviderError(.cannotSynchronize)
            case .invalid: return NSFileProviderError(.cannotSynchronize)
            case .unavailable: return NSFileProviderError(.serverUnreachable)
            case .internalError: return NSFileProviderError(.cannotSynchronize)
            }
        }
    }
    if error is CocoaError || (error as NSError).domain == NSCocoaErrorDomain {
        return error
    }
    return NSFileProviderError(.cannotSynchronize)
}
