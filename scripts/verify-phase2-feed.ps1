param([string]$Feed = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/phase2-feed'))

$ErrorActionPreference = 'Stop'
$approved = @{
    'LopitanCore.Abstractions.0.3.0-alpha.1.nupkg' = 'A1695E8DAEEED4BE1DF85C2CAF6DE8E985989F19F586649CB402171CE5CE2548'
    'LopitanCore.Engine.0.3.0-alpha.1.nupkg'      = '59D06788641341E3EB96150DA8DA6E9D0319DADD9DA5EE6E42A8ACF21E5056A3'
    'LopitanCore.Ipc.0.3.0-alpha.1.nupkg'         = '8426832B5D661C52B7B592A4065080CEB0CB173F0FDCA5BED6B5DBEFA191D296'
    'NativeShellKit.Core.1.1.0.nupkg'    = 'F52C627D93D98D14454682652F58074D67A62A0243533E5C813C892FC5DB7381'
    'NativeShellKit.UI.1.1.0.nupkg'      = '7924D68E92636DC0013AD9A25A4BB75E6D02CC97E4BA3623310FCD07368962A1'
}
$files = @(Get-ChildItem -LiteralPath $Feed -Filter '*.nupkg' -File)
if ($files.Count -ne $approved.Count) { throw 'Unexpected SDK feed package count.' }
foreach ($file in $files) {
    $actual = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    if ($actual -ne $approved[$file.Name]) { throw "SDK feed verification failed for $($file.Name)." }
    "$actual  $($file.Name)"
}
