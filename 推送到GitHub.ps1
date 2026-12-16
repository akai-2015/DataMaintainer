# 一次性把本地源码推送到 GitHub（含 Assets 图标等二进制文件）
# 用法：
#   .\推送到GitHub.ps1 -Token ghp_xxxxxxxx
# Token 只需 Read/Write 仓库权限；脚本用完会把远程地址还原成不含 Token 的形式。

param(
    [Parameter(Mandatory = $true)][string]$Token,
    [string]$Repo = "akai-2015/DataMaintainer",
    [string]$Branch = "main"
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

if (-not (Test-Path (Join-Path $root '.git'))) {
    git init -q
    git config user.name  "akai-2015"
    git config user.email "akai-2015@users.noreply.github.com"
}
git add -A
git -c core.quotepath=false commit -m "数据维护助手：更新源码" 2>$null | Out-Null

$plain   = "https://github.com/$Repo.git"
$withTok = "https://x-access-token:$Token@github.com/$Repo.git"

git remote remove origin 2>$null
git remote add origin $withTok
git branch -M $Branch
Write-Host "正在推送…" -ForegroundColor Cyan
git push -u origin $Branch --force
git remote set-url origin $plain

Write-Host "完成：$plain" -ForegroundColor Green
