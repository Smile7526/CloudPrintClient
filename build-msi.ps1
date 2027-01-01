<#/**构建可安装、可卸载的MSI安装包*/#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$OutputDir = 'dist',
    [string]$PublishDir,
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'CloudPrintClient.csproj'
$wxs = Join-Path $root 'Installer\CloudPrintClient.wxs'

[xml]$projectXml = Get-Content -LiteralPath $project -Raw -Encoding UTF8
$version = $projectXml.SelectSingleNode('/Project/PropertyGroup/Version').InnerText.Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') {
    throw "项目版本必须为三段数字，当前为：$version"
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) { $OutputDir = 'dist' }
if (-not [IO.Path]::IsPathRooted($OutputDir)) { $OutputDir = Join-Path $root $OutputDir }
if ([string]::IsNullOrWhiteSpace($PublishDir)) {
    $PublishDir = Join-Path $root "obj\msi\publish\$version-$Runtime"
} elseif (-not [IO.Path]::IsPathRooted($PublishDir)) {
    $PublishDir = Join-Path $root $PublishDir
}
$msi = Join-Path $OutputDir "CloudPrintClient-$version-$Runtime.msi"
$hashFile = "$msi.sha256"

Push-Location $root
try {
    dotnet tool restore
    if ($LASTEXITCODE -ne 0) { throw 'WiX 本地工具还原失败，请检查 .config/dotnet-tools.json 与网络。' }
    dotnet tool run wix -- extension add WixToolset.UI.wixext/5.0.2
    if ($LASTEXITCODE -ne 0) { throw 'WiX UI 扩展准备失败，请检查网络或 .wix 扩展缓存。' }

    if (-not $SkipPublish) {
        if (Test-Path -LiteralPath $PublishDir) { Remove-Item -LiteralPath $PublishDir -Recurse -Force }
        dotnet publish $project -c $Configuration -f net8.0-windows -r $Runtime --self-contained true -o $PublishDir --nologo -v:m
        if ($LASTEXITCODE -ne 0) { throw '客户端 Release 自包含发布失败。' }
    }

    foreach ($name in 'CloudPrintClient.exe', 'pdfium.dll') {
        if (-not (Test-Path -LiteralPath (Join-Path $PublishDir $name))) {
            throw "发布目录缺少必需文件：$name（$PublishDir）"
        }
    }

    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
    if (Test-Path -LiteralPath $msi) { Remove-Item -LiteralPath $msi -Force }
    if (Test-Path -LiteralPath $hashFile) { Remove-Item -LiteralPath $hashFile -Force }

    dotnet tool run wix -- build $wxs -arch x64 -culture zh-CN -ext WixToolset.UI.wixext `
        "-d" "ProductVersion=$version" `
        "-d" "PublishDir=$PublishDir" `
        "-d" "SourceDir=$root" `
        -o $msi
    if ($LASTEXITCODE -ne 0) { throw 'WiX 生成 MSI 失败。' }
    if (-not (Test-Path -LiteralPath $msi)) { throw "未生成预期的 MSI：$msi" }

    $hash = (Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash.ToLowerInvariant()
    $hashLine = "$hash *$([IO.Path]::GetFileName($msi))$([Environment]::NewLine)"
    [IO.File]::WriteAllText($hashFile, $hashLine, [Text.UTF8Encoding]::new($false))

    $sizeMb = [Math]::Round((Get-Item -LiteralPath $msi).Length / 1MB, 2)
    Write-Host "MSI 已生成：$msi（$sizeMb MB）"
    Write-Host "SHA256：$hash"
    Write-Host "校验文件：$hashFile"
}
finally {
    Pop-Location
}
