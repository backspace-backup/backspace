# Builds the Microsoft Store package of Backspace (U354): an MSIX holding
# Backspace.exe with .NET inside (owner, 11 December 2026: "bundle .NET from
# the start (for this distribution channel only)"), and restic and rclone
# beside it, so the Store installs and updates everything. The .exe download
# is unchanged: it never bundles .NET.
#
#   scripts/package-store.ps1 -Version 1.8.0 -Out packages
#       [-IdentityName <Package/Identity/Name>] [-Publisher <CN=...>]
#       [-PublisherDisplayName <name>]
#
# The three identity values come from Partner Center (the app's Product
# identity page). The defaults make a test package, which Windows installs
# only once it is signed with a certificate for CN=Backspace Test; the Store
# signs the packages it is given.
param(
  [Parameter(Mandatory = $true)][string]$Version,
  [Parameter(Mandatory = $true)][string]$Out,
  [string]$IdentityName = 'Backspace.Test',
  [string]$Publisher = 'CN=Backspace Test',
  [string]$PublisherDisplayName = 'Backspace'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$Version = $Version.TrimStart('v')
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must be three numbers, such as 1.8.0 (got $Version)." }
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("backspace-store-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$layout = Join-Path $work 'layout'

dotnet publish (Join-Path $root 'src/Backspace') -c Release -f net10.0-windows -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
  -p:StoreEdition=true -p:Version=$Version -o $layout
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }
Get-ChildItem $layout -Filter *.pdb | Remove-Item
$files = (Get-ChildItem $layout -File | ForEach-Object Name | Sort-Object) -join ','
if ($files -ne 'Backspace.exe,rclone.exe,restic.exe') { throw "The package must hold Backspace.exe, restic.exe and rclone.exe only; found $files." }

# The tiles and the Store logo, from the brand icon.
Add-Type -AssemblyName System.Drawing
$images = Join-Path $layout 'Images'
New-Item -ItemType Directory -Force $images | Out-Null
$master = [System.Drawing.Image]::FromFile((Join-Path $root 'assets/brand/backspace-1024.png'))
try {
  foreach ($logo in @(@('Square44x44Logo', 44), @('Square44x44Logo.targetsize-44_altform-unplated', 44), @('Square150x150Logo', 150), @('StoreLogo', 50))) {
    $size = $logo[1]
    $bitmap = New-Object System.Drawing.Bitmap $size, $size
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $graphics.DrawImage($master, 0, 0, $size, $size)
    $graphics.Dispose()
    $bitmap.Save((Join-Path $images ($logo[0] + '.png')), [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()
  }
} finally { $master.Dispose() }

function Escape-Xml([string]$text) { [Security.SecurityElement]::Escape($text) }
$manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
         xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
         xmlns:uap3="http://schemas.microsoft.com/appx/manifest/uap/windows10/3"
         xmlns:desktop="http://schemas.microsoft.com/appx/manifest/desktop/windows10"
         xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
         IgnorableNamespaces="uap uap3 desktop rescap">
  <Identity Name="$(Escape-Xml $IdentityName)" Publisher="$(Escape-Xml $Publisher)" Version="$Version.0" ProcessorArchitecture="x64" />
  <Properties>
    <DisplayName>Backspace Backup</DisplayName>
    <PublisherDisplayName>$(Escape-Xml $PublisherDisplayName)</PublisherDisplayName>
    <Logo>Images\StoreLogo.png</Logo>
  </Properties>
  <Dependencies>
    <TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.17763.0" MaxVersionTested="10.0.26100.0" />
  </Dependencies>
  <Resources>
    <Resource Language="en-us" />
  </Resources>
  <Applications>
    <Application Id="Backspace" Executable="Backspace.exe" EntryPoint="Windows.FullTrustApplication">
      <uap:VisualElements DisplayName="Backspace" Description="Encrypted backups of your files, made simple."
                          BackgroundColor="transparent" Square150x150Logo="Images\Square150x150Logo.png" Square44x44Logo="Images\Square44x44Logo.png" />
      <Extensions>
        <!-- backspace in a terminal runs this copy, for its commands for scripts. -->
        <uap3:Extension Category="windows.appExecutionAlias" Executable="Backspace.exe" EntryPoint="Windows.FullTrustApplication">
          <uap3:AppExecutionAlias>
            <desktop:ExecutionAlias Alias="backspace.exe" />
          </uap3:AppExecutionAlias>
        </uap3:Extension>
      </Extensions>
    </Application>
  </Applications>
  <Capabilities>
    <Capability Name="internetClient" />
    <rescap:Capability Name="runFullTrust" />
  </Capabilities>
</Package>
"@
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest, [Text.UTF8Encoding]::new($false))

$sdk = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\makeappx.exe" -ErrorAction SilentlyContinue | Sort-Object FullName | Select-Object -Last 1
if (-not $sdk) { throw 'makeappx.exe was not found: install the Windows SDK.' }
$package = Join-Path $Out "Backspace-Store-$Version-x64.msix"
& $sdk.FullName pack /d $layout /p $package /o /h SHA256
if ($LASTEXITCODE -ne 0) { throw "makeappx failed ($LASTEXITCODE)." }
Remove-Item -Recurse -Force $work
Write-Output $package
