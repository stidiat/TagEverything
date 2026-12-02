param([Parameter(Mandatory)][string]$InstallerPath)
$ErrorActionPreference = 'Stop'

# Check the Windows Authenticode trust chain and publisher before executing
# the installer downloaded through Microsoft's HTTPS redirect.
$signature = Get-AuthenticodeSignature -LiteralPath $InstallerPath
$publisher = @()
if ($signature.SignerCertificate) {
    # Current .NET installers use CN=.NET; identify Microsoft by the
    # certificate's organization rather than assuming a particular CN.
    $publisher = $signature.SignerCertificate.SubjectName.Decode(
        [Security.Cryptography.X509Certificates.X500DistinguishedNameFlags]::UseNewLines) -split '\r?\n'
}
if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate -or
    $publisher -notcontains 'O=Microsoft Corporation') {
    throw 'The .NET installer must have a valid Microsoft Corporation Authenticode signature.'
}
