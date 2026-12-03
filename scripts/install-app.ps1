# ============================================================
#  ModelMonitor 应用化一次性安装
#  流程:补依赖 → 构建前端 → 生成 tray.ico → csc 编译托盘 → 建桌面快捷方式
#  由根目录 install-app.bat 调用;也可手动:
#    powershell -NoProfile -ExecutionPolicy Bypass -File scripts\install-app.ps1
# ============================================================
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$bin = Join-Path $PSScriptRoot 'bin'

function Fail([string]$msg) {
    Write-Host "[install] $msg" -ForegroundColor Red
    exit 1
}

# ---- 1) 依赖与前端产物 ----
if (-not (Test-Path (Join-Path $root 'node_modules'))) {
    Write-Host '[install] 未发现 node_modules,先执行 npm install ...'
    npm install
    if ($LASTEXITCODE -ne 0) { Fail 'npm install 失败,请检查上方报错。' }
}
$distIndex = Join-Path $root 'apps\web\dist\index.html'
if (-not (Test-Path $distIndex)) {
    Write-Host '[install] 构建前端产物(npm run build)...'
    npm run build
    if ($LASTEXITCODE -ne 0) { Fail 'npm run build 失败,请检查上方报错。' }
}

# ---- 2) 生成 tray.ico(品牌青圆形底 + 白色 M,多尺寸 PNG 打包)----
Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force -Path $bin | Out-Null
$iconPath = Join-Path $bin 'tray.ico'

function New-TrayIcon([string]$path) {
    $pngs = @()
    foreach ($s in 16, 32, 48, 256) {
        $bmp = New-Object System.Drawing.Bitmap($s, $s)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = 'AntiAlias'
        $g.TextRenderingHint = 'AntiAliasGridFit'
        $g.Clear([System.Drawing.Color]::Transparent)
        $brush = New-Object System.Drawing.SolidBrush(
            [System.Drawing.Color]::FromArgb(255, 6, 182, 212))   # 品牌青 #06b6d4
        $g.FillEllipse($brush, 0, 0, $s - 1, $s - 1)
        $font = New-Object System.Drawing.Font('Segoe UI',
            ($s * 0.55), [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
        $sf = New-Object System.Drawing.StringFormat
        $sf.Alignment = [System.Drawing.StringAlignment]::Center
        $sf.LineAlignment = [System.Drawing.StringAlignment]::Center
        $g.DrawString('M', $font, [System.Drawing.Brushes]::White,
            (New-Object System.Drawing.RectangleF(0, 0, $s, $s)), $sf)
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $g.Dispose(); $bmp.Dispose()
        $pngs += ,@{ Size = $s; Bytes = $ms.ToArray() }
    }
    # 包装 ICO:6 字节头 + 每图 16 字节目录项 + PNG 数据(Vista+ 支持 PNG 内嵌)
    $out = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter($out)
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$pngs.Count)
    $offset = 6 + 16 * $pngs.Count
    foreach ($p in $pngs) {
        $sz = 0; if ($p.Size -lt 256) { $sz = $p.Size }
        $w.Write([byte]$sz); $w.Write([byte]$sz); $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([uint16]1); $w.Write([uint16]32)
        $w.Write([uint32]$p.Bytes.Length); $w.Write([uint32]$offset)
        $offset += $p.Bytes.Length
    }
    foreach ($p in $pngs) { $w.Write($p.Bytes) }
    $w.Flush()
    [System.IO.File]::WriteAllBytes($path, $out.ToArray())
}
New-TrayIcon $iconPath
Write-Host "[install] 已生成图标 $iconPath"

# ---- 3) csc 编译托盘(源码比产物新或产物缺失时重编)----
# 更新安装前先停掉正在运行的托盘:释放 exe 文件锁;后台服务由新托盘收养,
# 残留的应用窗口 Edge 会在新托盘启动时清理
Get-Process ModelMonitorTray -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

$csc = @(
    "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
    "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { Fail '未找到系统自带编译器 csc.exe(.NET Framework v4)' }

$src = Join-Path $PSScriptRoot 'tray\ModelMonitorTray.cs'
$exe = Join-Path $bin 'ModelMonitorTray.exe'
$needBuild = (-not (Test-Path $exe)) -or
    ((Get-Item $src).LastWriteTime -gt (Get-Item $exe).LastWriteTime)
if ($needBuild) {
    Write-Host '[install] 编译托盘程序 ...'
    & $csc /nologo /target:winexe /out:$exe `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll $src
    if ($LASTEXITCODE -ne 0) { Fail '托盘程序编译失败,请检查上方报错。' }
} else {
    Write-Host '[install] 托盘程序已是最新,跳过编译。'
}

# ---- 4) 安装到本地路径 ----
# 从 S: 等项目盘启动 exe 会被安全策略降权(Low),与桌面(High)不一致;
# 同一 AppProfile 混用不同权限级别的 Edge 会弹「现有实例正在以提升的权限运行」。
# 安装到本地 %LOCALAPPDATA%,并用环境变量传入项目根,保证与桌面同权限级别。
$installDir = Join-Path $env:LOCALAPPDATA 'ModelMonitor\bin'
New-Item -ItemType Directory -Force -Path $installDir | Out-Null
$installedExe = Join-Path $installDir 'ModelMonitorTray.exe'
$installedIcon = Join-Path $installDir 'tray.ico'
Copy-Item $exe $installedExe -Force
Copy-Item $iconPath $installedIcon -Force
# 记录项目根,托盘在未经快捷方式启动(无环境变量)时也能定位
[System.IO.File]::WriteAllText((Join-Path $installDir 'root.txt'), $root,
    (New-Object System.Text.UTF8Encoding($false)))
Write-Host "[install] 已安装到 $installedExe"

# ---- 5) 桌面快捷方式 ----
# 目标用隐藏的 PowerShell 中转拉起托盘:SmartScreen 只检查 Explorer 直接启动的
# 未签名程序,经 PowerShell(微软签名)拉起可避免每次双击都弹「Windows 已保护你的电脑」
$ws = New-Object -ComObject WScript.Shell
$lnkPath = Join-Path ([Environment]::GetFolderPath('Desktop')) 'ModelMonitor.lnk'
$lnk = $ws.CreateShortcut($lnkPath)
$lnk.TargetPath = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$rootPs = $root.Replace("'", "''")
$exePs = $installedExe.Replace("'", "''")
$inner = "`$env:MODELMONITOR_ROOT='$rootPs'; Start-Process -FilePath '$exePs' -WorkingDirectory '$rootPs'"
$lnk.Arguments = '-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -Command "' + $inner + '"'
$lnk.IconLocation = "$installedIcon,0"
$lnk.WorkingDirectory = $root
$lnk.Description = 'ModelMonitor 监控台(托盘管理服务 + 应用窗口)'
$lnk.Save()
Write-Host "[install] 已创建桌面快捷方式 $lnkPath"

Write-Host ''
Write-Host '[install] 安装完成。日常使用:双击桌面 ModelMonitor 图标;' -ForegroundColor Green
Write-Host '[install] 改前端代码后:先 start-app.bat rebuild,再托盘「打开界面」。' -ForegroundColor Green
exit 0
