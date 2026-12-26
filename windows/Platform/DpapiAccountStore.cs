using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Livenook.Core.Abstractions;
using Livenook.Core.Protocol;

namespace Livenook.Platform;

/// <summary>
/// Windows DPAPI (CurrentUser) encrypted credential store for optional Bilibili &amp; Douyu login sessions.
/// Stores opaque encrypted blobs under `%LOCALAPPDATA%\Livenook\accounts\auth-{site}.dat`.
/// Never writes plaintext cookies to disk and never reads external browser cookies.
/// </summary>
public sealed class DpapiAccountStore : IAccountStore
{
    private const uint CryptProtectUiForbidden = 0x01;
    private static readonly byte[] EntropyBytes = Encoding.UTF8.GetBytes("Livenook.Windows.AccountStore.v1");

    private readonly object _gate = new();
    private readonly Dictionary<string, string?> _cache = new(StringComparer.Ordinal);
    private readonly string _storageDirectory;

    public DpapiAccountStore(string? storageDirectory = null)
    {
        _storageDirectory = string.IsNullOrWhiteSpace(storageDirectory)
            ? GetDefaultStorageDirectory()
            : storageDirectory;
    }

    public string StorageDirectory => _storageDirectory;

    public static string GetDefaultStorageDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Livenook",
            "accounts"
        );

    public string? Load(string siteCode)
    {
        if (!ProtocolContracts.SupportedAuthSites.Contains(siteCode))
        {
            return null;
        }

        lock (_gate)
        {
            if (_cache.TryGetValue(siteCode, out var cached))
            {
                return cached;
            }

            var path = FilePathFor(siteCode);
            string? loaded = null;
            try
            {
                if (File.Exists(path))
                {
                    var protectedBytes = File.ReadAllBytes(path);
                    var plainBytes = TransformCurrentUserBlob(protectedBytes, protect: false);
                    if (plainBytes is not null && plainBytes.Length > 0)
                    {
                        var text = Encoding.UTF8.GetString(plainBytes).Trim();
                        if (!string.IsNullOrEmpty(text))
                        {
                            loaded = text;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                loaded = null;
            }

            _cache[siteCode] = loaded;
            return loaded;
        }
    }

    public bool Save(string siteCode, string payloadJson)
    {
        if (!ProtocolContracts.SupportedAuthSites.Contains(siteCode))
        {
            return false;
        }

        var trimmed = (payloadJson ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        lock (_gate)
        {
            var plainBytes = Encoding.UTF8.GetBytes(trimmed);
            var protectedBytes = TransformCurrentUserBlob(plainBytes, protect: true);
            if (protectedBytes is null)
            {
                return false;
            }

            var target = FilePathFor(siteCode);
            var tmp = $"{target}.{Guid.NewGuid():N}.tmp";
            try
            {
                Directory.CreateDirectory(_storageDirectory);
                File.WriteAllBytes(tmp, protectedBytes);
                File.Move(tmp, target, overwrite: true);
                _cache[siteCode] = trimmed;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try
                {
                    File.Delete(tmp);
                }
                catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                {
                }

                return false;
            }
        }
    }

    public bool Clear(string siteCode)
    {
        if (!ProtocolContracts.SupportedAuthSites.Contains(siteCode))
        {
            return false;
        }

        lock (_gate)
        {
            try
            {
                File.Delete(FilePathFor(siteCode));
            }
            catch (DirectoryNotFoundException)
            {
                // No account directory yet.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }

            _cache[siteCode] = null;
            return true;
        }
    }

    public bool IsLoggedIn(string siteCode) => Load(siteCode) is not null;

    public string GetAccountName(string siteCode)
    {
        var raw = Load(siteCode);
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (
                doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("name", out var prop)
                && prop.ValueKind == JsonValueKind.String
            )
            {
                return (prop.GetString() ?? string.Empty).Trim();
            }
        }
        catch (JsonException)
        {
        }

        return string.Empty;
    }

    public string FilePathFor(string siteCode) => Path.Combine(_storageDirectory, $"auth-{siteCode}.dat");

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut
    );

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[]? TransformCurrentUserBlob(byte[] inputBytes, bool protect)
    {
        var inHandle = GCHandle.Alloc(inputBytes, GCHandleType.Pinned);
        var entHandle = GCHandle.Alloc(EntropyBytes, GCHandleType.Pinned);
        var outBlob = default(DataBlob);
        try
        {
            var inBlob = new DataBlob { cbData = inputBytes.Length, pbData = inHandle.AddrOfPinnedObject() };
            var entBlob = new DataBlob { cbData = EntropyBytes.Length, pbData = entHandle.AddrOfPinnedObject() };

            var ok = protect
                ? CryptProtectData(ref inBlob, "LivenookAuth", ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob);
            if (!ok)
            {
                return null;
            }

            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (outBlob.pbData != IntPtr.Zero)
            {
                LocalFree(outBlob.pbData);
            }

            entHandle.Free();
            inHandle.Free();
        }
    }
}
