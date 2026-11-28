param([string]$Feed = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/phase9-feed'))

$ErrorActionPreference = 'Stop'
$approved = @{
    'LopitanCore.Abstractions.0.5.0-alpha.1.nupkg' = 'F2074581EC9C18E4FE957FBD32AFCF078A308B0C785EB295EC2F7BBB4672B27D'
    'LopitanCore.Engine.0.5.0-alpha.1.nupkg' = 'FBFEA70F329E6CF0384F2115DCCF15B1DCB9023BF508E9A4046C5C9F5E1948F4'
    'LopitanCore.Ipc.0.5.0-alpha.1.nupkg' = '65778D3BAC6ED85ADCAD159028D64215C2A10042241A870736868CEE5E13E914'
    'NativeShellKit.Core.1.1.3.nupkg' = '9D0FE28940F9B55A24FE2A3C6A4D6053775A12623824D5E4AC63E912E398B6E4'
    'NativeShellKit.UI.1.1.3.nupkg' = '1CC4CCC129F31C2DD54DB103C54F95DD81B5E0C5A656B30E343F19AC0FC13CCF'
}
$files = @(Get-ChildItem -LiteralPath $Feed -Filter '*.nupkg' -File)
if ($files.Count -ne $approved.Count) { throw 'Unexpected SDK feed package count.' }
foreach ($file in $files) {
    $actual = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    if ($actual -ne $approved[$file.Name]) { throw "SDK feed verification failed for $($file.Name)." }
    "$actual  $($file.Name)"
}
