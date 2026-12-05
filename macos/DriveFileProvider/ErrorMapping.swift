import FileProvider
import Foundation

/// Maps every failure the shim can see to an NSFileProviderError the system understands.
/// `.serverUnreachable` matters most: it makes macOS retry later and show the item as
/// offline instead of surfacing a hard failure.
func fileProviderError(from error: Error) -> Error {
    if let client = error as? DaemonClientError {
        switch client {
        case .noContainer, .appGroupMismatch, .unreachable, .transport:
            return NSFileProviderError(.serverUnreachable)
        case .mismatchedReply:
            return NSFileProviderError(.cannotSynchronize)
        case .remote(let remote):
            switch remote.code {
            case .notFound: return NSFileProviderError(.noSuchItem)
            case .exists: return NSFileProviderError(.filenameCollision)
            case .pendingUpload:
                // Another device has changes it is still uploading, so this one cannot open the file yet. Of the
                // codes the system understands, `.unsyncedEdits` is one it treats as transient: it does not park the
                // whole item behind `signalErrorResolved` the way `.cannotSynchronize` and `.serverUnreachable`
                // are, so opening the file again after the upload commits works with nothing more to do. Whatever
                // the code, the opener sees the system's own "Operation timed out" (ETIMEDOUT) on this macOS.
                return NSFileProviderError(.unsyncedEdits, userInfo: [NSLocalizedDescriptionKey: remote.message])
            case .versionConflict:
                // The file changed under an edit based on an older version. The system keeps the edit and treats
                // the item as conflicting instead of the daemon uploading it over the newer version.
                let info = [NSLocalizedDescriptionKey: remote.message]
                if #available(macOS 26.0, *) {
                    // Built from the raw code of NSFileProviderErrorLocalVersionConflictingWithServer (-2015, macOS 26): the
                    // Swift case only exists in newer SDKs, and naming it would stop the extension building on an older Xcode.
                    return NSError(domain: NSFileProviderErrorDomain, code: -2015, userInfo: info)
                }
                // Before macOS 26 there is no code for this. `.unsyncedEdits` makes the system keep the local edit and try
                // again; `.noSuchItem` would have it delete the file.
                return NSFileProviderError(.unsyncedEdits, userInfo: info)
            case .notEmpty:
                // The system re-creates the folder from the extension's latest metadata and enumerates what it missed.
                return NSFileProviderError(.directoryNotEmpty, userInfo: [NSLocalizedDescriptionKey: remote.message])
            case .invalid: return NSFileProviderError(.cannotSynchronize)
            case .unavailable: return NSFileProviderError(.serverUnreachable)
            case .internalError: return NSFileProviderError(.cannotSynchronize)
            }
        }
    }
    if (error as NSError).domain == NSFileProviderErrorDomain {
        return error
    }
    if error is CocoaError || (error as NSError).domain == NSCocoaErrorDomain {
        return error
    }
    return NSFileProviderError(.cannotSynchronize)
}
