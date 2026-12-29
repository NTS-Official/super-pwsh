# 配置项手册

[返回首页](../README.md) · [改键](editor.md) · [外部命令](completion.md) · [语言服务](language.md)

## 找到配置文件

首次在交互式 PowerShell 中导入模块时，SuperPwsh 会创建 `~/.config/super-pwsh.yml` 和缺少的目录。打开这份[中文模板](../resources/examples/super-pwsh.yml)修改即可。已有的文件会原样保留，更新和卸载也不会重写或删除它。

```powershell
Get-SuperPwshStatus | Select-Object ConfigPath, ConfigLoaded, Startup
notepad (Get-SuperPwshStatus).ConfigPath
```

要换文件，把下面这行放在 `$PROFILE` 的 `# SuperPwsh begin` **之前**。提前创建该文件，模块只读取你指定的这一份。自定义路径可以是绝对路径、`~/` 开头的路径或相对于启动目录的路径。

```powershell
$global:SuperPwshConfigPath = "$HOME/.config/powershell/super-pwsh.yaml"
```

设置按这个顺序生效，后面的值优先。编辑器默认值 → PSReadLine 历史偏好 → 启动时选中的 YAML → 当前会话里的手动设置。未写的字段保留原值，`null` 把该字段恢复为当前环境的默认值。数组和字典整项替换。启动时若 PSReadLine 使用 `SaveNothing`，历史模式会先设成 `MemoryOnly`。模板把 `mode` 留作注释，显式指定 `File` 会重新允许写盘。

### 检查配置和重新加载

保存 YAML 后运行 `Test-SuperPwshConfiguration`。它默认检查本次导入时选中的文件，也可用 `-Path` 指定另一份 YAML。命令按当前会话选项合并并检查字段、取值和适配器名称，成功返回 `$true`，出错时会提示原因。检查不会改动会话、注册规则或运行脚本，也不会检查启动脚本和自定义规则文件的内容。

下面的写法只在检查通过后加载设置。

```powershell
if (Test-SuperPwshConfiguration) {
    Set-SuperPwshOption -Path (Get-SuperPwshStatus).ConfigPath
}
Get-SuperPwshOption
```

手动加载会合并文件中写明的编辑器选项。`startup` 只在启动时使用，修改它以后请新开终端。`ConfigPath`、`ConfigLoaded` 和 `Startup` 记录本次导入时的路径、是否成功和启动设置。`Get-SuperPwshOption` 仍然返回扁平字段。

启动时如果文件缺失、无法读取或内容有误，模块会警告并保留默认设置和已继承的历史偏好。无效文件中的规则和启动脚本都会跳过。按警告中的文件名、行和列定位问题。手动加载失败会报错，当前设置保持原样。检查缩进、重复或未知字段、选项类型和范围。布尔值写 `true` 或 `false`，数字不加引号。颜色、星号和容易被当作布尔值或数字的字符串要加引号。

### 完整 YAML 示例

`.yml` 和 `.yaml` 都支持。下面是一份自定义示例。只保留需要的字段即可，默认值见后面的表格。文件内的路径支持 `~/`、绝对路径和相对于 **YAML 所在目录** 的路径。示例里的自定义文件需要自行准备。

```yaml
startup:
  autoEnable: true
  specs: [specs/teamctl.json]
  scripts:
    - scripts/aliases.ps1
    - scripts/functions.ps1

lsp:
  enabled: true
  semanticHighlighting: true
  documentHighlights: true
  diagnostics: true
  inlineDiagnostics: false
  inlayHints: true
  inlineValues: false
  autoSignatureHelp: true
  hoverDelay: 250
  formatTabSize: 2
  formatInsertSpaces: true
  blockCommentHelp: false
  renameParameterAlias: true

panel:
  layoutMode: StackedSections
  maxRows: 6
  heightPercent: 40
  menuWidthPercent: 65
  maxColumns: 4
  maxColumnWidth: 42
  tipRows: 2
  expandedTipRows: 10
  showHeaders: true
  showHints: false
  showTooltips: true

appearance:
  language: zh-CN
  theme: TokyoNight
  glyphMode: Ascii
  colors:
    ValidCommand: "#A6E3A1"
    InvalidCommand: "#F38BA8"

editor:
  inputMode: VT
  enterBehaviorWhenSelected: ExecuteHistoryOnly
  liveInsertOnNavigate: false
  autoAppendDirectorySeparator: false
  keyMap:
    Ctrl+G: History
    Alt+A: CodeActions

completion:
  spec: true
  onlyInstalledCommands: true
  builtInSpecs: [git, dotnet]
  history: true
  native: true

native:
  autoLoad: true
  adapters: [git, dotnet, npm, docker]
  helpCommands: [mytool]
  scripts:
    teamctl: scripts/complete.ps1
  timeoutMs: 2000

history:
  mode: MemoryOnly
  path: history/commands.jsonl
  maxEntries: 2500
  match: Prefix
  duplicates: All
  skipCommands: ['^private-']
  memoryOnlyCommands: ['password|passwd|access.?token|api.?key|secret|asplaintext|bearer\s']
```

### 启动设置

| YAML 字段 | 状态字段 | 类型和默认值 | 效果 |
| --- | --- | --- | --- |
| `startup.autoEnable` | `Startup.AutoEnable` | 布尔值 `true` | 导入时接管读行。关闭后可运行 `Enable-SuperPwsh` |
| `startup.specs` | `Startup.Specs` | 路径数组 `[]` | 按顺序用 `Register-SuperPwshSpec` 注册 JSON，不强制覆盖已有规则 |
| `startup.scripts` | `Startup.Scripts` | 路径数组 `[]` | 安装区块在 `$PROFILE` 中按顺序点加载 `.ps1`，定义留在当前终端 |

把 [teamctl.json](../resources/examples/teamctl.json) 放到示例中的 `specs/teamctl.json` 即可试用[自定义补全规则](specs.md)。`native.scripts` 指定的则是按需调用的[原生补全脚本](completion.md)，它们不会在登录时执行。

**启动脚本拥有当前用户的执行权限，只加载自己信任的文件。** 单个脚本或规则失败会显示警告，后续项目继续。单独运行 `Import-Module` 或手动重读 YAML 都不会点加载脚本。下面的两个文件演示了后一个脚本如何使用前一个脚本定义的别名。

```powershell
# scripts/aliases.ps1
Set-Alias -Name Show-Here -Value Get-Location

# scripts/functions.ps1
$WorkspaceRoot = (Show-Here).Path
function Open-Workspace { Set-Location -LiteralPath $WorkspaceRoot }
```

## 在当前窗口试用

输入 `Get-SuperPwshOption` 查看本次会话的生效值。改动从下一次读行开始生效。只传需要改的字段，其他设置原样保留。

```powershell
Set-SuperPwshOption @{
    Language = 'zh-CN'
    Theme = 'TokyoNight'
    MaxRows = 5
    ShowHints = $false
    HoverDelay = 250
}
Get-SuperPwshOption | ConvertTo-Json -Depth 12
```

`Get-SuperPwshOption` 返回一份副本。直接改副本不会更新编辑器。一次设置里有未知键、非法枚举、超出范围的数值或无效映射时，整次设置会被拒绝。

## 继续使用哈希表、PSD1 和 JSON

在 `$PROFILE` 的 `# SuperPwsh end` 之后写入以下内容。安装脚本会检查它管理的区块，请保持区块原样。`if` 可以让脚本模式和其他未载入模块的宿主跳过这些设置。

```powershell
if (Get-Module SuperPwsh) {
    Set-SuperPwshOption @{
        MaxRows = 6
        ShowPanelHeaders = $false
        KeyMap = @{ 'Alt+H' = 'Help' }
    }
}
```

也可以把扁平设置单独保存在一个 `.psd1` 或 `.json` 文件中，再在同一个 `if` 内用 `Set-SuperPwshOption -Path "$HOME/.config/super-pwsh.psd1"` 读取。这两种格式中的 `HistoryPath` 和 `NativeCompletionScripts` 仍需使用绝对路径。

**PSD1** 示例可以直接参考 [compact.psd1](../resources/examples/compact.psd1)。在源码或安装包根目录运行下面的命令试用。

```powershell
Set-SuperPwshOption -Path .\resources\examples\compact.psd1
```

**JSON** 采用同一组字段名，根节点是对象。把以下内容保存为 `super-pwsh.json`，在文件所在目录运行 `Set-SuperPwshOption -Path .\super-pwsh.json`。

```json
{
  "LayoutMode": "StackedSections",
  "MaxRows": 6,
  "ShowTooltips": false,
  "BuiltInSpecs": ["git", "dotnet"],
  "KeyMap": { "Ctrl+G": "History" }
}
```

设置按顶层字段合并。数组和字典整项替换，例如连续设置两次 `KeyMap` 会只留下第二次的自定义映射。想保留原映射时，先取出字典再写回。

```powershell
$keys = (Get-SuperPwshOption).KeyMap
$keys['Alt+N'] = 'Rename'
Set-SuperPwshOption @{ KeyMap = $keys }
```

## 恢复默认值

`Set-SuperPwshOption -Reset` 按当前终端环境重建整套选项，已注册的自定义命令规则会保留。`Set-SuperPwshOption @{ Theme = $null }` 只把指定字段还原为基础默认值，JSON 中对应 `null`。两种操作都不会改写配置文件。

下表以交互式 PowerShell 的默认设置为准。输入或输出被重定向时，以及用 `$null` 单独重置时，有四个字段使用另一组基础默认值。

| 字段 | 交互终端 | 基础默认值 |
| --- | --- | --- |
| `AutoLoadNativeCompleters` | 开 | 关 |
| `NativeAdapters` | 下文列出的常用工具 | `@('*')` |
| `HistoryMatch` | `Fuzzy` | `PrefixAndSubstring` |
| `MemoryOnlyCommands` | 下文的敏感词表达式 | 空数组 |

导入模块时，若已加载的 PSReadLine 使用 `SaveNothing`，SuperPwsh 会把 `HistoryMode` 初始值设为 `MemoryOnly`。`-Reset` 会把它恢复为 `File`。需要一直禁用历史时，请在重置后重新指定模式。

## 语言、主题和颜色

| YAML 字段 | PowerShell 选项 | 类型 | 交互默认值 | 用法 |
| --- | --- | --- | --- | --- |
| `appearance.language` | `Language` | 枚举 | `Auto` | 跟随 PowerShell 界面语言，中文环境显示简体中文，其他语言使用英文。也可指定 `zh-CN` 或 `en-US` |
| `appearance.theme` | `Theme` | 枚举 | `CatppuccinMocha` | 另有 `TokyoNight` 和跟随终端调色板的 `Terminal16` |
| `appearance.glyphMode` | `GlyphMode` | 枚举 | `Unicode` | 标记显示异常时试用 `Ascii`。`NerdFont` 选中标记需要对应字体 |
| `appearance.colors` | `Colors` | 字符串映射 | `@{}` | 按角色覆盖主题颜色，值使用带引号的 `'#RRGGBB'` |

```powershell
Set-SuperPwshOption @{
    Colors = @{
        ValidCommand = '#A6E3A1'
        InvalidCommand = '#F38BA8'
        SelectionBackground = '#33467C'
    }
}
```

| 用途 | 可用的颜色角色 |
| --- | --- |
| 正文、次要文字、弱化文字、分隔线 | `Text`、`Subtext`、`Muted`、`Rule` |
| 命令、字符串、参数、关键字、运算符 | `Command`、`String`、`Parameter`、`Keyword`、`Operator` |
| 找到或未找到的命令 | `ValidCommand`、`InvalidCommand` |
| 选中文字和背景、历史预测 | `SelectionText`、`SelectionBackground`、`Prediction` |
| 错误、警告、信息 | `Error`、`DiagnosticWarning`、`DiagnosticInfo` |
| 说明和签名 | `Tooltip`、`Signature` |

## 输入和按键

| YAML 字段 | PowerShell 选项 | 类型 | 交互默认值 | 用法 |
| --- | --- | --- | --- | --- |
| `editor.inputMode` | `InputMode` | 枚举 | `Win32` | 使用 Windows 控制台按键事件。需要解码终端转义序列时可试 `VT` |
| `editor.enterBehaviorWhenSelected` | `EnterBehaviorWhenSelected` | 枚举 | `Confirm` | `Confirm` 只填入，`ConfirmAndExecute` 填入并执行，`ExecuteHistoryOnly` 仅对历史候选直接执行。代码操作只修改输入 |
| `editor.liveInsertOnNavigate` | `LiveInsertOnNavigate` | 布尔值 | 开 | 方向键切换候选时预览替换结果，关闭后确认才填入 |
| `editor.autoAppendDirectorySeparator` | `AutoAppendDirectorySeparator` | 布尔值 | 开 | 补全目录时自动补上末尾分隔符 |
| `editor.keyMap` | `KeyMap` | 字符串映射 | `@{}` | 将组合键映射到动作名。完整列表见[编辑与快捷键](editor.md) |

用 `+` 连接修饰键 `Ctrl`、`Shift`、`Alt` 和主键。字母键必须搭配 Ctrl 或 Alt，也可用 `Enter`、`Tab`、`Escape`、`Backspace`、`Delete`、`Space`、`.`、`F1` 到 `F12`、方向键、`Home`、`End`、`PageUp`、`PageDown`。同一组合键只能绑定一次。要停用原快捷键，把它映射到 `Ignore`。

| 功能 | 可绑定的动作名 |
| --- | --- |
| 确认、补全和提示 | `AcceptLine`、`Complete`、`PreviousCompletion`、`Suggest`、`Help`、`History`、`Escape`、`Ignore` |
| 移动和翻页 | `Left`、`Right`、`Up`、`Down`、`PageUp`、`PageDown`、`WordLeft`、`WordRight`、`Home`、`End`、`BufferStart`、`BufferEnd` |
| 选择 | `SelectLeft`、`SelectRight`、`SelectUp`、`SelectDown`、`SelectWordLeft`、`SelectWordRight`、`SelectHome`、`SelectEnd`、`SelectBufferStart`、`SelectBufferEnd` |
| 删除和编辑 | `Backspace`、`Delete`、`DeleteWordLeft`、`DeleteWordRight`、`DeleteToStart`、`DeleteToEnd`、`NewLine`、`Undo`、`Redo`、`CopyOrCancel`、`Cut`、`Paste`、`ExitIfEmpty` |
| 重构和命令帮助 | `CodeActions`、`Rename`、`FormatSelection`、`ExpandAlias`、`CommentHelp`、`CommandHelp`、`Commands`、`ModuleDetails` |
| 代码导航 | `Definition`、`References`、`DocumentSymbols`、`WorkspaceSymbols`、`FoldingRanges`、`CodeLens` |

## 面板

| YAML 字段 | PowerShell 选项 | 类型 | 交互默认值 | 用法 |
| --- | --- | --- | --- | --- |
| `panel.layoutMode` | `LayoutMode` | 枚举 | `SinglePaneSwitch` | 在补全与历史间切换。`StackedSections` 在空间足够时把历史和补全上下排列 |
| `panel.maxRows` | `MaxRows` | 整数 | `8` | 候选正文最多 1–40 行，还受窗口高度约束 |
| `panel.heightPercent` | `HeightPercent` | 整数或 null | `$null` | 指定 1–100 的整数，按窗口高度百分比限制候选行数。留空时使用默认的三分之一算法 |
| `panel.menuWidthPercent` | `MenuWidthPercent` | 整数 | `60` | 宽窗口中左侧候选占可用宽度的百分比，整数 1–99，右侧使用余下空间 |
| `panel.tipRows` | `TipRows` | 整数 | `3` | 普通提示的行数上限，1–40 |
| `panel.expandedTipRows` | `ExpandedTipRows` | 整数 | `8` | 展开提示的行数上限，至少为 `TipRows`，最多 40 |
| `panel.maxColumns` | `MaxColumns` | 整数 | `6` | 每行最多 1–16 列候选 |
| `panel.maxColumnWidth` | `MaxColumnWidth` | 整数 | `36` | 候选列的内容宽度上限，8–120 个终端单元格 |
| `panel.showHeaders` | `ShowPanelHeaders` | 布尔值 | 开 | 显示候选、历史和导航标题 |
| `panel.showHints` | `ShowHints` | 布尔值 | 开 | 显示底部快捷键栏，`Ctrl+\` 在本次会话切换 |
| `panel.showTooltips` | `ShowTooltips` | 布尔值 | 开 | 显示候选说明、悬浮帮助和签名。诊断单独设置 |

候选正文取行数上限、窗口高度限制和剩余空间中的最小值。自定义百分比向下取整，有空间时至少一行。默认按窗口高度的三分之一计算，先限制在 3–40 行。窗口至少 57 列时去掉一列分隔线再分配宽度，左侧至少 32 列，右侧至少 24 列。更窄时上下排列。窗口缩放后会重算行数和翻页步长，`F1` 展开或收起提示。

想让长路径占满一行，可设 `MaxColumns = 1` 并调大 `MaxColumnWidth`。宽窗口里用 `MenuWidthPercent` 调整左右比例，`LayoutMode` 控制历史和候选的关系。见[面板如何排布](editor.md#面板如何排布)。

## 语言服务和提示

| YAML 字段 | PowerShell 选项 | 类型 | 交互默认值 | 用法 |
| --- | --- | --- | --- | --- |
| `lsp.enabled` | `LanguageServerEnabled` | 布尔值 | 开 | 控制 PSES 进程，关闭后保留本地语法着色、补全和本地重构 |
| `lsp.semanticHighlighting` | `SemanticHighlighting` | 布尔值 | 开 | 叠加本地命令和语言服务给出的语义颜色，关闭后保留语法着色 |
| `lsp.documentHighlights` | `DocumentHighlights` | 布尔值 | 开 | 高亮当前输入中与光标处符号相关的位置 |
| `lsp.diagnostics` | `Diagnostics` | 布尔值 | 开 | 显示本地和语言服务的诊断 |
| `lsp.inlineDiagnostics` | `InlineDiagnostics` | 布尔值 | 开 | 在诊断范围后附加简短说明，关闭后仍可看下划线和面板 |
| `lsp.autoSignatureHelp` | `AutoSignatureHelp` | 布尔值 | 开 | 随输入和光标移动自动提示参数，关闭后可用 `F1` 展开查看 |
| `lsp.inlayHints` | `InlayHints` | 布尔值 | 开 | 显示服务器返回的参数名或类型提示 |
| `lsp.inlineValues` | `InlineValues` | 布尔值 | 开 | 有调试暂停帧且服务器支持时显示变量值 |
| `lsp.formatTabSize` | `FormatTabSize` | 整数 | `4` | 格式化的缩进宽度，范围 1–16 |
| `lsp.formatInsertSpaces` | `FormatInsertSpaces` | 布尔值 | 开 | 格式化时用空格缩进，关闭后用制表符 |
| `lsp.blockCommentHelp` | `BlockCommentHelp` | 布尔值 | 开 | `Ctrl+F2` 生成块注释，关闭后生成逐行注释 |
| `lsp.renameParameterAlias` | `RenameParameterAlias` | 布尔值 | 关 | `F3` 重命名函数参数时，向 PSES 请求为旧名添加 `[Alias(...)]` |
| `lsp.hoverDelay` | `HoverDelay` | 整数 | `0` | 悬浮提示延迟 0–10000 毫秒，0 表示不额外等待 |

关闭 `lsp.enabled` 会释放已启动的服务，`Get-SuperPwshStatus` 的 `LanguageServer` 变成 `Disabled`。重新开启后，下一次编辑时按需启动。服务器能返回哪些信息取决于它支持的功能，详见[语言服务](language.md)。

## 补全来源

| YAML 字段 | PowerShell 选项 | 类型 | 交互默认值 | 用法 |
| --- | --- | --- | --- | --- |
| `completion.onlyInstalledCommands` | `OnlyInstalledCommands` | 布尔值 | 开 | 仅为当前会话或 PATH 中存在的命令显示静态候选与参数提示。显式路径按当前目录检查，包装命令只检查入口。设为 false 可查看所有已启用规则。PATH 或 PATHEXT 改变后自动刷新，同目录新装工具可运行 `Clear-SuperPwshCompletionCache`。 |
| `completion.spec` | `SpecCompletion` | 布尔值 | 开 | 启用内置和会话注册的静态命令规则 |
| `completion.builtInSpecs` | `BuiltInSpecs` | 字符串数组 | `@('*')` | 使用全部内置规则。也可指定不重复的名称数组，`@()` 关闭内置规则，保留自定义规则 |
| `completion.history` | `HistoryCompletion` | 布尔值 | 开 | 在候选中加入历史匹配并显示灰色预测。记录方式由 `HistoryMode` 控制 |
| `completion.native` | `NativeCompletion` | 布尔值 | 开 | 请求 PowerShell 的补全结果，关闭时也停用模块的动态适配器 |
| `native.autoLoad` | `AutoLoadNativeCompleters` | 布尔值 | 开 | 允许模块按需加载动态适配器，已注册的 PowerShell 补全器独立工作 |
| `native.adapters` | `NativeAdapters` | 字符串数组 | 常用工具 | 用名称数组选择内置动态适配器，`@('*')` 允许全部 |
| `native.helpCommands` | `NativeHelpCommands` | 字符串数组 | `@()` | 允许读取帮助的命令名数组，名称不带 `.exe` |
| `native.scripts` | `NativeCompletionScripts` | 字符串映射 | `@{}` | 命令名映射到 `.ps1` 路径，名称不能和帮助列表重复。YAML 支持相对路径和 `~/` |
| `native.timeoutMs` | `NativeCompletionTimeoutMs` | 整数 | `1500` | 动态补全超时，100–30000 毫秒 |

交互终端默认允许 `git`、`dotnet`、`winget`、`gh`、`docker`、`ssh`、`taskkill`、`sc`、`schtasks`、`wsl`、`npm`、`pnpm`、`bun`、`cmake`、`gradle`、`android`、`adb`、`emulator`、`avdmanager` 和 `sdkmanager`。外部工具可能读取本地文件或访问网络。请只启用可信程序，详见[动态补全](completion.md)。

## 历史和隐私

| YAML 字段 | PowerShell 选项 | 类型 | 交互默认值 | 用法 |
| --- | --- | --- | --- | --- |
| `history.mode` | `HistoryMode` | 枚举 | `File` | `File` 读取并追加文件，`MemoryOnly` 只保留本次会话，`Disabled` 不再记录 |
| `history.path` | `HistoryPath` | 路径 | `$env:LOCALAPPDATA\SuperPwsh\history.jsonl` | 指向专用的 `.jsonl` 文件，父目录在写入时创建。YAML 支持相对路径和 `~/` |
| `history.maxEntries` | `MaxHistory` | 整数 | `5000` | 内存中保留 1–100000 条命令，磁盘文件不会随之截短 |
| `history.match` | `HistoryMatch` | 枚举 | `Fuzzy` | `Prefix` 仅前缀，`PrefixAndSubstring` 再匹配子串，`Fuzzy` 还允许按顺序跳字匹配 |
| `history.duplicates` | `HistoryDuplicates` | 枚举 | `Consecutive` | `Consecutive` 合并相邻重复，`All` 在内存中保留最新一条同名命令，`None` 保留重复。去重区分大小写 |
| `history.skipCommands` | `SkipCommands` | 字符串数组 | `@()` | 正则表达式数组，匹配后不进入 SuperPwsh 历史 |
| `history.memoryOnlyCommands` | `MemoryOnlyCommands` | 字符串数组 | 敏感词规则 | 正则表达式数组，匹配后只记在内存 |

过滤器对整段命令执行不区分大小写的正则匹配，先跳过，再判断是否只保留在内存。交互默认的敏感词表达式如下。

```text
password|passwd|access.?token|api.?key|secret|asplaintext|bearer\s
```

过滤器可能漏掉敏感内容。处理敏感输入前，运行 `Set-SuperPwshOption @{ HistoryMode = 'Disabled' }`。切换历史模式会清空当前内存列表，切回 `File` 时重新读取 SuperPwsh 的历史文件。已有磁盘记录会保留。首次以文件模式读行时，还会读取可用的 PSReadLine 历史，后续命令只追加到 SuperPwsh 自己的文件。
