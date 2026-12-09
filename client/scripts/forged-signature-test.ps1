# forged-signature-test.ps1 - NEGATIVE TEST for KidsCtrl signer/issuer rules.
#
# Makes a copy of an exe and signs it with a certificate chain that only CLAIMS to be Microsoft's
# (a self-made "Microsoft Windows Production PCA 2011" authority and a "Microsoft Windows" signing certificate).
# KidsCtrl must treat the copy as untrusted: "inspect" shows it is not trusted, and "check" matches no
# signer or issuer rule. Everything is created in memory. Nothing is added to any certificate store,
# and the signed copy is useless outside this test because Windows does not trust it.
#
# Usage (normal PowerShell, in the folder with kidsctrl-agent.exe):
#   powershell -ExecutionPolicy Bypass -File .\forged-signature-test.ps1
#   .\kidsctrl-agent.exe inspect .\forged-signed.exe
#   .\kidsctrl-agent.exe check .\forged-signed.exe C:\Windows\System32\calc.exe -f rules.json
#   del .\forged-signed.exe
param([string]$Source = (Join-Path $PSScriptRoot "kidsctrl-agent.exe"), [string]$Target = (Join-Path $PSScriptRoot "forged-signed.exe"))
$ErrorActionPreference = 'Stop'
$X = 'System.Security.Cryptography.X509Certificates'
$now = [DateTimeOffset]::Now
$sha256 = [System.Security.Cryptography.HashAlgorithmName]::SHA256
$pkcs1 = [System.Security.Cryptography.RSASignaturePadding]::Pkcs1

$caKey = New-Object System.Security.Cryptography.RSACng 2048
$caReq = New-Object "$X.CertificateRequest" 'CN=Microsoft Windows Production PCA 2011, O=Microsoft Corporation, L=Redmond, S=Washington, C=US', $caKey, $sha256, $pkcs1
$caReq.CertificateExtensions.Add((New-Object "$X.X509BasicConstraintsExtension" $true, $false, 0, $true))
$caReq.CertificateExtensions.Add((New-Object "$X.X509KeyUsageExtension" ([System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyCertSign), $true))
$ca = $caReq.CreateSelfSigned($now.AddDays(-1), $now.AddYears(1))

$leafKey = New-Object System.Security.Cryptography.RSACng 2048
$leafReq = New-Object "$X.CertificateRequest" 'CN=Microsoft Windows, O=Microsoft Corporation, L=Redmond, S=Washington, C=US', $leafKey, $sha256, $pkcs1
$eku = New-Object System.Security.Cryptography.OidCollection
[void]$eku.Add((New-Object System.Security.Cryptography.Oid '1.3.6.1.5.5.7.3.3'))   # code signing
$leafReq.CertificateExtensions.Add((New-Object "$X.X509EnhancedKeyUsageExtension" $eku, $false))
$leafReq.CertificateExtensions.Add((New-Object "$X.X509KeyUsageExtension" ([System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature), $true))
$leafPub = $leafReq.Create($ca, $now.AddDays(-1), $now.AddMonths(6), [byte[]](1..8))
$leaf = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::CopyWithPrivateKey($leafPub, $leafKey)

# Round-trip through PFX so the signing API can reach the private key (temporary key, not persisted).
[byte[]]$pfx = $leaf.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Pfx, 'x')
$signer = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($pfx, 'x', [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::Exportable)

Copy-Item -LiteralPath $Source -Destination $Target -Force
$r = Set-AuthenticodeSignature -LiteralPath $Target -Certificate $signer -HashAlgorithm SHA256 -IncludeChain All
"Signed with fake chain. PowerShell's own verdict: $($r.Status) - $($r.StatusMessage)"
$signer.Reset(); $leaf.Reset(); $ca.Reset()
"Created $Target. Now run: .\kidsctrl-agent.exe inspect `"$Target`""
