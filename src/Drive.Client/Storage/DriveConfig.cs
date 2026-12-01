using Drive.Contracts;

namespace Drive.Client.Storage;

/// <summary>The non-secret settings the CLI and daemon share. Every member is optional until login fills it in.</summary>
public sealed record DriveConfig(string? ApiUrl = null, DeviceId? DeviceId = null, string? DeviceName = null);
