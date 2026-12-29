# SuperPwsh

[English](resources/README.en.md) · Windows Terminal · PowerShell 7.6+

SuperPwsh 在现有提示符下显示补全、参数说明和语法提示。输入 `Get-ChildItem -Re`，按 `↓` 预览参数，按 `Tab` 填入。确认命令无误后再按 `Enter` 执行。

![输入 Get-ChildItem 时，左侧显示参数，右侧显示签名和说明](resources/assets/completion.png)

## 安装

在 Windows 上打开 PowerShell 7.6 或更高版本，运行以下命令。无需管理员权限或 .NET SDK。

```powershell
Invoke-RestMethod https://raw.githubusercontent.com/NTS-Official/super-pwsh/master/resources/Install.ps1 | Invoke-Expression
```

这条命令会直接执行[安装脚本](https://github.com/NTS-Official/super-pwsh/blob/master/resources/Install.ps1)，下载并校验模块和语言服务，更新当前用户的 PowerShell 启动配置。也可以[下载 ZIP 手动安装](docs/installation.md)。

新开一个 PowerShell 标签页，运行 `Get-SuperPwshStatus`。看到 `Enabled` 为 `True` 就可以开始输入。语言服务首次启动需要一点时间。

## 常用操作

| 想做什么 | 怎么按 |
| --- | --- |
| 浏览候选，撤销预览 | `↓` 选中，方向键切换，`Esc` 返回原文 |
| 展开帮助，查看修复建议 | `F1` 展开帮助，`F2` 预览修复 |
| 查命令帮助、命令来源和模块信息 | `Shift+F1`、`F9`、`Shift+F9` |
| 搜索历史，接受灰色建议 | `Ctrl+R` 搜索，行尾按 `→` 接受整段或 `Ctrl+→` 接受一个词 |
| 写多行命令 | `Ctrl+J` 换行，语法未完整时也可按 `Enter` |
| 显示或隐藏底部快捷键 | `Ctrl+\` |

首次交互启动会创建带中文注释的 [`~/.config/super-pwsh.yml`](resources/examples/super-pwsh.yml)。想让候选区更紧凑，把 `panel.maxRows` 改成 `5`，保存后先用 `Test-SuperPwshConfiguration` 检查，再运行 `Set-SuperPwshOption -Path (Get-SuperPwshStatus).ConfigPath`。自定义路径、启动脚本和各项默认值见[配置手册](docs/configurations.md)。

临时调整可用 `Set-SuperPwshOption @{ MaxRows = 5 }`，用 `Set-SuperPwshOption -Reset` 恢复默认设置。临时切回原读行器用 `Disable-SuperPwsh`，重新启用用 `Enable-SuperPwsh`。

## 详细文档

| 主题 | 内容 |
| --- | --- |
| [安装、更新与卸载](docs/installation.md) | 手动安装、启动条件、插件冲突、恢复原配置 |
| [编辑与快捷键](docs/editor.md) | 候选预览、多行编辑、历史搜索、改键 |
| [配置项手册](docs/configurations.md) | 持久化设置、默认值、面板、主题、历史隐私 |
| [补全与外部命令](docs/completion.md) | Git、开发工具、动态适配器、缓存和排错 |
| [自定义命令规则](docs/specs.md) | 给自己的 CLI 添加子命令、参数和可选值 |
| [语言服务](docs/language.md) | 展开别名、生成注释帮助、重命名、格式化和符号导航 |

[源码导览](docs/architecture.md) · [构建、测试与发布](docs/development.md) · [许可证](licenses/overview.md)
