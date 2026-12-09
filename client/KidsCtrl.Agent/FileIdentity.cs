using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using KidsCtrl.Shared;

namespace KidsCtrl.Agent;

/// <summary>Everything we can say about an executable file for rule matching.</summary>
public sealed class FileIdentity
{
    public string Path { get; init; } = "";
    public string FileName => System.IO.Path.GetFileName(Path);
    public string? OriginalFileName { get; init; }
    public string? FileDescription { get; init; }
    public string? ProductName { get; init; }
    public string? CompanyName { get; init; }
    public string? FileVersion { get; init; }
    /// <summary>"file" (the PE's own resource) or a fallback.</summary>
    public string VersionSource { get; init; } = "file";

    /// <summary>Only "Valid" means that Windows verified the file and its certificate chain.</summary>
    public string SignatureStatus { get; init; } = "Unknown";
    /// <summary>Embedded or Catalog.</summary>
    public string? SignatureKind { get; init; }
    public bool IsSigned => SignatureStatus == "Valid";

    // These are set only when the signature is Valid, so no rule can match names from an untrusted signature.
    /// <summary>The signer of the file or its catalog.</summary>
    public CertName? Signer { get; init; }
    /// <summary>From the verified chain.</summary>
    public CertName? Issuer { get; init; }
    public CertName? Root { get; init; }
    /// <summary>In AppLocker's form. Informational.</summary>
    public string? AppLockerPublisher { get; init; }

    /// <summary>The subject an untrusted signature claims. Display only, never used for matching.</summary>
    public string? UnverifiedSigner { get; init; }


    public FileFacts ToFileFacts() => new()
    {
        OriginalFileName = OriginalFileName,
        SignatureStatus = SignatureStatus,
        SignatureKind = SignatureKind,
        Signer = Signer,
        Issuer = Issuer,
    };

    /// <summary>The file description, the product name, or the file name.</summary>
    public string DisplayName => FileDescription ?? ProductName ?? System.IO.Path.GetFileNameWithoutExtension(Path);

    /// <summary>
    /// Expensive, so the service goes through <see cref="InventoryItems"/>, which keeps the results in agent.db.
    /// </summary>
    public static FileIdentity Compute(string path)
    {
        string? orig = null, description = null, product = null, company = null, version = null;
        string versionSource = "file";
        // The file's own version resource, as App Control and AppLocker read it. The Windows version APIs would substitute
        // strings from a .mui file (OriginalFileName "charmap.exe.mui").
        var pe = PeVersionInfo.Read(path);
        if (pe != null)
        {
            orig = NullIfEmpty(pe.OriginalFileName);
            description = NullIfEmpty(pe.FileDescription);
            product = NullIfEmpty(pe.ProductName);
            company = NullIfEmpty(pe.CompanyName);
            version = pe.FileVersion?.ToString() ?? NullIfEmpty(pe.FileVersionString);
        }
        else
        {
            versionSource = "Windows version API (may come from a .mui file)";
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(path);
                orig = NullIfEmpty(vi.OriginalFilename);
                description = NullIfEmpty(vi.FileDescription);
                product = NullIfEmpty(vi.ProductName);
                company = NullIfEmpty(vi.CompanyName);
                version = NullIfEmpty(vi.FileVersion);
            }
            catch { }
        }

        var sig = Authenticode.Verify(path);
        bool valid = sig.Status == "Valid" && sig.Chain.Count > 0;
        return new FileIdentity
        {
            Path = path,
            OriginalFileName = orig,
            FileDescription = description,
            ProductName = product,
            CompanyName = company,
            FileVersion = version,
            VersionSource = versionSource,
            SignatureStatus = sig.Status,
            SignatureKind = sig.Kind,
            Signer = valid ? CertName.FromCertificate(sig.Chain[0]) : null,
            Issuer = valid && sig.Chain.Count > 1 ? CertName.FromCertificate(sig.Chain[1]) : null,
            Root = valid && sig.Chain.Count > 1 ? CertName.FromCertificate(sig.Chain[^1]) : null,
            AppLockerPublisher = valid ? ToAppLockerPublisher(sig.Chain[0].SubjectName) : null,
            UnverifiedSigner = !valid && sig.Chain.Count > 0 ? sig.Chain[0].Subject : null,
        };
    }

    static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    static string? DnPart(X500DistinguishedName dn, string oid)
    {
        foreach (var rdn in dn.EnumerateRelativeDistinguishedNames())
        {
            if (rdn.HasMultipleElements) continue;
            if (rdn.GetSingleElementType().Value == oid) return rdn.GetSingleElementValue();
        }
        return null;
    }

    /// <summary>O, L, S, C of the leaf subject (upper-cased in exported policies).</summary>
    static string ToAppLockerPublisher(X500DistinguishedName dn)
    {
        var parts = new List<string>();
        void Add(string label, string oid)
        {
            var v = DnPart(dn, oid);
            if (!string.IsNullOrEmpty(v)) parts.Add($"{label}={v.ToUpperInvariant()}");
        }
        Add("O", "2.5.4.10");
        Add("L", "2.5.4.7");
        Add("S", "2.5.4.8");
        Add("C", "2.5.4.6");
        if (parts.Count == 0)
        {
            var cn = DnPart(dn, "2.5.4.3");
            if (cn != null) parts.Add($"CN={cn.ToUpperInvariant()}");
        }
        return string.Join(", ", parts);
    }

    public void Print()
    {
        Console.WriteLine($"  Path               : {Path}");
        Console.WriteLine($"  File name          : {FileName}");
        Console.WriteLine($"  OriginalFileName   : {OriginalFileName ?? "(none)"}");
        Console.WriteLine($"  FileDescription    : {FileDescription ?? "(none)"}");
        Console.WriteLine($"  ProductName        : {ProductName ?? "(none)"}");
        Console.WriteLine($"  CompanyName        : {CompanyName ?? "(none)"}");
        Console.WriteLine($"  FileVersion        : {FileVersion ?? "(none)"}");
        if (VersionSource != "file") Console.WriteLine($"  Version info from  : {VersionSource}");
        if (IsSigned)
        {
            Console.WriteLine($"  Signature          : Valid ({SignatureKind}), verified by Windows up to a trusted root");
            Console.WriteLine($"  Signer             : {Signer!.Dn}");
            Console.WriteLine($"  Issuer             : {Issuer?.Dn ?? "(none)"}");
            Console.WriteLine($"  Root               : {Root?.Dn ?? "(none)"}");
            Console.WriteLine($"  AppLocker publisher: {AppLockerPublisher}");
            var o = Signer.Get("O") ?? Signer.Get("CN");
            Console.WriteLine($"  Rule examples      : {{ \"action\": \"block\", \"type\": \"signer\", \"value\": \"O={o}\" }}");
            if (Issuer?.Get("CN") is string icn)
                Console.WriteLine($"                       {{ \"action\": \"block\", \"type\": \"issuer\", \"value\": \"CN={icn}\" }}");
        }
        else
        {
            Console.WriteLine($"  Signature          : {SignatureStatus}{(SignatureKind is null ? "" : " (" + SignatureKind + ")")}");
            if (UnverifiedSigner != null)
                Console.WriteLine($"  Claimed signer     : {UnverifiedSigner}");
            if (SignatureStatus != "NotSigned")
                Console.WriteLine("  => Not trusted by Windows. Signer and issuer rules ignore this file.");
        }
    }
}

internal static class Authenticode
{
    /// <summary>Chain: leaf, issuers, root. Trustworthy only when Status is "Valid".</summary>
    public sealed record Result(string Status, string? Kind, IReadOnlyList<X509Certificate2> Chain);

    static readonly IReadOnlyList<X509Certificate2> NoChain = Array.Empty<X509Certificate2>();

    public static Result Verify(string path)
    {
        try
        {
            // 1. Embedded signature.
            var embedded = VerifyEmbedded(path);
            if (embedded.Status == "Valid") return embedded;

            // 2. Catalog signature (most inbox Windows binaries). The Authenticode digest is only a lookup key in the
            //    system's signed catalogs. SHA256 catalogs first, then SHA1.
            foreach (var alg in new[] { "SHA256", "SHA1" })
            {
                var h = CalcSipHash(path, alg);
                if (h == null) continue;
                var cat = VerifyCatalog(path, h, alg);
                if (cat != null) return cat;
            }
            return embedded;
        }
        catch (Exception ex)
        {
            return new Result("Error: " + ex.Message, null, NoChain);
        }
    }

    static byte[]? CalcSipHash(string path, string alg)
    {
        if (!Native.CryptCATAdminAcquireContext2(out var hAdmin, IntPtr.Zero, alg, IntPtr.Zero, 0)) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            uint cb = 0;
            Native.CryptCATAdminCalcHashFromFileHandle2(hAdmin, fs.SafeFileHandle, ref cb, null, 0);
            if (cb == 0) return null;
            var buf = new byte[cb];
            return Native.CryptCATAdminCalcHashFromFileHandle2(hAdmin, fs.SafeFileHandle, ref cb, buf, 0) ? buf : null;
        }
        finally { Native.CryptCATAdminReleaseContext(hAdmin, 0); }
    }

    static Result VerifyEmbedded(string path)
    {
        var pPath = Marshal.StringToHGlobalUni(path);
        var fileInfo = new Native.WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<Native.WINTRUST_FILE_INFO>(), pcwszFilePath = pPath };
        var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<Native.WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, pFile, false);
            return DoVerify(Native.WTD_CHOICE_FILE, pFile, "Embedded");
        }
        finally
        {
            Marshal.FreeHGlobal(pFile);
            Marshal.FreeHGlobal(pPath);
        }
    }

    static Result? VerifyCatalog(string path, byte[] hash, string alg)
    {
        if (!Native.CryptCATAdminAcquireContext2(out var hAdmin, IntPtr.Zero, alg, IntPtr.Zero, 0)) return null;
        IntPtr hCatInfo = IntPtr.Zero;
        try
        {
            hCatInfo = Native.CryptCATAdminEnumCatalogFromHash(hAdmin, hash, (uint)hash.Length, 0, IntPtr.Zero);
            if (hCatInfo == IntPtr.Zero) return null;
            var ci = new Native.CATALOG_INFO { cbStruct = (uint)Marshal.SizeOf<Native.CATALOG_INFO>() };
            if (!Native.CryptCATCatalogInfoFromContext(hCatInfo, ref ci, 0)) return null;

            var tag = Convert.ToHexString(hash);
            var pCat = Marshal.StringToHGlobalUni(ci.wszCatalogFile);
            var pTag = Marshal.StringToHGlobalUni(tag);
            var pMember = Marshal.StringToHGlobalUni(path);
            var pHash = Marshal.AllocHGlobal(hash.Length);
            Marshal.Copy(hash, 0, pHash, hash.Length);
            var catInfo = new Native.WINTRUST_CATALOG_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<Native.WINTRUST_CATALOG_INFO>(),
                pcwszCatalogFilePath = pCat,
                pcwszMemberTag = pTag,
                pcwszMemberFilePath = pMember,
                pbCalculatedFileHash = pHash,
                cbCalculatedFileHash = (uint)hash.Length,
                hCatAdmin = hAdmin,
            };
            var pUnion = Marshal.AllocHGlobal(Marshal.SizeOf<Native.WINTRUST_CATALOG_INFO>());
            try
            {
                Marshal.StructureToPtr(catInfo, pUnion, false);
                var r = DoVerify(Native.WTD_CHOICE_CATALOG, pUnion, "Catalog");
                return r.Status == "Valid" ? r : null;
            }
            finally
            {
                Marshal.FreeHGlobal(pUnion);
                Marshal.FreeHGlobal(pHash);
                Marshal.FreeHGlobal(pMember);
                Marshal.FreeHGlobal(pTag);
                Marshal.FreeHGlobal(pCat);
            }
        }
        finally
        {
            if (hCatInfo != IntPtr.Zero) Native.CryptCATAdminReleaseCatalogContext(hAdmin, hCatInfo, 0);
            Native.CryptCATAdminReleaseContext(hAdmin, 0);
        }
    }

    /// <summary>
    /// WinVerifyTrust with the Authenticode policy: the file (or catalog) matches its signature, the certificate is valid for
    /// code signing, and the chain ends in a root this machine trusts. A self-signed certificate fails with UntrustedRoot.
    /// </summary>
    static Result DoVerify(uint unionChoice, IntPtr pUnion, string kind)
    {
        var action = Native.WINTRUST_ACTION_GENERIC_VERIFY_V2;
        var data = new Native.WINTRUST_DATA
        {
            cbStruct = (uint)Marshal.SizeOf<Native.WINTRUST_DATA>(),
            dwUIChoice = Native.WTD_UI_NONE,
            fdwRevocationChecks = Native.WTD_REVOKE_NONE,
            dwUnionChoice = unionChoice,
            pUnion = pUnion,
            dwStateAction = Native.WTD_STATEACTION_VERIFY,
            // No revocation network calls on every process launch.
            dwProvFlags = Native.WTD_REVOCATION_CHECK_NONE | Native.WTD_CACHE_ONLY_URL_RETRIEVAL,
        };
        int hr = Native.WinVerifyTrust(IntPtr.Zero, ref action, ref data);
        try
        {
            var chain = new List<X509Certificate2>();
            if (data.hWVTStateData != IntPtr.Zero)
            {
                var prov = Native.WTHelperProvDataFromStateData(data.hWVTStateData);
                var sgnr = prov == IntPtr.Zero ? IntPtr.Zero : Native.WTHelperGetProvSignerFromChain(prov, 0, false, 0);
                if (sgnr != IntPtr.Zero)
                {
                    // CRYPT_PROVIDER_SGNR { DWORD cbStruct; FILETIME sftVerifyAsOf; DWORD csCertChain; ... }
                    int count = Marshal.ReadInt32(sgnr, 12);
                    for (uint i = 0; i < count && i < 16; i++)
                    {
                        var provCert = Native.WTHelperGetProvCertFromChain(sgnr, i);
                        if (provCert == IntPtr.Zero) break;
                        // CRYPT_PROVIDER_CERT { DWORD cbStruct; PCCERT_CONTEXT pCert; ... }
                        var pCert = Marshal.ReadIntPtr(provCert, IntPtr.Size);
                        if (pCert == IntPtr.Zero) break;
                        chain.Add(new X509Certificate2(pCert));
                    }
                }
            }
            string status = hr switch
            {
                0 => "Valid",
                unchecked((int)0x800B0100) => "NotSigned",           // TRUST_E_NOSIGNATURE
                unchecked((int)0x800B0101) => "Expired",             // CERT_E_EXPIRED
                unchecked((int)0x800B0109) => "UntrustedRoot",       // CERT_E_UNTRUSTEDROOT
                unchecked((int)0x80096010) => "HashMismatch",        // TRUST_E_BAD_DIGEST (file modified after signing)
                unchecked((int)0x800B0111) => "ExplicitDistrust",    // TRUST_E_EXPLICIT_DISTRUST
                unchecked((int)0x800B0004) => "SubjectNotTrusted",   // TRUST_E_SUBJECT_NOT_TRUSTED
                unchecked((int)0x800B010A) => "IncompleteChain",     // CERT_E_CHAINING
                unchecked((int)0x800B0110) => "WrongUsage",          // CERT_E_WRONG_USAGE (not a code-signing cert)
                _ => $"Invalid (0x{hr:X8})",
            };
            return new Result(status, status == "NotSigned" ? null : kind, chain);
        }
        finally
        {
            data.dwStateAction = Native.WTD_STATEACTION_CLOSE;
            Native.WinVerifyTrust(IntPtr.Zero, ref action, ref data);
        }
    }
}

/// <summary>Reads the facts rules match on from a running process.</summary>
public static class ProcessInspector
{
    public static ProgramFacts Get(int pid)
    {
        using var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return new ProgramFacts { Pid = pid };

        string? path = null;
        var sb = new StringBuilder(1024);
        uint size = (uint)sb.Capacity;
        if (Native.QueryFullProcessImageNameW(h, 0, sb, ref size)) path = sb.ToString();

        string? pfn = null;
        uint len = 0;
        int rc = Native.GetPackageFamilyName(h, ref len, null);
        if (rc != Native.APPMODEL_ERROR_NO_PACKAGE && len > 0)
        {
            var pb = new StringBuilder((int)len);
            if (Native.GetPackageFamilyName(h, ref len, pb) == 0) pfn = pb.ToString();
        }
        // At the start event the package identity can be unreadable. Store apps live in the PC's Store folder, which only
        // the system can write to, so derive it from the path.
        bool pfnFromPath = false;
        if (pfn is null && path != null && PackageFamilyFromPath(path) is string derived)
        {
            pfn = derived;
            pfnFromPath = true;
        }

        string? sid = null, user = null;
        if (Native.OpenProcessToken(h, Native.TOKEN_QUERY, out var tok))
        {
            using (tok)
            {
                try
                {
                    using var wi = new System.Security.Principal.WindowsIdentity(tok.DangerousGetHandle());
                    sid = wi.User?.Value;
                    user = wi.Name;
                }
                catch { }
            }
        }
        Native.ProcessIdToSessionId(pid, out var session);

        // When the token cannot be read: the user signed in to its session.
        if (sid is null && session != 0)
        {
            user = Native.SessionUser(session) ?? user;
            sid = Native.SessionUserSid(session);
        }
        return new ProgramFacts { Pid = pid, ImagePath = path, PackageFamilyName = pfn, PackageFromPath = pfnFromPath, UserSid = sid, UserName = user, SessionId = session };
    }

    /// <summary>For a packaged app's process, to start it again. Null otherwise.</summary>
    public static string? AppUserModelId(int pid)
    {
        using var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return null;
        uint len = 0;
        if (Native.GetApplicationUserModelId(h, ref len, null) == Native.APPMODEL_ERROR_NO_APPLICATION || len == 0) return null;
        var sb = new StringBuilder((int)len);
        return Native.GetApplicationUserModelId(h, ref len, sb) == 0 ? sb.ToString() : null;
    }

    /// <summary>As if the current user launched it ("check").</summary>
    public static ProgramFacts ForFile(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var pfn = PackageFamilyFromPath(full);
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new ProgramFacts
        {
            Pid = 0,
            ImagePath = full,
            PackageFamilyName = pfn,
            PackageFromPath = pfn != null,
            UserSid = me.User?.Value,
            UserName = me.Name,
            SessionId = (uint)Process.GetCurrentProcess().SessionId,
        };
    }

    /// <summary>
    /// WindowsApps in Program Files on the Windows drive. Store apps on another drive are known by the running process's
    /// identity, or as new programs.
    /// </summary>
    public static readonly string StoreFolder =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");

    /// <summary>
    /// "C:\Program Files\WindowsApps\Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe\CalculatorApp.exe" ->
    /// "Microsoft.WindowsCalculator_8wekyb3d8bbwe". Only for a file in <see cref="StoreFolder"/>.
    /// </summary>
    public static string? PackageFamilyFromPath(string path)
    {
        var fullName = WinPath.PackageFullNameFromPath(path, StoreFolder);
        if (fullName is null) return null;
        uint len = 0;
        Native.PackageFamilyNameFromFullName(fullName, ref len, null);
        if (len == 0) return null;
        var sb = new StringBuilder((int)len);
        return Native.PackageFamilyNameFromFullName(fullName, ref len, sb) == 0 ? sb.ToString() : null;
    }
}
