[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $OutputDirectory,
    [string] $ExpectedTag
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$source = Join-Path $root 'src\PomodoroNotify.cs'
$readme = Join-Path $root 'README.md'
$fx = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$meta = Join-Path $env:WINDIR 'System32\WinMetadata'
$runtimeFacade = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\System.Runtime\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Runtime.dll'
$winrtInteropFacade = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\System.Runtime.InteropServices.WindowsRuntime\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Runtime.InteropServices.WindowsRuntime.dll'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'Visual Studio C# compiler locator not found.' }
$vs = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
if ($LASTEXITCODE -ne 0 -or -not $vs) { throw 'Visual Studio MSBuild not found.' }
$csc = Join-Path $vs 'MSBuild\Current\Bin\Roslyn\csc.exe'
if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) { throw 'Roslyn compiler not found.' }

$framework = @('mscorlib.dll','System.dll','System.Core.dll','System.Windows.Forms.dll','System.Drawing.dll','System.Runtime.WindowsRuntime.dll')
$references = @($framework | ForEach-Object { Join-Path $fx $_ }) + @(
    (Join-Path $meta 'Windows.UI.winmd'), (Join-Path $meta 'Windows.Data.winmd'),
    (Join-Path $meta 'Windows.Foundation.winmd'), $runtimeFacade, $winrtInteropFacade
)
foreach ($inputFile in @($source,$readme) + $references) {
    if (-not (Test-Path -LiteralPath $inputFile -PathType Leaf)) { throw "Missing build input: $inputFile" }
}
$work = Join-Path ([IO.Path]::GetTempPath()) ('PomodoroPackage-' + [Guid]::NewGuid().ToString('N'))
$firstRoot = Join-Path $work 'first'
$secondRoot = Join-Path $work 'second'
$null = [IO.Directory]::CreateDirectory($firstRoot)
$null = [IO.Directory]::CreateDirectory($secondRoot)
$out = [IO.Path]::GetFullPath($OutputDirectory)
$null = [IO.Directory]::CreateDirectory($out)

function Build-Pomodoro([string] $Directory) {
    $exe = Join-Path $Directory 'PomodoroNotify.exe'
    $arguments = @('/nologo','/noconfig','/nostdlib+','/target:winexe','/platform:x64',
        '/optimize+','/deterministic+','/debug-','/utf8output','/codepage:65001',
        "/pathmap:$root=/_/repo,$work=/_/scratch", "/out:$exe")
    $arguments += @($references | ForEach-Object { "/r:$_" })
    $arguments += $source
    & $csc @arguments | Out-Host
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Windows x64 compilation failed.' }
    $test = Start-Process -FilePath $exe -ArgumentList '--self-test' -WindowStyle Hidden -PassThru
    try {
        if (-not $test.WaitForExit(30000)) {
            $test.Kill()
            throw 'Embedded self-test timed out.'
        }
        if ($test.ExitCode -ne 0) { throw "Embedded self-test failed ($($test.ExitCode))." }
    } finally { $test.Dispose() }
    return $exe
}

function Write-Package([string] $File, [string] $Exe) {
    $stream = [IO.File]::Open($File,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try {
        $zip = [IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create,$true)
        try {
            foreach ($fileName in @('PomodoroNotify.exe','README.md')) {
                $path = if ($fileName -eq 'PomodoroNotify.exe') { $Exe } else { $readme }
                $entry = $zip.CreateEntry($fileName,[IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
                $entry.ExternalAttributes = 0
                $sourceStream = [IO.File]::OpenRead($path)
                try {
                    $entryStream = $entry.Open()
                    try { $sourceStream.CopyTo($entryStream) } finally { $entryStream.Dispose() }
                } finally { $sourceStream.Dispose() }
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
}

function Get-Sha256([string] $Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

$first = Build-Pomodoro $firstRoot
$second = Build-Pomodoro $secondRoot
if ((Get-Sha256 $first) -cne (Get-Sha256 $second)) { throw 'Deterministic compiler produced different executable bytes.' }
$fileVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($first).FileVersion
if ($fileVersion -cnotmatch '^\d+\.\d+\.\d+\.0$') { throw "Unexpected Windows file version: $fileVersion" }
$tag = 'v' + $fileVersion.Substring(0,$fileVersion.Length-2)
$assemblyVersion = [Reflection.AssemblyName]::GetAssemblyName($first).Version.ToString()
if ($assemblyVersion -cne $fileVersion) { throw 'Assembly version and file version differ.' }
if ($ExpectedTag -and $ExpectedTag -cne $tag) { throw "Tag $ExpectedTag does not match version $tag." }
$notes = Join-Path $root "release\notes\$tag.md"
if (-not (Test-Path -LiteralPath $notes -PathType Leaf) -or (Get-Item -LiteralPath $notes).Length -eq 0) {
    throw "Release notes are missing for $tag."
}

$zipName = 'PomodoroNotify-' + $tag.Substring(1) + '-Windows-x64.zip'
$zipPath = Join-Path $out $zipName
$alternate = Join-Path $work $zipName
$checksum = $zipPath + '.sha256'
$notesResult = Join-Path $out 'release-notes.md'
foreach ($target in @($zipPath,$checksum,$notesResult)) {
    if (Test-Path -LiteralPath $target) { throw "Won't overwrite an existing output: $target" }
}
Write-Package $zipPath $first
Write-Package $alternate $second
$hash = Get-Sha256 $zipPath
if ($hash -cne (Get-Sha256 $alternate)) { throw 'Repeated packaging produced different ZIP bytes.' }
[IO.File]::WriteAllText($checksum,"$hash  $zipName`n",[Text.Encoding]::ASCII)
[IO.File]::Copy($notes,$notesResult)
Write-Host "Embedded self-test passed on both builds, assembly and file version $fileVersion."
Write-Host "Reproducible build and ZIP verified: $hash  $zipName"
