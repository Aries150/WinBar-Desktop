#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$Wix = 'wix',
    [ValidatePattern('^10\.0\.\d+$')][string]$RuntimeVersion = '10.0.16'
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows x64 is required.' }
$root = Split-Path $PSScriptRoot -Parent
$version = ([xml](Get-Content "$root\WinBar.csproj" -Raw)).Project.PropertyGroup.Version
$out = Join-Path $root 'bin\packages'
$stage = Join-Path $root ('bin\release-' + [guid]::NewGuid().ToString('N'))
$payload = Join-Path $stage 'app'
$msi = Join-Path $out "WinBar-$version-win-x64.msi"
New-Item -ItemType Directory -Force -Path $out, $payload | Out-Null
$Wix = (Get-Command $Wix -CommandType Application).Source
Push-Location $root
try {
    dotnet publish .\WinBar.csproj -r win-x64 -c Release --self-contained true -o $payload `
        "-p:WinBarRuntimeVersion=$RuntimeVersion" -p:ContinuousIntegrationBuild=true -p:PublishSingleFile=false
    if ($LASTEXITCODE) { throw 'Publish failed.' }
    $frameworks = (Get-Content "$payload\WinBar.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions.includedFrameworks
    if ($frameworks.Count -ne 2 -or ($frameworks | Where-Object version -ne $RuntimeVersion)) {
        throw 'Expected a self-contained build with stable desktop and core runtimes.'
    }
    # Only package fresh publish output and explicitly named documentation/tools.
    $files = Get-ChildItem $payload -File -Recurse
    foreach ($file in $files) {
        if ($file.Extension -ne '.dll' -and $file.Name -notin @(
            'WinBar.exe','createdump.exe','WinBar.deps.json','WinBar.runtimeconfig.json')) {
            throw "Unexpected publish file: $($file.Name)"
        }
    }
    New-Item -ItemType Directory -Path "$payload\tools", "$payload\licenses" | Out-Null
    Copy-Item tools\winbar_training.py "$payload\tools"
    Copy-Item LICENSE "$payload\LICENSE.txt"
    Copy-Item licenses\WindowTabs-LICENSE.txt, licenses\Apache-2.0.txt, licenses\Dependencies.txt "$payload\licenses"
    $cache = (Get-Content obj\project.assets.json -Raw | ConvertFrom-Json -AsHashtable).packageFolders.Keys | Select-Object -First 1
    $core = "$cache\microsoft.netcore.app.runtime.win-x64\$RuntimeVersion"
    Copy-Item "$core\LICENSE.TXT" "$payload\licenses\dotnet.txt"
    Copy-Item "$core\THIRD-PARTY-NOTICES.TXT" "$payload\licenses"
    Copy-Item "$cache\microsoft.windowsdesktop.app.runtime.win-x64\$RuntimeVersion\LICENSE" "$payload\licenses\desktop.txt"
    Copy-Item "$cache\sqlitepclraw.lib.e_sqlite3\3.53.3\LICENSE.txt" "$payload\licenses\sqlite.txt"

    # A separate per-user component per directory. Never enumerate an existing installation.
    $doc = [xml]'<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs"><Fragment><ComponentGroup Id="Payload"/></Fragment></Wix>'
    function Add-WixElement($parent, $name, $attributes) {
        $node = $doc.CreateElement($name, $doc.DocumentElement.NamespaceURI)
        foreach ($item in $attributes.GetEnumerator()) { $node.SetAttribute($item.Key, $item.Value) }
        [void]$parent.AppendChild($node)
        return $node
    }
    $index = 0
    foreach ($group in Get-ChildItem $payload -File -Recurse | Sort-Object FullName | Group-Object DirectoryName) {
        $relative = [IO.Path]::GetRelativePath($payload, $group.Name)
        $dir = 'AppDir'
        if ($relative -ne '.') {
            if ($relative -notmatch '^[a-zA-Z0-9-]+$') { throw "Unexpected directory: $relative" }
            $dir = 'Folder_' + $relative.Replace('-','_')
            $ref = Add-WixElement $doc.Wix.Fragment DirectoryRef @{Id='AppDir'}
            [void](Add-WixElement $ref Directory @{Id=$dir;Name=$relative})
        }
        $key = [Text.Encoding]::UTF8.GetBytes("WinBarDesktop.Installer.$dir")
        $hashProvider = [Security.Cryptography.SHA256]::Create()
        try { $guid = [guid]::new([byte[]]($hashProvider.ComputeHash($key)[0..15])) }
        finally { $hashProvider.Dispose() }
        $component = Add-WixElement $doc.Wix.Fragment.ComponentGroup Component @{Id="Files_$dir"; Directory=$dir; Guid=$guid.ToString()}
        [void](Add-WixElement $component RegistryValue @{Root='HKCU'; Key='Software\WinBarDesktop\Installer'; Name=$dir; Type='string'; Value=$version; KeyPath='yes'})
        [void](Add-WixElement $component RemoveFolder @{Id="Remove_$dir"; On='uninstall'})
        foreach ($file in $group.Group) {
            $id = if ($file.Name -eq 'WinBar.exe') { 'WinBarExe' } else { 'File' + (++$index) }
            [void](Add-WixElement $component File @{Id=$id; Source=$file.FullName})
        }
    }
    $doc.Save("$stage\Files.wxs")
    & $Wix build -arch x64 -d "Version=$version" -pdbtype none -o $msi installer\WinBar.wxs "$stage\Files.wxs"
    if ($LASTEXITCODE) { throw 'WiX build failed.' }
    $hash = (Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $(Split-Path $msi -Leaf)" | Set-Content -LiteralPath "$msi.sha256" -Encoding ascii
    Write-Host "$msi ($hash)"
} finally {
    Pop-Location
}
