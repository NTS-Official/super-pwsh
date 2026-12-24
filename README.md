# SuperPwsh

[English](README.en.md) · Windows Terminal · PowerShell 7.6+

在原来的提示符后直接输入 `Get-ChildItem -`，就能看到参数列表。按 ↓ 预览，按 Enter 确认，再按 Enter 执行。绿色命令表示当前会话能找到它，红色命令表示暂时找不到。停顿 400 毫秒查看帮助，按 F1 展开。

![Get-ChildItem 的实时参数补全和签名](docs/completion.png)

## 安装

用 Windows 上的 PowerShell 7.6 或更新版本打开下载目录，核对 `Get-FileHash .\SuperPwsh-0.1.0-win.zip` 和同名的 `.sha256` 文件。使用预编译包无需安装 .NET SDK。首次安装需联网下载官方 PowerShell Editor Services 4.7.0，脚本会验证 SHA-256。

```powershell
Expand-Archive .\SuperPwsh-0.1.0-win.zip .\SuperPwsh-0.1.0
Set-Location .\SuperPwsh-0.1.0
.\Install.ps1
```

打开一个新的 Windows Terminal **PowerShell** 标签页。在里面输入任意命令，稍等几秒，运行下面的命令查看状态。

```powershell
Get-SuperPwshStatus
Get-SuperPwshOption
Get-SuperPwshNativeAdapter
```

`Enabled` 为 True 表示读行已接管。首次编辑会在后台启动语言服务，`LanguageServer` 从 Stopped、Starting 变成 Ready。启动期间可以照常输入。

安装仅影响当前用户。脚本备份 `$PROFILE.CurrentUserCurrentHost`，把模块放在当前用户的 PowerShell 模块目录，保留提示符、别名和函数。它会处理直接写在配置中的 PSAutocomplete 和 syntax-highlighting 导入行，并在找不到 Starship 时跳过相应初始化。请检查自行 dot-source 的脚本，避免在模块之后再加载其他读行插件。

## 试一试

| 输入内容 | 预期效果 |
| --- | --- |
| `Get-ChildItem -Re` | 浏览参数和说明，按 Tab 填入 |
| `Get-Date \| Select-Object -` | 两条命令分别着色，显示管道后命令的参数 |
| `Get-Chilx` | 找不到的命令变红，改成 Get-ChildItem 后变绿 |
| `git switch ` | 在 Git 仓库中补全本地和远程分支 |
| `if (` | 显示语法诊断，按 Enter 继续写下一行 |

![展开的签名和光标提示](docs/tooltip.png)

两张示例图由隔离 ConPTY 会话的实际屏幕内容生成。字体和颜色会随终端设置变化。

| 快捷键 | 操作 |
| --- | --- |
| `Tab` / `Shift+Tab` | 选中或确认候选 / 反向选择 |
| `↑` `↓` `←` `→` | 在已选中的候选之间移动。空行按上箭头调出上一条命令 |
| `PageUp` / `PageDown` | 翻页 |
| `Enter` | 有选中项就确认填入。没有选中项就执行，语法未完整时续行 |
| `Ctrl+Space` | 刷新当前输入的补全。中文输入法可能先截获这个组合键 |
| `F1` / `Esc` | 展开帮助 / 逐层收起提示、撤销预览或清空输入 |
| `→` / `Ctrl+→` | 光标在行尾且没有选中候选时，接受灰色历史建议的全部 / 一个词 |
| `Ctrl+R` | 搜索历史，再按一次返回候选菜单 |
| `Ctrl+J` / `Shift+Enter` | 插入换行。终端未单独传递 Shift+Enter 时用 Ctrl+J |
| `Ctrl+Z` / `Ctrl+Y` | 撤销 / 重做 |
| `Ctrl+C` | 复制选区，没选区时取消当前输入 |

## 配置

设置立即影响下一次读行。要长期生效，把下面的内容放在 `$PROFILE` 里安装脚本生成的区块**之后**，外面包一层 `if (Get-Module SuperPwsh) { … }`。保留安装区块原样，方便以后卸载。

```powershell
Set-SuperPwshOption @{
    Theme = 'CatppuccinMocha'
    HoverDelay = 400
    SemanticHighlighting = $true
    Diagnostics = $true
    ShowTooltips = $true
    NativeAdapters = @('git', 'dotnet', 'winget', 'gh', 'docker')
    Colors = @{ ValidCommand = '#A6E3A1'; InvalidCommand = '#F38BA8' }
    KeyMap = @{ 'Alt+H' = 'Help'; 'Alt+S' = 'Suggest' }
}
```

可选主题为 `CatppuccinMocha`、`TokyoNight` 和 `Terminal16`。运行 `Set-SuperPwshOption -Reset` 还原默认值。也可以通过 `Set-SuperPwshOption -Path .\examples\compact.psd1` 读取配置，从源码使用 `Register-SuperPwshSpec .\examples\teamctl.json` 添加自定义命令规则。

SuperPwsh 在当前窗口负责按键和渲染，PSReadLine 的自定义快捷键不会自动移植。模块读取原 PSReadLine 文件历史，不向它写入。新命令保存在 `$env:LOCALAPPDATA\SuperPwsh\history.jsonl`。敏感词过滤会漏掉部分凭据，处理敏感输入前建议设置 `Set-SuperPwshOption @{ HistoryMode = 'Disabled' }`。只保留本次会话可用 `MemoryOnly`。

## 语言服务和外部命令

PowerShell 解析器负责即时高亮。PSES 在独立的本地 pwsh 中分析当前输入，提供补全、语义颜色、悬浮文档、签名和诊断。每次切换文件系统目录后会按需重启。当前会话临时定义的函数、别名和变量由本地补全器补充。PSES 看不到这些临时定义，也不会执行你的启动配置。当前版本只分析命令行，不支持项目跳转或调试。

默认动态补全会按需启动配置中的程序，只启用信任的可执行文件。外部工具可能读取本地配置或访问网络。可用 `Set-SuperPwshOption @{ AutoLoadNativeCompleters = $false }` 关闭模块的动态适配器。PowerShell 已注册的补全器仍可工作。静态规则和动态候选分别由 `Get-SuperPwshSpec` 和 `Get-SuperPwshNativeAdapter` 查看。

## 排错和卸载

- 只有本地补全时查看 `Get-SuperPwshStatus`。服务失败可运行 `Restart-SuperPwshLanguageServer`。缺少服务器文件时重新运行安装脚本。
- 没有自动加载时检查 `$PROFILE`。自动启用面向交互式 ConsoleHost，跳过重定向、脚本、非交互命令和 VS Code。使用 `pwsh -NoProfile` 可绕过自动加载。
- 临时切回原读行器用 `Disable-SuperPwsh`，重新启用用 `Enable-SuperPwsh`。更新前关闭正在使用该模块的标签页，避免锁定服务器文件。
- 在安装包目录运行 `pwsh -NoProfile -File .\Uninstall.ps1`。卸载会还原原有导入行和被替换的模块，保留后续编辑、配置备份和命令历史。若受管理的文件已变动，脚本会停止，先核对差异。

## 从源码构建

需要 .NET 10 或 11 SDK。源码目录下运行以下命令，生成的 ZIP 和校验文件在 `dist`。Windows Terminal 测试会打开一个临时窗口并自动退出。

```powershell
.\Build.ps1
.\Install.ps1
.\tests\Test-Module.ps1
.\tests\Test-Phase1A.ps1
.\tests\Test-NativeAdapters.ps1
$server = (Join-Path (Get-Module -ListAvailable SuperPwsh | Select-Object -First 1).ModuleBase 'PSES/PowerShellEditorServices/Start-EditorServices.ps1')
.\tests\Test-Language.ps1 -ServerScript $server -AssemblyPath .\bin\Release\SuperPwsh\SuperPwsh.dll
.\tests\Test-WindowsTerminal.ps1 -ModulePath (Get-Module -ListAvailable SuperPwsh | Select-Object -First 1).Path
```

上游代码和依赖见 [第三方说明](THIRD-PARTY-NOTICES.md)。
