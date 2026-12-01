import FileProvider
import Foundation

/// Maps between the identifiers on the wire and the system's. The wire names the root folder
/// "root"; the system has its own constant for it.
public func fileProviderIdentifier(forWire id: String) -> NSFileProviderItemIdentifier {
    id == wireRootIdentifier ? .rootContainer : NSFileProviderItemIdentifier(id)
}

public func wireIdentifier(for identifier: NSFileProviderItemIdentifier) -> String {
    identifier == .rootContainer ? wireRootIdentifier : identifier.rawValue
}
