$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$manifest = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'mod.json')) | ConvertFrom-Json
$out = Join-Path $root 'artifacts\nz-bench'
# Отдельный каталог нужен, чтобы ссылка на минимальную версию не меняла сборки хоста.
$props = Join-Path $PSScriptRoot 'Pack.props'
dotnet build (Join-Path $PSScriptRoot 'NetZapret.BenchMod.csproj') --configuration Release -warnaserror -m:1 --disable-build-servers --artifacts-path $out "-p:Version=$($manifest.minAppVersion)" "-p:DirectoryBuildPropsPath=$props"
if ($LASTEXITCODE) { throw 'Build failed' }
$dir = Join-Path $out 'bin\NetZapret.BenchMod\release'
$dll = Join-Path $dir $manifest.entry
if ([Reflection.AssemblyName]::GetAssemblyName($dll).Version.ToString(3) -ne $manifest.version) {
    throw 'Version mismatch'
}
$mods = [IO.Directory]::CreateDirectory((Join-Path $root 'mods'))
$file = Join-Path $mods.FullName "$($manifest.id)-$($manifest.version).nzmod"
$temp = Join-Path $out "$([guid]::NewGuid().ToString('N')).tmp"
$zip = [IO.Compression.ZipFile]::Open($temp, 'Create')
try {
    foreach ($name in @('mod.json', $manifest.entry)) {
        $entry = $zip.CreateEntry($name)
        $entry.LastWriteTime = [DateTimeOffset]::new(2027, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
        $stream = $entry.Open()
        try {
            $bytes = [IO.File]::ReadAllBytes((Join-Path $dir $name))
            $stream.Write($bytes, 0, $bytes.Length)
        } finally { $stream.Dispose() }
    }
} finally { $zip.Dispose() }
Move-Item -LiteralPath $temp -Destination $file -Force
Get-FileHash -LiteralPath $file -Algorithm SHA256
