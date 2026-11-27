param([string]$Feed = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/phase5-feed'))

$ErrorActionPreference = 'Stop'
$approved = @{
    'LopitanCore.Abstractions.0.3.0-alpha.1.nupkg' = 'A1695E8DAEEED4BE1DF85C2CAF6DE8E985989F19F586649CB402171CE5CE2548'
    'LopitanCore.Engine.0.3.0-alpha.1.nupkg'      = '59D06788641341E3EB96150DA8DA6E9D0319DADD9DA5EE6E42A8ACF21E5056A3'
    'LopitanCore.Ipc.0.3.0-alpha.1.nupkg'         = '8426832B5D661C52B7B592A4065080CEB0CB173F0FDCA5BED6B5DBEFA191D296'
    'NativeShellKit.Core.1.1.1.nupkg'    = 'CBD924F19129C3E2EA6DC1413AFE8BD6D595EDBA1EFD52E33FA1D5403C00B567'
    'NativeShellKit.UI.1.1.1.nupkg'      = 'ACD4AC0CED06A65145D3E53502F7F5183F72F63AEA749338EEFA846E35C4A581'
}
$files = @(Get-ChildItem -LiteralPath $Feed -Filter '*.nupkg' -File)
if ($files.Count -ne $approved.Count) { throw 'Unexpected SDK feed package count.' }
foreach ($file in $files) {
    $actual = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    if ($actual -ne $approved[$file.Name]) { throw "SDK feed verification failed for $($file.Name)." }
    "$actual  $($file.Name)"
}
