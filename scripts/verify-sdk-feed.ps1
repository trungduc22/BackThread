param([string]$Feed = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/phase7-feed'))

$ErrorActionPreference = 'Stop'
$approved = @{
    'LopitanCore.Abstractions.0.4.0-alpha.1.nupkg' = '6CE439022CD6BB681CF6E96ED2AFB19F94CD8507FC4F4413D9371DAD8B0C1D3D'
    'LopitanCore.Engine.0.4.0-alpha.1.nupkg'      = '5244C43BBC8284C0EE2199404AAA028EA8C3A2F6C69821DBBAB1423219DB42B1'
    'LopitanCore.Ipc.0.4.0-alpha.1.nupkg'         = '77D7E9CC5A51192ADC698671C6F5F52451BC4546F8DD7954E9716F8769177A86'
    'NativeShellKit.Core.1.1.2.nupkg'    = '94720A87452B783F204D7DE8E6FAF10C87BB8175AB92A2BADF230A117A410E0D'
    'NativeShellKit.UI.1.1.2.nupkg'      = '3DCA024814D222B6B7F09E5309D5CC572284E3D95DF4457F2A589A962DBC0ECD'
}
$files = @(Get-ChildItem -LiteralPath $Feed -Filter '*.nupkg' -File)
if ($files.Count -ne $approved.Count) { throw 'Unexpected SDK feed package count.' }
foreach ($file in $files) {
    $actual = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    if ($actual -ne $approved[$file.Name]) { throw "SDK feed verification failed for $($file.Name)." }
    "$actual  $($file.Name)"
}
