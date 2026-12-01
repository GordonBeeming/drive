import Foundation

// Runs under the same App Sandbox + application-groups entitlements as the extension, to show
// whether a sandboxed process can reach a socket a non-sandboxed daemon created in the group
// container, independent of whether the extension itself has been enabled by the user.
//   SandboxProbe <app-group-id>

let arguments = CommandLine.arguments
guard arguments.count >= 2 else {
    FileHandle.standardError.write(Data("usage: SandboxProbe <app-group-id>\n".utf8))
    exit(64)
}
guard let container = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: arguments[1]) else {
    print("no group container for \(arguments[1])")
    exit(1)
}
let path = container.appendingPathComponent(DriveConfig.socketFileName).path
print("sandboxed: \(ProcessInfo.processInfo.environment["APP_SANDBOX_CONTAINER_ID"] ?? "no")")
print("socket: \(path)")
do {
    let client = DaemonClient(socketPath: path)
    let reply = try client.send(DaemonClient.makeRequest(.hello))
    print("connected, daemon anchor \(reply.anchor ?? "-")")
} catch {
    print("failed: \(error)")
    exit(2)
}
