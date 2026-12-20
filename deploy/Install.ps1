[CmdletBinding()]
param(
    [string]$InstallRoot = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\GptQuota'),
    [string]$DesktopDirectory = [Environment]::GetFolderPath('DesktopDirectory'),
    [string]$StartupDirectory = [Environment]::GetFolderPath('Startup'),
    [switch]$NoLaunch
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-FullPath([string]$Path) {
    return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
}

function Get-AppFingerprint([string]$Directory) {
    $files = 'GptQuota.exe', 'GptQuota.dll', 'GptQuota.deps.json', 'GptQuota.runtimeconfig.json'
    $paths = foreach ($file in $files) { Join-Path $Directory $file }
    return ((Get-FileHash -LiteralPath $paths -Algorithm SHA256).Hash -join ':')
}

function Assert-ManagedDirectory([string]$Path, [switch]$RequireMarker) {
    $item = Get-Item -LiteralPath $Path -Force
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $item.Parent.FullName -ne $resolvedRoot) {
        throw "无法操作安装目录 $Path。请使用安装目录中的普通文件夹。"
    }

    if ($RequireMarker -and -not (Test-Path -LiteralPath (Join-Path $Path '.gptquota-package') -PathType Leaf)) {
        throw "目录 $Path 已存在。请通过 -InstallRoot 指定一个新的目录。"
    }
}

function Assert-ShortcutAvailable([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $existingTarget = $shell.CreateShortcut($Path).TargetPath
    if ($existingTarget -eq $exe) { return }

    if ($existingTarget -and [IO.Path]::GetFileName($existingTarget) -ieq 'GptQuota.exe' -and
        (Test-Path -LiteralPath $existingTarget -PathType Leaf) -and
        (Get-Item -LiteralPath $existingTarget).VersionInfo.ProductName -eq 'GPT 额度') { return }

    throw "发现同名快捷方式 $Path。请先为该快捷方式改名，再运行安装。"
}

function Set-AppShortcut([string]$Path, [string]$Arguments) {
    $directory = [IO.Path]::GetDirectoryName($Path)
    [void][IO.Directory]::CreateDirectory($directory)
    $link = $shell.CreateShortcut($Path)
    $link.TargetPath = $exe
    $link.Arguments = $Arguments
    $link.WorkingDirectory = $appDirectory
    $link.IconLocation = "$exe,0"
    $link.Description = 'GPT 额度'
    $link.Save()
}

function Test-AppStartup([string]$Directory) {
    Write-Host '正在验证程序启动…'
    $check = Start-Process -FilePath (Join-Path $Directory 'GptQuota.exe') -ArgumentList '--check-install' -WorkingDirectory $Directory -WindowStyle Hidden -PassThru
    try {
        if (-not $check.WaitForExit(60000)) {
            $check.Kill()
            throw '程序启动自检超时。请查看 DEPLOY.md。'
        }
        if ($check.ExitCode -ne 0) {
            throw "程序启动自检失败，退出码为 $($check.ExitCode)。请查看 DEPLOY.md。"
        }
    }
    finally { $check.Dispose() }
}

$lock = $null
$stage = $null
try {
    $architecture = $env:PROCESSOR_ARCHITEW6432
    if (-not $architecture) { $architecture = $env:PROCESSOR_ARCHITECTURE }
    if ([Environment]::OSVersion.Version.Major -lt 10 -or $architecture -ne 'AMD64') {
        throw '此发布包面向 64 位 x64 Windows 10/11。'
    }

    $payload = Join-Path $PSScriptRoot 'app'
    foreach ($file in 'GptQuota.exe', 'GptQuota.dll', 'GptQuota.deps.json', 'GptQuota.runtimeconfig.json',
                      'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'PresentationFramework.dll') {
        if (-not (Test-Path -LiteralPath (Join-Path $payload $file) -PathType Leaf)) {
            throw "发布包缺少 app\$file。请先将整个压缩包解压到同一文件夹。"
        }
    }
    $fingerprint = Get-AppFingerprint $payload

    $rootPath = Get-FullPath $InstallRoot
    $rootItem = [IO.Directory]::CreateDirectory($rootPath)
    if (($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -or -not $rootItem.Parent) {
        throw '请为安装根目录选择一个普通文件夹。'
    }
    $resolvedRoot = $rootItem.FullName.TrimEnd('\', '/')
    $lock = [IO.FileStream]::new((Join-Path $resolvedRoot '.deploy.lock'), [IO.FileMode]::OpenOrCreate,
        [IO.FileAccess]::ReadWrite, [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)

    $appDirectory = Join-Path $resolvedRoot 'app'
    $previous = Join-Path $resolvedRoot 'app.previous'
    $exe = Join-Path $appDirectory 'GptQuota.exe'
    $desktop = Join-Path (Get-FullPath $DesktopDirectory) 'GPT 额度.lnk'
    $startup = Join-Path (Get-FullPath $StartupDirectory) 'GPT 额度.lnk'
    if ($desktop -eq $startup) { throw '桌面和启动快捷方式需要不同的目录。' }
    $shell = New-Object -ComObject WScript.Shell
    Assert-ShortcutAvailable $desktop
    Assert-ShortcutAvailable $startup

    if (Test-Path -LiteralPath $previous) {
        Assert-ManagedDirectory $previous -RequireMarker
        if (-not (Test-Path -LiteralPath $appDirectory)) { [IO.Directory]::Move($previous, $appDirectory) }
    }

    $alreadyInstalled = $false
    if (Test-Path -LiteralPath $appDirectory) {
        Assert-ManagedDirectory $appDirectory -RequireMarker
        try { $alreadyInstalled = (Get-AppFingerprint $appDirectory) -eq $fingerprint }
        catch { $alreadyInstalled = $false }
    }

    $session = (Get-Process -Id $PID).SessionId
    $runningApps = @(Get-Process -Name GptQuota -ErrorAction SilentlyContinue |
        Where-Object SessionId -EQ $session)
    if (-not $alreadyInstalled) {
        if (@($runningApps | Where-Object Path -EQ $exe).Count -gt 0) {
            throw '更新前请从系统托盘退出 GPT 额度，再双击 Install.cmd。'
        }

        Write-Host '正在部署 GPT 额度…'
        $stage = Join-Path $resolvedRoot ('app.stage-' + [guid]::NewGuid().ToString('N'))
        [void][IO.Directory]::CreateDirectory($stage)
        Assert-ManagedDirectory $stage
        foreach ($item in Get-ChildItem -LiteralPath $payload -Force) {
            Copy-Item -LiteralPath $item.FullName -Destination $stage -Recurse -Force
        }
        if ((Get-AppFingerprint $stage) -ne $fingerprint) { throw '复制后的程序校验失败。' }
        Test-AppStartup $stage
        [IO.File]::WriteAllText((Join-Path $stage '.gptquota-package'), $fingerprint)

        if (Test-Path -LiteralPath $previous) {
            Assert-ManagedDirectory $previous -RequireMarker
            Remove-Item -LiteralPath $previous -Recurse -Force
        }
        if (Test-Path -LiteralPath $appDirectory) {
            Assert-ManagedDirectory $appDirectory -RequireMarker
            [IO.Directory]::Move($appDirectory, $previous)
        }
        try { [IO.Directory]::Move($stage, $appDirectory) }
        catch {
            if ((Test-Path -LiteralPath $previous) -and -not (Test-Path -LiteralPath $appDirectory)) {
                Assert-ManagedDirectory $previous -RequireMarker
                [IO.Directory]::Move($previous, $appDirectory)
            }
            throw
        }
    }

    Set-AppShortcut $desktop ''
    Set-AppShortcut $startup '--background'
    if (Test-Path -LiteralPath $previous) {
        Assert-ManagedDirectory $previous -RequireMarker
        Remove-Item -LiteralPath $previous -Recurse -Force
    }
    Write-Host ('安装完成。程序位于 ' + $exe)

    if (-not $NoLaunch) {
        if (@($runningApps | Where-Object { -not $_.HasExited -and $_.Path -and $_.Path -ne $exe }).Count -gt 0) {
            Write-Warning '检测到另一份 GPT 额度正在运行。从托盘退出旧实例后，打开桌面上的 GPT 额度即可。'
        }
        else { Start-Process -FilePath $exe -WorkingDirectory $appDirectory }
    }
}
finally {
    if ($lock) {
        try {
            if ($stage -and (Test-Path -LiteralPath $stage)) {
                Assert-ManagedDirectory $stage
                Remove-Item -LiteralPath $stage -Recurse -Force
            }
        }
        finally { $lock.Dispose() }
    }
}
