[CmdletBinding()]
param([Parameter(Mandatory)][string]$CoreInclude,[Parameter(Mandatory)][string]$Output,
      [Parameter(Mandatory)][string]$VcVars)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$commit = git -C $repo rev-parse HEAD
if ($LASTEXITCODE -or $commit -cnotmatch '^[0-9a-f]{40}$' -or (git -C $repo status --porcelain)) {
    throw 'Build the RC1 native modules from a clean commit.'
}
$out = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($Output)).FullName
$sources = [ordered]@{
    acoustic_gesture = 'native/acoustic_gesture/acoustic_gesture.c'
    sense_dsp = 'native/sense_dsp/sense_dsp.c'
    soundbubble = 'src/Native/SoundBubble/soundbubble.c'
}
$lines = [Collections.Generic.List[string]]::new()
$lines.Add('@echo off')
$lines.Add(('call "{0}"' -f $VcVars))
$lines.Add('if errorlevel 1 exit /b %errorlevel%')
foreach ($module in $sources.Keys) {
    $version = @"
1 VERSIONINFO
FILEVERSION 2,0,0,1
PRODUCTVERSION 2,0,0,1
FILETYPE 0x2L
BEGIN
  BLOCK "StringFileInfo"
  BEGIN
    BLOCK "040904B0"
    BEGIN
      VALUE "FileVersion", "2.0.0.1\0"
      VALUE "ProductVersion", "2.0.0-rc.1+$commit\0"
      VALUE "OriginalFilename", "$module.dll\0"
    END
  END
  BLOCK "VarFileInfo"
  BEGIN
    VALUE "Translation", 0x0409, 1200
  END
END
"@
    $rc = Join-Path $out "$module.rc"
    $res = Join-Path $out "$module.res"
    $version | Set-Content -LiteralPath $rc -Encoding ascii
    $lines.Add(('rc.exe /nologo /fo"{0}" "{1}"' -f $res, $rc))
    $lines.Add('if errorlevel 1 exit /b %errorlevel%')
    $source = Join-Path $repo $sources[$module]
    $object = Join-Path $out "$module.obj"
    $dll = Join-Path $out "$module.dll"
    $lib = Join-Path $out "$module.lib"
    $lines.Add(('cl.exe /nologo /std:c11 /W4 /WX /O2 /MT /LD /I"{0}" /Fo:"{1}" "{2}" "{3}" /link /Brepro /OUT:"{4}" /IMPLIB:"{5}"' -f
        $CoreInclude, $object, $source, $res, $dll, $lib))
    $lines.Add('if errorlevel 1 exit /b %errorlevel%')
}
$test = Join-Path $out 'acoustic_gesture_test.exe'
$testSource = Join-Path $repo 'native/acoustic_gesture/acoustic_gesture_test.c'
$testObj = Join-Path $out 'acoustic_gesture_test.obj'
$testLib = Join-Path $out 'acoustic_gesture.lib'
$lines.Add(('cl.exe /nologo /std:c11 /W4 /WX /O2 /MT /I"{0}" /Fo:"{1}" /Fe:"{2}" "{3}" "{4}"' -f $CoreInclude, $testObj, $test, $testSource, $testLib))
$lines.Add('if errorlevel 1 exit /b %errorlevel%')
$lines.Add('exit /b 0')
$batch = Join-Path $out 'build-native.cmd'
$lines | Set-Content -LiteralPath $batch -Encoding ascii
& $batch
if ($LASTEXITCODE) { throw "Native compiler exit $LASTEXITCODE." }
foreach ($module in $sources.Keys) {
    $file = Get-Item -LiteralPath (Join-Path $out "$module.dll")
    if ($file.VersionInfo.ProductVersion -cne "2.0.0-rc.1+$commit") {
        throw "Native ProductVersion mismatch in $module."
    }
}
& $test
if ($LASTEXITCODE) { throw "Native gesture regression exit $LASTEXITCODE." }
