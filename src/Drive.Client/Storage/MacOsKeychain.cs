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

    // A token pair is a few hundred bytes; anything near this size is not ours.
    private const long MaxSecretBytes = 64 * 1024;

    public const int Success = 0;
    public const int ItemNotFound = -25300;
    public const int DuplicateItem = -25299;

    private static readonly Lazy<Symbols> Loaded = new(Symbols.Load);

    // The legacy Keychain objects behind SecItem* take internal locks in an order that differs between calls, so two
    // threads of one process inside the framework at once can deadlock there with no prompt and no CPU use (seen as
    // threads parked in SecItemUpdate and SecItemAdd). One call at a time per process; other processes are
    // serialised by the Keychain daemon itself.
    private static readonly Lock Gate = new();

    /// <summary>Reads the secret stored for the service and account, or null when there is none.</summary>
    public static byte[]? Read(string service, string account)
    {
        lock (Gate)
        {
            return ReadCore(service, account);
        }
    }

    private static byte[]? ReadCore(string service, string account)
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
            var size = CoreFoundation.CFDataGetLength(result);
            if (size < 0 || size > MaxSecretBytes)
            {
                throw new KeychainException("read (the stored item is not a token pair)", -1);
            }

            var length = (int)size;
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
        lock (Gate)
        {
            WriteCore(service, account, secret);
        }
    }

    private static void WriteCore(string service, string account, ReadOnlySpan<byte> secret)
    {
        var symbols = Loaded.Value;
        using var scope = new CfScope();
        var data = scope.NewSecretData(secret);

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

        // This is a login-keychain item (the data-protection keychain needs a signed, entitled app), so what
        // protects it is the user's login keychain and its access list. The accessibility attribute asks for
        // "after first unlock, this device only", which the legacy keychain may ignore; the intent is that the
        // LaunchAgent can refresh tokens after a reboot without a prompt and the item is not synced elsewhere.
        var item = scope.NewDictionary(symbols);
        AddItemKey(scope, symbols, item, service, account);
        CoreFoundation.CFDictionarySetValue(item, symbols.ValueData, data);
        CoreFoundation.CFDictionarySetValue(item, symbols.Accessible, symbols.AccessibleAfterFirstUnlockThisDeviceOnly);

        status = Security.SecItemAdd(item, out _);
        if (status == DuplicateItem)
        {
            // Another process created the item between our update and our add; its item is there to update now.
            status = Security.SecItemUpdate(query, changes);
            if (status != Success)
            {
                throw new KeychainException("update", status);
            }

            return;
        }

        if (status != Success)
        {
            throw new KeychainException("add", status);
        }
    }

    /// <summary>Removes the item. Succeeds when it does not exist.</summary>
    public static void Delete(string service, string account)
    {
        lock (Gate)
        {
            DeleteCore(service, account);
        }
    }

    private static void DeleteCore(string service, string account)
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
        private readonly List<nint> _secrets = [];

        public nint NewDictionary(Symbols symbols) => Track(
            CoreFoundation.CFDictionaryCreateMutable(0, 0, symbols.KeyCallBacks, symbols.ValueCallBacks));

        public nint NewString(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            return Track(CoreFoundation.CFStringCreateWithBytes(0, bytes, bytes.Length, Utf8Encoding, false));
        }

        /// <summary>
        /// Holds a copy of a secret in a mutable CFData so it can be zeroed before it is freed; releasing the
        /// object alone would leave the bytes in freed memory. The Keychain keeps its own copy.
        /// </summary>
        public nint NewSecretData(ReadOnlySpan<byte> value)
        {
            var data = Track(CoreFoundation.CFDataCreateMutable(0, 0));
            CoreFoundation.CFDataAppendBytes(data, value, value.Length);
            _secrets.Add(data);
            return data;
        }

        public void Dispose()
        {
            foreach (var secret in _secrets)
            {
                var pointer = CoreFoundation.CFDataGetMutableBytePtr(secret);
                if (pointer != null)
                {
                    new Span<byte>(pointer, (int)CoreFoundation.CFDataGetLength(secret)).Clear();
                }
            }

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
        public static partial nint CFDataCreateMutable(nint allocator, nint capacity);

        [LibraryImport(CoreFoundationPath)]
        public static partial void CFDataAppendBytes(nint data, ReadOnlySpan<byte> bytes, nint length);

        [LibraryImport(CoreFoundationPath)]
        public static partial byte* CFDataGetMutableBytePtr(nint data);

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
        : base($"The Keychain {operation} failed (OSStatus {status}).{Hint(status)}")
    {
        Status = status;
    }

    public int Status { get; }

    private static string Hint(int status) => status switch
    {
        // errSecInteractionNotAllowed: locked, or no login session to show a prompt in (ssh, a daemon before login).
        -25308 => " The login keychain is locked or there is no user session to unlock it; unlock it by logging in to the Mac, then try again.",

        // errSecAuthFailed, errSecUserCanceled, errSecInvalidOwnerEdit: access was refused.
        -25293 or -128 => " Access to the Keychain item was refused.",

        // errSecNotAvailable, errSecNoSuchKeychain: nothing to store into.
        -25291 or -25294 => " No login keychain is available for this user.",

        // errSecMissingEntitlement: the binary lacks what the data-protection keychain needs.
        -34018 => " This build is not entitled to use the Keychain.",
        _ => string.Empty,
    };
}
