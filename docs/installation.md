# 安装、更新与卸载

[返回首页](../README.md) · [启动配置](configurations.md) · [语言服务排错](language.md#服务没有响应) · [从源码构建](development.md)

在 Windows 上使用 PowerShell 7.6 或更高版本。运行 `$PSVersionTable.PSVersion` 检查当前版本。若显示 5.1，请在 Windows Terminal 中选择 PowerShell 7，或运行 `pwsh`。安装已发布的模块无需 .NET SDK 或管理员权限。

## 选择安装方式

[首页的一行命令](../README.md#安装)会直接运行仓库中的安装脚本。脚本从同一个正式版标签下载 Windows ZIP 和对应的 SHA-256 文件，校验通过后解压。希望先检查安装内容时，可以手动下载。

### 可选的 Defender 排除项

交互安装或更新成功后，脚本会显示模块目录并询问是否排除。默认选否，只有输入 `y` 或 `yes` 才会请求管理员权限并检查设置。取消授权或设置失败不影响安装。非交互和重定向运行会跳过询问，手动运行也可用 `.\Install.ps1 -SkipDefenderPrompt`。

排除范围包含该目录中的 PSES、依赖库、脚本和今后写入的所有文件。选否和卸载都保留已有规则。若要撤销默认路径的规则，可在管理员 PowerShell 中运行以下命令（自定义路径请换成安装时显示的目录）。

```powershell
Remove-MpPreference -ExclusionPath (Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'PowerShell/Modules/SuperPwsh')
```

### 手动安装

从 [GitHub Releases](https://github.com/NTS-Official/super-pwsh/releases/latest) 下载 `SuperPwsh-X.Y.Z-win.zip` 和同名的 `.sha256` 文件。在下载目录执行以下命令，将示例版本号换成实际下载的版本。

```powershell
$version = '0.5.1'
$archive = "SuperPwsh-$version-win.zip"
$expected = ((Get-Content -LiteralPath "$archive.sha256" -Raw).Trim() -split '\s+')[0]
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $expected) {
    throw '安装包校验失败，请重新下载。'
}
Expand-Archive -LiteralPath $archive -DestinationPath ".\SuperPwsh-$version"
Set-Location ".\SuperPwsh-$version"
.\Install.ps1
```

两种安装方式都会准备 PowerShell Editor Services（PSES）。当前安装脚本使用 4.7.0，并校验压缩包。需要离线安装时，可事先把对应的 [PowerShellEditorServices.zip](https://github.com/PowerShell/PowerShellEditorServices/releases/download/v4.7.0/PowerShellEditorServices.zip) 放到解压目录的 `.tmp\PSES.zip`，再运行本地安装脚本。

## 确认模块生效

新开一个 PowerShell 标签页。输入 `Get-ChildItem -`，确认出现参数列表，按 `Ctrl+C` 取消，然后查看状态。

```powershell
Get-Module SuperPwsh | Select-Object Name, Version, Path
Get-SuperPwshStatus
```

`Enabled` 为 `True` 表示 SuperPwsh 正在接收按键。`LanguageServer` 为 `Ready` 表示语言服务已就绪。输入期间仍可使用本地补全。

| 操作 | 命令 |
| --- | --- |
| 在当前窗口切回原读行器 | `Disable-SuperPwsh` |
| 在当前窗口重新接管读行 | `Enable-SuperPwsh` |
| 结束模块会话 | `Remove-Module SuperPwsh` |
| 绕过启动配置开一个新窗口会话 | `pwsh -NoProfile` |

如果其他插件后来替换了读行器，禁用 SuperPwsh 会保留对方的读行器。想调整主题或按键，见[配置项手册](configurations.md)。

## 安装脚本改了什么

默认模块位置是当前用户“文档”目录下的 `PowerShell\Modules\SuperPwsh`。脚本会在 `$PROFILE.CurrentUserCurrentHost` 末尾添加 `# SuperPwsh begin` 到 `# SuperPwsh end` 之间的启动区块。首次安装前已有的配置文件会在原位置旁边备份，文件名带有 `.SuperPwsh-` 和 `.bak`。

安装脚本会处理直接写在配置中的 PSAutocomplete 和 syntax-highlighting 导入行，以及特定的 Starship 初始化和 PSReadLine 预测设置。个人设置请放在受管区块以外，保留带 `# SuperPwsh saved` 的行。

模块在第一次交互启动时创建 [`~/.config/super-pwsh.yml`](configurations.md)。要指定其他文件，把 `$global:SuperPwshConfigPath` 放在受管区块之前。区块会按顺序点加载 `startup.scripts`，请只使用可信脚本。升级时只替换与安装记录完全匹配的旧区块。升级和卸载都会保留 YAML 文件。

要在独立目录试装，可向本地 `Install.ps1` 传入 `-ModulePath` 和 `-ProfilePath`。前者是放置 `SuperPwsh` 子目录的父目录，后者是启动脚本文件。使用自定义位置时，需要自行确保 PowerShell 能找到模块并加载相应的启动脚本。更新和卸载时传入同一组路径。

## 没有自动启动时

自动加载只面向交互式 ConsoleHost。重定向输入或输出、指定 `-File`、`-Command`、`-EncodedCommand` 或 `-NonInteractive` 的进程，以及 VS Code 终端都会跳过安装脚本生成的加载区块。

```powershell
$Host.Name
$PROFILE.CurrentUserCurrentHost
Get-Module -ListAvailable SuperPwsh | Select-Object Version, Path
Get-Command PSConsoleHostReadLine -ErrorAction Ignore
```

如果能找到模块但没有自动加载，可以在干净的交互会话里执行 `Import-Module SuperPwsh` 再查看状态。手动导入有效时，检查当前宿主加载的 `$PROFILE` 和其后执行的读行插件。若缺少 PSES 或只有部分提示，见[语言服务排错](language.md#服务没有响应)。只有某个工具没有候选时，参见[补全排错](completion.md)。

## 更新和卸载

重新运行安装命令即可更新。校验通过后，安装脚本会自动停止当前用户从目标模块目录启动的 SuperPwsh PSES，等它退出后再替换文件。现有标签页会保留，语言服务请求可能中断。更新后请开新会话加载新版。若仍有其他进程占用 DLL，请关闭相关会话后重试。

手动安装的用户可以在原解压目录使用 `Uninstall.ps1`。一键安装的用户可以先保存并检查[卸载脚本](https://raw.githubusercontent.com/NTS-Official/super-pwsh/master/resources/Uninstall.ps1)，再从脚本目录运行以下命令。

```powershell
pwsh -NoProfile -File .\Uninstall.ps1
```

卸载会移除受管启动区块，还原安装时调整的导入行和被替换的同名模块。后续个人编辑、配置备份和命令历史会保留。遇到文件已修改的提示时，先对照备份和当前内容，保留自己的修改。不要直接删除模块父目录里的 `.SuperPwsh-install.json` 或 `.SuperPwsh-previous`，卸载需要它们来恢复原状。
