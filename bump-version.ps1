<#/**交付时递增版本*/#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$Version,
    [string]$Changes,
    [string]$ApiChanges
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = 'CloudPrintClient.csproj'
$files = @{}
foreach ($file in $project, 'app.manifest', 'Docs\API.md', 'Tests\CloudPrintClient.Safety.csproj', 'AGENTS.md') {
    $files[$file] = [IO.File]::ReadAllText((Join-Path $root $file))
}
$old = ([xml]$files[$project]).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$previous = [version]$old
if (!$PSBoundParameters.ContainsKey('Version')) {
    $Version = '{0}.{1}.{2}' -f $previous.Major, $previous.Minor, ($previous.Build + 1)
}
if ($Version -notmatch '^\d+\.\d+\.\d+$' -or ([version]$Version).ToString() -cne $Version -or
    [version]$Version -le $previous -or ($Version.Split('.') | Where-Object { [int]$_ -gt 65534 })) {
    throw "新版本必须为高于 $old 的三段数字，各段为 0 到 65534。"
}

<#/**全部匹配后再写入*/#>
function Replace-Once($file, $from, $to) {
    $content = $files[$file]
    if ($content.IndexOf($from, [StringComparison]::Ordinal) -lt 0 -or
        $content.IndexOf($from, [StringComparison]::Ordinal) -ne $content.LastIndexOf($from, [StringComparison]::Ordinal)) {
        throw "$file 应当包含且仅包含一处 $from，请检查版本是否一致。"
    }
    $files[$file] = $content.Replace($from, $to)
}
Replace-Once $project "<Version>$old</Version>" "<Version>$Version</Version>"
Replace-Once 'Tests\CloudPrintClient.Safety.csproj' "<Version>$old</Version>" "<Version>$Version</Version>"
Replace-Once 'app.manifest' ('assemblyIdentity version="{0}.0"' -f $old) ('assemblyIdentity version="{0}.0"' -f $Version)
Replace-Once 'Docs\API.md' "> 版本：v$old" "> 版本：v$Version"
Replace-Once 'Docs\API.md' ('"clientVersion": "{0}"' -f $old) ('"clientVersion": "{0}"' -f $Version)

# 每次交付仅升级一次。未指定摘要时在版本分组中保留待补项，交付前须填完。
$stamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'
if ([string]::IsNullOrWhiteSpace($Changes)) { $Changes = '待补充本版修改内容' }
if ([string]::IsNullOrWhiteSpace($ApiChanges)) { $ApiChanges = '待核对接口与行为变化；无变化仅同步版本号' }
$files['AGENTS.md'] = $files['AGENTS.md'].TrimEnd() + [Environment]::NewLine + [Environment]::NewLine +
    "## $Version" + [Environment]::NewLine + [Environment]::NewLine +
    "- $stamp — $Changes" + [Environment]::NewLine +
    "- Docs/API.md：$ApiChanges" + [Environment]::NewLine

if ($PSCmdlet.ShouldProcess($root, "$old -> $Version")) {
    foreach ($file in $files.Keys) {
        [IO.File]::WriteAllText((Join-Path $root $file), $files[$file], [Text.UTF8Encoding]::new($false))
    }
    Write-Host "CloudPrintClient: $old -> $Version"
}
