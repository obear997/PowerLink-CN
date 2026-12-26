# PowerLink-CN 自定义安装目录启动器（REQ-006）。
# 与 PowerLink-CN-win-Setup.exe 放在同一目录，双击 PowerLink-CN-CustomSetup.cmd 运行。
# 选择目录后调用官方 Setup.exe 的 --installto <目录> 参数；后续更新沿用该安装目录。
Add-Type -AssemblyName System.Windows.Forms

$setup = Join-Path $PSScriptRoot 'PowerLink-CN-win-Setup.exe'
if (-not (Test-Path -LiteralPath $setup -PathType Leaf)) {
    [System.Windows.Forms.MessageBox]::Show(
        '找不到同目录的 PowerLink-CN-win-Setup.exe。请把本启动器与安装程序放在同一目录。',
        'PowerLink-CN 安装', 'OK', 'Warning') | Out-Null
    exit 1
}

$dialog = New-Object System.Windows.Forms.FolderBrowserDialog
$dialog.Description = '选择 PowerLink-CN 的安装目录'
$dialog.SelectedPath = (Join-Path $env:LOCALAPPDATA 'PowerLink-CN')
$dialog.ShowNewFolderButton = $true

if ($dialog.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { exit 0 }
$dir = $dialog.SelectedPath
if ([string]::IsNullOrWhiteSpace($dir)) { exit 0 }

try {
    [void][System.IO.Directory]::CreateDirectory($dir)
} catch {
    [System.Windows.Forms.MessageBox]::Show(
        ('无法创建安装目录：' + $_.Exception.Message),
        'PowerLink-CN 安装', 'OK', 'Error') | Out-Null
    exit 1
}

$arg = '--installto "{0}"' -f $dir
$p = Start-Process -FilePath $setup -ArgumentList $arg -Wait -PassThru
exit $p.ExitCode
