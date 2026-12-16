# 一键发布新版本：编译 → 打包 → 在 GitHub 建 Release → 上传 zip
# 用法：
#   .\发布新版本.ps1 -Token ghp_xxxxxxxx -Version 1.2.0 -Notes "修了 xxx"
# 发布后，程序里的「检查更新」就能看到这个版本并自动下载整包升级。

param(
    [Parameter(Mandatory = $true)][string]$Token,
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Notes = "",
    [string]$Repo = "akai-2015/DataMaintainer"
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$Version = $Version.TrimStart('v', 'V')
$tag = "v$Version"

Write-Host "[1/5] 写版本号 $Version 到 csproj" -ForegroundColor Cyan
$csproj = Join-Path $root 'DataMaintainer.csproj'
(Get-Content $csproj -Raw -Encoding UTF8) -replace '<Version>[^<]*</Version>', "<Version>$Version</Version>" |
    Set-Content $csproj -Encoding UTF8 -NoNewline

Write-Host "[2/5] 编译（自包含 win-x64）" -ForegroundColor Cyan
dotnet publish -c Release -r win-x64 --self-contained true -o publish | Out-Host

$publish = Join-Path $root 'publish'
if (Test-Path (Join-Path $publish 'logs')) { Remove-Item (Join-Path $publish 'logs') -Recurse -Force }
Get-ChildItem $publish -Filter *.pdb -Recurse | Remove-Item -Force

$zip = Join-Path $root "DataMaintainer-$Version-win-x64.zip"
Write-Host "[3/5] 打包 $zip" -ForegroundColor Cyan
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $publish '*') -DestinationPath $zip -Force

$headers = @{
    Authorization        = "Bearer $Token"
    Accept               = 'application/vnd.github+json'
    'X-GitHub-Api-Version' = '2022-11-28'
    'User-Agent'         = 'DataMaintainer-Publisher'
}

Write-Host "[4/5] 创建 Release $tag" -ForegroundColor Cyan
$body = @{ tag_name = $tag; name = $tag; body = $Notes; draft = $false; prerelease = $false } |
    ConvertTo-Json -Depth 4
try {
    $release = Invoke-RestMethod -Method Post -Uri "https://api.github.com/repos/$Repo/releases" `
        -Headers $headers -Body $body -ContentType 'application/json'
} catch {
    Write-Host "创建 Release 失败：$($_.Exception.Message)" -ForegroundColor Red
    Write-Host "若该 tag 已存在，请先在 GitHub 上删掉旧 Release / tag 再试。" -ForegroundColor Yellow
    throw
}

Write-Host "[5/5] 上传升级包（约 $([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB）" -ForegroundColor Cyan
$uploadUrl = "https://uploads.github.com/repos/$Repo/releases/$($release.id)/assets?name=$([uri]::EscapeDataString((Split-Path $zip -Leaf)))"
Invoke-RestMethod -Method Post -Uri $uploadUrl -Headers $headers `
    -ContentType 'application/zip' -InFile $zip | Out-Null

Write-Host "发布完成：https://github.com/$Repo/releases/tag/$tag" -ForegroundColor Green
Write-Host "提示：程序端「检查更新」会读 Latest Release 里的 zip 附件。" -ForegroundColor Yellow
