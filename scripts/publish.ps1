<#
.SYNOPSIS
  Construit la version distribuable : publish\AirPlay2Win-<version>-win-x64.zip
  (AirPlay2Win.exe autonome, sans .NET à installer, + firewall.ps1 + LISEZMOI.txt).
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
#>
param([string]$Version = '0.1.1')
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$out = Join-Path $root 'publish'
$stage = Join-Path $out 'AirPlay2Win'

Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
# Les DLL natives de WPF (wpfgfx_cor3, D3DCompiler_47_cor3…) restent à côté de l'exe : extraites dans
# %TEMP%\.net, elles peuvent être supprimées par le nettoyage automatique de Windows pendant que
# l'application tourne, et la fenêtre de paramètres plante alors (DllNotFoundException).
dotnet publish (Join-Path $root 'src\AirPlay2Win.App\AirPlay2Win.App.csproj') -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:Version=$Version -o $stage
if ($LASTEXITCODE -ne 0) { throw "dotnet publish a échoué" }

Copy-Item (Join-Path $root 'docs\LISEZMOI.txt') $stage
Get-ChildItem $stage -Filter *.pdb | Remove-Item

$zip = Join-Path $out "AirPlay2Win-$Version-win-x64.zip"
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
Write-Host "Archive : $zip ($([math]::Round((Get-Item $zip).Length / 1MB, 1)) Mo)"
Get-ChildItem $stage | Select-Object Name, @{n='Mo';e={[math]::Round($_.Length / 1MB, 1)}} | Format-Table -AutoSize
