[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$sln = Join-Path $root "PurePaper.sln"
$proj = Join-Path $root "src\PurePaper\PurePaper.csproj"
$outDir = Join-Path $root "dist\哈基米壁纸-win-x64"
$zipPath = Join-Path $root "dist\哈基米壁纸-v1.1.0-win-x64.zip"

Write-Host "=== [1/4] 运行 PurePaper 单元测试 ===" -ForegroundColor Cyan
dotnet test $sln -c Release
if ($LASTEXITCODE -ne 0) {
    throw "单元测试失败，已中止打包！"
}

Write-Host "`n=== [2/4] 清理并发布 Release 便携版 ===" -ForegroundColor Cyan
if (Test-Path $outDir) {
    Remove-Item $outDir -Recurse -Force
}
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

dotnet publish $proj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=false -o $outDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 编译发布失败！"
}

Write-Host "`n=== [3/4] 精简调试符号/开发 XML 并复制开源文档 ===" -ForegroundColor Cyan
Get-ChildItem $outDir -Filter "*.pdb" -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue
Get-ChildItem $outDir -Filter "Microsoft.Web.WebView2.*.xml" -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $root "README.md") -Destination $outDir -Force
Copy-Item (Join-Path $root "LICENSE") -Destination $outDir -Force

Write-Host "`n=== [4/4] 生成分发压缩包并输出统计 ===" -ForegroundColor Green
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $outDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $true,
    [System.Text.Encoding]::UTF8)

$allFiles = Get-ChildItem $outDir -Recurse -File
$totalMB = [math]::Round((($allFiles | Measure-Object -Property Length -Sum).Sum) / 1MB, 2)
$zipMB = [math]::Round(((Get-Item $zipPath).Length) / 1MB, 2)
Write-Host "输出目录: $outDir"
Write-Host "文件总数: $($allFiles.Count) 个 | 解压体积: ${totalMB} MB"
Write-Host "主程序路径: $(Join-Path $outDir '哈基米壁纸.exe')"
Write-Host "分发压缩包: $zipPath (${zipMB} MB)"
