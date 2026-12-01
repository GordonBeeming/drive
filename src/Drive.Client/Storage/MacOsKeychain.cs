using System.Runtime.InteropServices;
using System.Text;

namespace Drive.Client.Storage;

/// <summary>
/// The few Core Foundation and Security calls needed to keep one generic password item. The constants
/// the Security framework exposes as global variables are resolved with <see cref="NativeLibrary"/>
/// rather than hard-coded, because their values are pointers that only exist at run time.
/// </summary>
internal static unsafe partial class MacOsKeychain
{
    private const string CoreFoundationPath = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string SecurityPath = "/System/Library/Frameworks/Security.framework/Security";
    private const uint Utf8Encoding = 0x08000100;

    public const int Success = 0;
    public const int ItemNotFound = -25300;

    private static readonly Lazy<Symbols> Loaded = new(Symbols.Load);

    /// <summary>Reads the secret stored for the service and account, or null when there is none.</summary>
    public static byte[]? Read(string service, string account)
    {
        var symbols = Loaded.Value;
        using var scope = new CfScope();
        var query = scope.NewDictionary(symbols);
        AddItemKey(scope, symbols, query, service, account);
        CoreFoundation.CFDictionarySetValue(query, symbols.ReturnData, symbols.True);
        CoreFoundation.CFDictionarySetValue(query, symbols.MatchLimit, symbols.MatchLimitOne);

        var status = Security.SecItemCopyMatching(query, out var result);
        if (status == ItemNotFound)
        {
            return null;
        }

        if (status != Success)
        {
            throw new KeychainException("read", status);
        }

        try
        {
            var length = (int)CoreFoundation.CFDataGetLength(result);
            var bytes = new byte[length];
            new ReadOnlySpan<byte>(CoreFoundation.CFDataGetBytePtr(result), length).CopyTo(bytes);
            return bytes;
        }
        finally
        {
            CoreFoundation.CFRelease(result);
        }
    }

    /// <summary>Creates the item, or replaces its secret when it already exists.</summary>
    public static void Write(string service, string account, ReadOnlySpan<byte> secret)
    {
        var symbols = Loaded.Value;
        using var scope = new CfScope();
        var data = scope.NewData(secret);

        var query = scope.NewDictionary(symbols);
        AddItemKey(scope, symbols, query, service, account);
        var changes = scope.NewDictionary(symbols);
        CoreFoundation.CFDictionarySetValue(changes, symbols.ValueData, data);

        var status = Security.SecItemUpdate(query, changes);
        if (status == Success)
        {
            return;
        }

        if (status != ItemNotFound)
        {
            throw new KeychainException("update", status);
        }

        // Readable once the user has logged in so the LaunchAgent can refresh tokens after a reboot
        // without a keychain prompt, and never copied to another device.
        var item = scope.NewDictionary(symbols);
        AddItemKey(scope, symbols, item, service, account);
        CoreFoundation.CFDictionarySetValue(item, symbols.ValueData, data);
        CoreFoundation.CFDictionarySetValue(item, symbols.Accessible, symbols.AccessibleAfterFirstUnlockThisDeviceOnly);

        status = Security.SecItemAdd(item, out _);
        if (status != Success)
        {
            throw new KeychainException("add", status);
        }
    }

    /// <summary>Removes the item. Succeeds when it does not exist.</summary>
    public static void Delete(string service, string account)
    {
        var symbols = Loaded.Value;
        using var scope = new CfScope();
        var query = scope.NewDictionary(symbols);
        AddItemKey(scope, symbols, query, service, account);

        var status = Security.SecItemDelete(query);
        if (status != Success && status != ItemNotFound)
        {
            throw new KeychainException("delete", status);
        }
    }

    private static void AddItemKey(CfScope scope, Symbols symbols, nint dictionary, string service, string account)
    {
        CoreFoundation.CFDictionarySetValue(dictionary, symbols.Class, symbols.ClassGenericPassword);
        CoreFoundation.CFDictionarySetValue(dictionary, symbols.Service, scope.NewString(service));
        CoreFoundation.CFDictionarySetValue(dictionary, symbols.Account, scope.NewString(account));
    }

    /// <summary>Owns every Core Foundation object created for one call and releases them together.</summary>
    private sealed class CfScope : IDisposable
    {
        private readonly List<nint> _owned = [];

        public nint NewDictionary(Symbols symbols) => Track(
            CoreFoundation.CFDictionaryCreateMutable(0, 0, symbols.KeyCallBacks, symbols.ValueCallBacks));

        public nint NewString(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            return Track(CoreFoundation.CFStringCreateWithBytes(0, bytes, bytes.Length, Utf8Encoding, false));
        }

        public nint NewData(ReadOnlySpan<byte> value) => Track(CoreFoundation.CFDataCreate(0, value, value.Length));

        public void Dispose()
        {
            foreach (var handle in _owned)
            {
                CoreFoundation.CFRelease(handle);
            }
        }

        private nint Track(nint handle)
        {
            if (handle == 0)
            {
                throw new KeychainException("allocate", -1);
            }

            _owned.Add(handle);
            return handle;
        }
    }

    private sealed class Symbols
    {
        public nint Class { get; private init; }
        public nint ClassGenericPassword { get; private init; }
        public nint Service { get; private init; }
        public nint Account { get; private init; }
        public nint ValueData { get; private init; }
        public nint ReturnData { get; private init; }
        public nint MatchLimit { get; private init; }
        public nint MatchLimitOne { get; private init; }
        public nint Accessible { get; private init; }
        public nint AccessibleAfterFirstUnlockThisDeviceOnly { get; private init; }
        public nint True { get; private init; }
        public nint KeyCallBacks { get; private init; }
        public nint ValueCallBacks { get; private init; }

        public static Symbols Load()
        {
            var security = NativeLibrary.Load(SecurityPath);
            var foundation = NativeLibrary.Load(CoreFoundationPath);

            // Each exported constant is a variable holding a CFStringRef, so read through the address.
            static nint Read(nint library, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));

            return new Symbols
            {
                Class = Read(security, "kSecClass"),
                ClassGenericPassword = Read(security, "kSecClassGenericPassword"),
                Service = Read(security, "kSecAttrService"),
                Account = Read(security, "kSecAttrAccount"),
                ValueData = Read(security, "kSecValueData"),
                ReturnData = Read(security, "kSecReturnData"),
                MatchLimit = Read(security, "kSecMatchLimit"),
                MatchLimitOne = Read(security, "kSecMatchLimitOne"),
                Accessible = Read(security, "kSecAttrAccessible"),
                AccessibleAfterFirstUnlockThisDeviceOnly = Read(security, "kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly"),
                True = Read(foundation, "kCFBooleanTrue"),

                // The callback tables are structs passed by address, not pointers to read through.
                KeyCallBacks = NativeLibrary.GetExport(foundation, "kCFTypeDictionaryKeyCallBacks"),
                ValueCallBacks = NativeLibrary.GetExport(foundation, "kCFTypeDictionaryValueCallBacks"),
            };
        }
    }

    private static partial class CoreFoundation
    {
        [LibraryImport(CoreFoundationPath)]
        public static partial void CFRelease(nint cf);

        [LibraryImport(CoreFoundationPath)]
        public static partial nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keyCallBacks, nint valueCallBacks);

        [LibraryImport(CoreFoundationPath)]
        public static partial void CFDictionarySetValue(nint dictionary, nint key, nint value);

        [LibraryImport(CoreFoundationPath)]
        public static partial nint CFStringCreateWithBytes(
            nint allocator,
            ReadOnlySpan<byte> bytes,
            nint length,
            uint encoding,
            [MarshalAs(UnmanagedType.U1)] bool isExternalRepresentation);

        [LibraryImport(CoreFoundationPath)]
        public static partial nint CFDataCreate(nint allocator, ReadOnlySpan<byte> bytes, nint length);

        [LibraryImport(CoreFoundationPath)]
        public static partial nint CFDataGetLength(nint data);

        [LibraryImport(CoreFoundationPath)]
        public static partial byte* CFDataGetBytePtr(nint data);
    }

    private static partial class Security
    {
        [LibraryImport(SecurityPath)]
        public static partial int SecItemCopyMatching(nint query, out nint result);

        [LibraryImport(SecurityPath)]
        public static partial int SecItemAdd(nint attributes, out nint result);

        [LibraryImport(SecurityPath)]
        public static partial int SecItemUpdate(nint query, nint attributesToUpdate);

        [LibraryImport(SecurityPath)]
        public static partial int SecItemDelete(nint query);
    }
}

/// <summary>A Keychain call failed. <see cref="Status"/> is the <c>OSStatus</c>; see <c>SecBase.h</c>.</summary>
public sealed class KeychainException : Exception
{
    public KeychainException(string operation, int status)
        : base($"The Keychain {operation} failed (OSStatus {status}).")
    {
        Status = status;
    }

    public int Status { get; }
}
