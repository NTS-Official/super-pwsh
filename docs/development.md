# 构建、测试与发布

[返回首页](../README.md) · [源码导览](architecture.md) · [安装](installation.md)

在 Windows 上使用 PowerShell 7.6 或更高版本及 .NET 10 或 11 SDK。以下命令从仓库根目录运行。

```powershell
.\Build.ps1
pwsh -NoProfile -File tests/Test-Module.ps1
pwsh -NoProfile -File tests/Test-Phase1A.ps1
pwsh -NoProfile -File tests/Test-Install.ps1
```

`Build.ps1` 输出 `bin/Release/SuperPwsh` 和 `dist` 中的 ZIP、SHA-256 文件。只调试源码可运行 `dotnet build SuperPwsh.fsproj -c Release`。每次重新构建后用新 PowerShell 进程加载，避免复用内存中的旧程序集。

模块测试覆盖读行器恢复和配置检查。Phase1A 运行编辑、语言协议及静态补全用例。安装测试使用临时目录，可复用 `.tmp/PSES.zip`，缺失时会下载指定版本。

## 按改动选测试

```powershell
pwsh -NoProfile -File tests/Test-Configuration.ps1
pwsh -NoProfile -File tests/Test-NativeAdapters.ps1
pwsh -NoProfile -File tests/Test-NativeValues.ps1
pwsh -NoProfile -File tests/Test-Help.ps1
pwsh -NoProfile -File tests/Test-Mobile.ps1 -ModulePath ./bin/Release/SuperPwsh/SuperPwsh.psd1
```

如已按默认路径安装 SuperPwsh，可让本地构建连接已安装的 PSES。自定义安装目录时修改 `$module`。

```powershell
$module = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'PowerShell/Modules/SuperPwsh'
$server = Join-Path $module 'PSES/PowerShellEditorServices/Start-EditorServices.ps1'
pwsh -NoProfile -File tests/Test-Language.ps1 -ServerScript $server -AssemblyPath ./bin/Release/SuperPwsh/SuperPwsh.dll
```

## 发布

将 [模块清单](../resources/module/SuperPwsh.psd1) 的 `ModuleVersion` 和 [项目文件](../SuperPwsh.fsproj) 的 `Version` 改为同一版本。测试通过后先提交并推送分支，再单独推送对应的 `vX.Y.Z` 附注标签。[发布工作流](../.github/workflows/release.yml) 会检查版本、构建、运行模块测试并校验附件。发布后在 GitHub Release 检查 ZIP 和同名 `.sha256`。
