# GPT 额度部署与调试

## 双击安装

1. 把整个压缩包解压到同一个文件夹，双击其中的 **Install.cmd**。
2. 安装会在桌面创建 **GPT 额度** 快捷方式，并在当前 Windows 用户登录后从托盘启动。安装目录是 `%LOCALAPPDATA%\Programs\GptQuota\app`。
3. 打开面板，选择本机的 Chrome 资料。已有 ChatGPT 会话会在对应资料中继续使用。若显示「未登录」，点该行的「登录」，在 Chrome 中完成登录。
4. 默认每 30 分钟自动刷新额度。点击面板底部的「刷新间隔」，可设置 1–1440 分钟的任意整数。保存后按新间隔重新计时，设置会在下次启动时保留。需要即时更新时按 `F5`。

此包适用于 x64 Windows 11 和微软仍支持的 Windows 10 x64，内含 .NET 10.0.16 Desktop Runtime。安装可离线进行，使用额度功能需要 Google Chrome 和能访问 ChatGPT 的网络。Codex 切换功能需要本机有可用的 Codex。 [Microsoft 的 Windows 支持范围](https://learn.microsoft.com/en-us/dotnet/core/install/windows#supported-versions)

安装脚本只使用当前用户权限。`Install.cmd` 的 PowerShell 执行策略参数只作用于本次启动的进程，机器或用户组策略优先。 [PowerShell 执行策略范围](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.core/about/about_execution_policies#execution-policy-scope-and-precedence)

`app/` 包含可运行的程序、运行时和第三方许可。`src/` 包含 C#、WPF 界面源码和图标，可交给 Codex 继续维护。每个人的账号、Chrome 会话和额度缓存都从本机获取。

## 在两台电脑之间迁移账号配置

1. 在原电脑的 GPT 额度点击 **导出配置**，保存 `.gptquota.json`。文件保存 Chrome 资料显示名、ChatGPT 显示名及其顺序。
2. 在另一台电脑安装新版 GPT 额度，点击 **导入配置** 并选择该 JSON 文件。程序会匹配本机已有的同名资料和已经读取过的 ChatGPT 名称，列表中的对应关系可以手动调整。
3. 缺少资料时，在导入窗口点「打开 Chrome」，通过头像菜单添加个人资料。可以选择不登录 Google 账号，按原有的 Chrome 资料名称创建。新建的资料会自动出现在导入列表。
4. 确认每个账号对应独立的本机 Chrome 资料后点击「导入」。已经登录 ChatGPT 的资料可直接打开。新资料需要在本机完成一次 ChatGPT 登录，之后软件会自动刷新额度并使用该资料的登录会话。

两台电脑的 Chrome 资料目录编号可以不同。若导入后网页显示的账号名与配置不同，面板会提示核对；确认当前账号后可以点「采用当前名称」。已存在的其他账号仍可在面板使用。迁移配置文件不携带 Cookie、密码、网页会话、Codex 登录凭据或额度缓存。Chrome 中未登录 Google 的普通资料仍可使用。 [Chrome 多资料帮助](https://support.google.com/chrome/answer/2364824) · [OpenAI Passkey 登录](https://help.openai.com/en/articles/20001039-passkeys-to-secure-your-openai-account)

## 给 Codex 的部署验证步骤

在解压根目录打开 PowerShell。下面的命令把程序和两个快捷方式都部署到临时目录，适合反复测试。`-NoLaunch` 跳过正式启动，安装时仍会在后台运行启动自检。

```powershell
$testRoot = Join-Path $env:TEMP ('GptQuota-test-' + [guid]::NewGuid().ToString('N'))
$installRoot = Join-Path $testRoot '程序'
$desktop = Join-Path $testRoot '桌面'
$startup = Join-Path $testRoot '启动'

.\Install.cmd -InstallRoot $installRoot -DesktopDirectory $desktop -StartupDirectory $startup -NoLaunch
if ($LASTEXITCODE -ne 0) { throw "安装失败，退出码 $LASTEXITCODE" }

$installedApp = Join-Path $installRoot 'app'
$exe = Join-Path $installedApp 'GptQuota.exe'
$probe = Start-Process -FilePath $exe -ArgumentList '--check-install' -WorkingDirectory $installedApp -WindowStyle Hidden -Wait -PassThru
if ($probe.ExitCode -ne 0) { throw "程序自检失败，退出码 $($probe.ExitCode)" }

$shell = New-Object -ComObject WScript.Shell
foreach ($directory in @($desktop, $startup)) {
    $linkPath = Join-Path $directory 'GPT 额度.lnk'
    if (-not (Test-Path -LiteralPath $linkPath -PathType Leaf)) { throw "缺少快捷方式 $linkPath" }
    $link = $shell.CreateShortcut($linkPath)
    $arguments = if ($directory -eq $startup) { '--background' } else { '' }
    if ($link.TargetPath -ne $exe -or $link.WorkingDirectory -ne $installedApp -or $link.Arguments -ne $arguments) {
        throw "快捷方式配置有误 $linkPath"
    }
}
```

`--check-install` 会加载 WPF 主窗口资源并退出，成功时返回 `0`。它在单实例和托盘初始化之前执行，适合与本机已运行的 GPT 额度同时使用。这个自检只验证发布内容能启动，实际账号刷新需另行验证。

按同样的参数再次执行安装，确认快捷方式仍指向同一个程序。若要测试实际用量，从自己的 Chrome 资料登录 ChatGPT，再在已启动的面板按 `F5`，对照网页确认 5 小时额度、周额度和重置时间。关闭面板后从托盘恢复，验证开机启动快捷方式的 `--background` 参数。

验证 Chrome 资料选择器时，先关闭测试资料的普通浏览窗口，然后启动额度刷新，并从 Chrome 的「谁在使用 Chrome？」界面选择该资料。普通浏览窗口应当出现，刷新完成后也应继续保留。后台刷新使用同一资料的独立 Chrome 网页窗口。程序通过 Chrome 进程路径和临时页面的唯一标题识别查询窗口，随后记录窗口归属。查完额度或账号名、取消或超时后都应自动关闭查询窗口。若 Chrome 暂时没有响应，后续刷新会重试关闭。尤其不要给共享的 Chrome 主进程设置 `ProcessWindowStyle.Hidden`，否则 Chrome 冷启动时恢复的普通浏览窗口可能不可见。

## 修改、调试与重新发布

安装 .NET 10 SDK 后，在含有 `src` 的目录运行下面的命令。更新 `$runtimeVersion` 时，选用微软发布的当前 .NET 10 补丁版本。 [下载 .NET 10 SDK 和运行时](https://dotnet.microsoft.com/download/dotnet/10.0)

```powershell
$runtimeVersion = '10.0.16'
$buildRoot = Join-Path $env:TEMP ('GptQuota-build-' + [guid]::NewGuid().ToString('N'))
$release = Join-Path $buildRoot 'GPTQuota-Windows-x64'
$app = Join-Path $release 'app'
$artifacts = Join-Path $buildRoot 'artifacts'

dotnet publish .\src\GptQuota.csproj -c Release -r win-x64 --self-contained true -p:RuntimeFrameworkVersion=$runtimeVersion -p:PublishSingleFile=false -p:DebugType=None --artifacts-path $artifacts -o $app
if ($LASTEXITCODE -ne 0) { throw "发布失败，退出码 $LASTEXITCODE" }
```

把本包的 `Install.cmd`、`Install.ps1` 和 `DEPLOY.md` 放到 `$release` 根目录。在原开发目录中，这三个文件位于 `deploy/`。把干净的 `src/` 源码放到 `$release/src`，只收录源码、项目文件和图标。更新 `app/licenses/` 中的运行时许可和第三方声明，使用此次 NuGet 还原的 `Microsoft.NETCore.App.Runtime.win-x64` 与 `Microsoft.WindowsDesktop.App.Runtime.win-x64` 对应版本。临时安装产物、用户数据和构建中间文件应留在发布目录外。 [自包含发布说明](https://learn.microsoft.com/en-us/dotnet/core/deploying/)

从新的发布目录运行上面的临时部署验证，再把整个 `$release` 目录压成一个 ZIP。源代码改动需重新发布 `app/`，安装脚本直接部署该目录下的成品。

| 调试范围 | 入口 |
| --- | --- |
| 安装路径、复制、更新、自启和桌面快捷方式 | `Install.ps1` |
| 自检、托盘、单实例和 `--background` | `src/App.xaml.cs` |
| 可调自动刷新与 `F5` | `src/MainWindow.xaml.cs`、`src/RefreshIntervalWindow.xaml`、`src/RefreshSettings.cs` |
| 按 Chrome 资料加载网页、隐藏临时检查窗口 | `src/ChromeBrowser.cs` |
| 从当前网页读取登录状态、账号名和额度 | `src/ChromeAccessibility.cs`、`src/UsagePage.cs` |
| 重置计时、推荐规则与本地额度缓存 | `src/LocalData.cs` |
| 账号配置导出、导入和本机资料匹配 | `src/AccountConfiguration.cs`、`src/ImportConfigurationWindow.xaml.cs` |
| Codex 账户切换 | `src/CodexSwitchWindow.xaml.cs`、`src/CodexLoginSession.cs` |

### 常见部署问题

- **缺少 `app\…`**。先完整解压，再运行与 `app/` 同级的 `Install.cmd`。
- **安装包启动自检失败**。从解压后的 `app/` 运行一次 `--check-install` 并记录退出码，查看事件查看器「Windows 日志 → 应用程序」中的同一时刻的 `.NET Runtime` 或 `Application Error`。
- **更新时已安装的程序正在运行**。从系统托盘退出 GPT 额度后重新安装。需要回到旧版本时，可重新运行旧发布包的 `Install.cmd`。
- **Chrome 资料选择器点击资料后只关闭选择界面**。旧版本可能留下不可见的普通 Chrome 窗口。更新 GPT 额度并从托盘退出旧实例。在保存网页中正在进行的工作后，可从能正常打开的 Chrome 窗口访问 `chrome://restart`，使用 Chrome 自身的重启功能恢复浏览窗口，再检查资料选择器。
- **启动后没有账号或没有额度**。确认本机 Chrome 默认用户数据目录内有正常的 Chrome 资料，并在对应资料中完成 ChatGPT 登录。网页登录状态以及可能要求的网页验证会影响读取结果。
- **需要查本地缓存或刷新设置**。`%LOCALAPPDATA%\GptQuota\accounts.json` 记录本机 Chrome 资料和最近网页读数，`refresh-settings.json` 保存刷新间隔。进行部署调试时使用临时安装和快捷方式路径。用量问题排查可以只分享出错字段和状态，账号名与邮件地址先脱敏。

打包只采用发布文件、部署脚本、本文和源码。Chrome 资料目录、`accounts.json`、`refresh-settings.json`、Codex 登录文件、浏览器 Cookie 和 OAuth 数据都留在使用者本机。
