using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Cleaner.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security.Cryptography.Catalog;
using Windows.Win32.Security.WinTrust;

namespace Cleaner.Windows;

/// <summary>Signature and version details. Checks run offline: no certificate server is ever contacted.</summary>
public sealed unsafe class RealPrograms(IFiles files) : IPrograms
{
    private static readonly Guid Verify = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private readonly ConcurrentDictionary<string, ProgramIdentity?> _seen = new(StringComparer.OrdinalIgnoreCase);

    public ProgramIdentity? Identify(string path)
    {
        if (files.Stat(path) is not { IsFolder: false, IsLink: false, IsCloudOnly: false } e) return null;
        return _seen.GetOrAdd($"{path}|{e.Size}|{e.ChangedUtc.Ticks}", _ => Look(path));
    }

    public ProgramIdentity? Describe(string path) =>
        files.Stat(path) is not { IsFolder: false, IsLink: false, IsCloudOnly: false } e ? null : _seen.GetOrAdd($"details|{path}|{e.Size}|{e.ChangedUtc.Ticks}", _ => Look(path, false));

    private static ProgramIdentity? Look(string path, bool signature = true)
    {
        if (WinPath.Normalize(path) is not { } p) return null;
        try
        {
            var valid = false;
            var signer = signature ? Signer(p, out valid) : null;
            var isMsi = WinPath.Extension(p) == ".msi";
            var v = isMsi ? null : FileVersionInfo.GetVersionInfo(p);
            string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            var version = Text(v?.ProductVersion) ?? Text(v?.FileVersion);
            if (signer is null && v?.ProductName is null && v?.CompanyName is null) return null;
            return new ProgramIdentity(valid, signer, Text(v?.CompanyName), Text(v?.ProductName), version);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or COMException or System.Security.Cryptography.CryptographicException) { return null; }
    }

    /// <summary>The signer's name, and whether Windows trusts the signature. Looks inside the file, then in Windows' catalogs.</summary>
    public static string? Signer(string path, out bool valid)
    {
        fixed (char* file = path)
        {
            var info = new WINTRUST_FILE_INFO { cbStruct = (uint)sizeof(WINTRUST_FILE_INFO), pcwszFilePath = new PCWSTR(file) };
            var data = New();
            data.dwUnionChoice = WINTRUST_DATA_UNION_CHOICE.WTD_CHOICE_FILE;
            data.Anonymous.pFile = &info;
            var name = Run(ref data, out valid, out var code);
            if (valid || code != unchecked((int)0x800B0100)) return name; // anything but "no signature inside"
        }
        return CatalogSigner(path, out valid);
    }

    private static WINTRUST_DATA New() => new()
    {
        cbStruct = (uint)sizeof(WINTRUST_DATA), dwUIChoice = WINTRUST_DATA_UICHOICE.WTD_UI_NONE, fdwRevocationChecks = WINTRUST_DATA_REVOCATION_CHECKS.WTD_REVOKE_NONE,
        dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_VERIFY, dwProvFlags = WINTRUST_DATA_PROVIDER_FLAGS.WTD_CACHE_ONLY_URL_RETRIEVAL,
    };

    private static string? Run(ref WINTRUST_DATA data, out bool valid, out int code)
    {
        var action = Verify;
        string? name = null;
        fixed (WINTRUST_DATA* d = &data)
        {
            code = PInvoke.WinVerifyTrust(new HWND(new IntPtr(-1)), &action, d);
            valid = code == 0;
            var state = PInvoke.WTHelperProvDataFromStateData(d->hWVTStateData);
            var signer = state is null ? null : WTHelperGetProvSignerFromChain(state, 0, 0, 0);
            if (signer is not null && signer->csCertChain > 0 && signer->pasCertChain[0].pCert is not null)
            {
                using var cert = new X509Certificate2((IntPtr)signer->pasCertChain[0].pCert);
                name = cert.GetNameInfo(X509NameType.SimpleName, false);
            }
            d->dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_CLOSE;
            PInvoke.WinVerifyTrust(new HWND(new IntPtr(-1)), &action, d);
        }
        return name;
    }

    [DllImport("wintrust.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern CRYPT_PROVIDER_SGNR* WTHelperGetProvSignerFromChain(void* data, uint signer, int counter, uint counterSigner);

    private static string? CatalogSigner(string path, out bool valid)
    {
        valid = false;
        using var h = RealFiles.OpenAsItself(path, 0x1);
        if (h.IsInvalid) return null;
        var file = (HANDLE)h.DangerousGetHandle();
        nint admin = 0;
        fixed (char* algorithm = "SHA256")
        {
            if (!PInvoke.CryptCATAdminAcquireContext2(&admin, null, new PCWSTR(algorithm), null, 0)) return null;
        }
        try
        {
            uint size = 64;
            var hash = stackalloc byte[64];
            if (!PInvoke.CryptCATAdminCalcHashFromFileHandle2(admin, file, &size, hash, 0)) return null;
            nint previous = 0;
            var catalog = PInvoke.CryptCATAdminEnumCatalogFromHash(admin, hash, size, 0, &previous);
            if (catalog == 0) return null;
            try
            {
                var info = new CATALOG_INFO { cbStruct = (uint)sizeof(CATALOG_INFO) };
                if (!PInvoke.CryptCATCatalogInfoFromContext(catalog, &info, 0)) return null;
                fixed (char* f = path) fixed (char* tag = Convert.ToHexString(new ReadOnlySpan<byte>(hash, (int)size)))
                {
                    var c = new WINTRUST_CATALOG_INFO
                    {
                        cbStruct = (uint)sizeof(WINTRUST_CATALOG_INFO), pcwszCatalogFilePath = new PCWSTR((char*)&info.wszCatalogFile), pcwszMemberFilePath = new PCWSTR(f), pcwszMemberTag = new PCWSTR(tag),
                        pbCalculatedFileHash = hash, cbCalculatedFileHash = size, hCatAdmin = admin,
                    };
                    var data = New();
                    data.dwUnionChoice = WINTRUST_DATA_UNION_CHOICE.WTD_CHOICE_CATALOG;
                    data.Anonymous.pCatalog = &c;
                    return Run(ref data, out valid, out _);
                }
            }
            finally { PInvoke.CryptCATAdminReleaseCatalogContext(admin, catalog, 0); }
        }
        finally { PInvoke.CryptCATAdminReleaseContext(admin, 0); }
    }
}
