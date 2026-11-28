param([string]$Feed = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/phase10-feed'))

$ErrorActionPreference = 'Stop'
$approved = @{
    'LopitanCore.Abstractions.0.6.0-alpha.1.nupkg' = '8674F9C102CAA46EBB48097E66FDC60AF06B394A56A5E7E08F5697C617F5FC94'
    'LopitanCore.Engine.0.6.0-alpha.1.nupkg' = '094B17348999899B95B788B5247325E45A94ED562C6AE8CF3A72BBF290FE9CD0'
    'LopitanCore.Ipc.0.6.0-alpha.1.nupkg' = '93E2D9F10EBA37C17156D76D2B9C47CCA89D713334F3D2F741CF1D62F7B7CB58'
    'NativeShellKit.Core.1.1.4.nupkg' = '3832EDC99D4D857D37033CB01E35E4BB1829FA5E48FB397CBF8D5B9BDE0979A1'
    'NativeShellKit.UI.1.1.4.nupkg' = '5CCF194B29372700143E714FF56B4E8E69C59571EBC72CB70CF20ECC1251C3EA'
}
$files = @(Get-ChildItem -LiteralPath $Feed -Filter '*.nupkg' -File)
if ($files.Count -ne $approved.Count) { throw 'Unexpected SDK feed package count.' }
foreach ($file in $files) {
    $actual = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    if ($actual -ne $approved[$file.Name]) { throw "SDK feed verification failed for $($file.Name)." }
    "$actual  $($file.Name)"
}
