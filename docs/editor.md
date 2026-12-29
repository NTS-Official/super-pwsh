# 编辑与快捷键

[返回首页](../README.md) · [配置项](configurations.md) · [语言服务](language.md)

## 从预览到执行

输入 `Get-ChildItem -Re`，按 `↓` 选中一个参数，再用方向键切换。默认会把当前候选临时填到输入框里。按 `Esc` 撤销预览，或按 `Tab` 确认填入。确认后仍可继续编辑，按 `Enter` 才会执行。

有选中项时，`Enter` 默认和确认填入一样。`EnterBehaviorWhenSelected` 可以改变这个行为。想只移动选中框，可以关闭 `LiveInsertOnNavigate`。按键速查表最后一列是改键时使用的动作名。

| 按键 | 操作 | `KeyMap` 动作 |
| --- | --- | --- |
| `Tab` / `Shift+Tab` | 选中或确认候选，反向选择。只有一个可见候选时 `Tab` 可直接填入 | `Complete` / `PreviousCompletion` |
| `↑` / `↓` / `←` / `→` | 在候选网格中移动，未选中时按上下文移动光标或浏览历史 | `Up` / `Down` / `Left` / `Right` |
| `PageUp` / `PageDown` | 按可见行数翻页 | `PageUp` / `PageDown` |
| `Ctrl+Space` | 重新请求当前位置的补全 | `Suggest` |
| `Enter` | 确认候选或提交输入，语法未完整时续行 | `AcceptLine` |
| `F1` | 展开或收起帮助 | `Help` |
| `Shift+F1` | 阅读选中命令或光标所在命令的帮助 | `CommandHelp` |
| `Esc` | 逐次关闭提示、撤销预览、取消选区、收起菜单或清空输入 | `Escape` |
| `Ctrl+R` | 在历史搜索和候选菜单间切换 | `History` |

## 用历史命令接着写

空行按 `↑` 从最近执行的命令开始回看，`↓` 返回较新的命令。已经输入一部分时，按 `Ctrl+R` 搜索，继续键入可缩小范围。按方向键预览，`Tab` 填入，`Esc` 退出搜索。搜索优先显示前缀匹配，再按 `HistoryMatch` 决定是否匹配子串和按顺序出现的字符。

当光标在输入末尾、没有选区和选中候选时，灰色文字会提示最近匹配的单行命令。`→` 接受全部，`Ctrl+→` 接受至下一个空白边界。只想关掉预测和历史候选时，设 `HistoryCompletion = $false`。要控制哪些命令写入磁盘，见[历史和隐私](configurations.md#历史和隐私)。

## 多行编辑与选区

输入 `if (` 后按 `Enter`，编辑器会让你继续输入。需要主动换行时使用 `Ctrl+J`，也可以在支持的终端里用 `Shift+Enter`。在多行文本中，尚未选中候选时，`↑` 和 `↓` 优先在可到达的相邻行间移动。

| 按键 | 操作 | `KeyMap` 动作 |
| --- | --- | --- |
| `Ctrl+J` / `Shift+Enter` | 插入换行 | `NewLine` |
| `Ctrl+←` / `Ctrl+→` | 按词移动 | `WordLeft` / `WordRight` |
| `Home` / `End` | 到本行开头或末尾 | `Home` / `End` |
| `Ctrl+Home` / `Ctrl+End` | 到整段输入开头或末尾，另可用 `Ctrl+A` / `Ctrl+E` | `BufferStart` / `BufferEnd` |
| `Shift+←` / `Shift+→` | 向左或右扩展选区 | `SelectLeft` / `SelectRight` |
| `Shift+↑` / `Shift+↓` | 向上或下扩展选区 | `SelectUp` / `SelectDown` |
| `Ctrl+Shift+←` / `Ctrl+Shift+→` | 按词扩展选区 | `SelectWordLeft` / `SelectWordRight` |
| `Shift+Home` / `Shift+End` | 选到行首或行尾 | `SelectHome` / `SelectEnd` |
| `Ctrl+Shift+Home` / `Ctrl+Shift+End` | 选到整段开头或末尾 | `SelectBufferStart` / `SelectBufferEnd` |
| `Backspace` / `Delete` | 删除前后字符或选区 | `Backspace` / `Delete` |
| `Ctrl+Backspace` / `Ctrl+Delete` | 删除前后一个词，`Ctrl+W` 也可向前删词 | `DeleteWordLeft` / `DeleteWordRight` |
| `Ctrl+U` / `Ctrl+K` | 从光标删到输入开头或末尾 | `DeleteToStart` / `DeleteToEnd` |
| `Ctrl+C` | 有选区时复制，否则取消当前输入 | `CopyOrCancel` |
| `Ctrl+X` / `Ctrl+V` | 剪切选区或粘贴 | `Cut` / `Paste` |
| `Ctrl+Z` / `Ctrl+Y` | 撤销或重做 | `Undo` / `Redo` |
| `Ctrl+D` | 输入为空时提交 `exit` | `ExitIfEmpty` |

## 代码操作和导航

| 按键 | 操作 | `KeyMap` 动作 |
| --- | --- | --- |
| `Ctrl+.` / `F2` | 修复与重构 | `CodeActions` |
| `Shift+F2` | 展开选区或整段输入里的别名 | `ExpandAlias` |
| `Ctrl+F2` | 为光标所在的函数插入注释帮助 | `CommentHelp` |
| `F3` | 重命名 | `Rename` |
| `Shift+F8` | 格式化选区，无选区时格式化整段输入 | `FormatSelection` |
| `F12` / `Shift+F12` | 查定义或引用 | `Definition` / `References` |
| `F4` / `Shift+F4` | 列出当前输入或工作区的符号 | `DocumentSymbols` / `WorkspaceSymbols` |
| `F6` / `F7` | 查看可折叠范围或代码透镜 | `FoldingRanges` / `CodeLens` |
| `F9` / `Shift+F9` | 按前缀查命令或查看模块信息 | `Commands` / `ModuleDetails` |

在帮助和导航面板里用方向键逐项浏览，`PageUp` / `PageDown` 翻页，`Home` / `End` 跳到首尾，`Esc` 关闭。参见[语言服务的用法和示例](language.md)。

## 自定义按键

底部快捷键栏的 `^` 表示 Ctrl，`M-` 表示 Alt，`S-` 表示 Shift。栏内提示会随菜单、键位和可用空间变化。`Ctrl+\` 专门切换提示栏，不能重绑。这个操作会保留补全和诊断。

PowerShell 原有的 PSReadLine 键位不会自动移植。下面把历史搜索也绑到 `Ctrl+G`，增加一个打开修复菜单的组合键，并让 `F2` 不再触发操作。

```powershell
Set-SuperPwshOption @{
    KeyMap = @{
        'Ctrl+G' = 'History'
        'Alt+A' = 'CodeActions'
        'F2' = 'Ignore'
    }
}
```

键名可用 `Enter`、`Tab`、`Escape`、`Backspace`、`Delete`、`Space`、`.`、`F1` 至 `F12`、`PageUp`、`PageDown`、`Left`、`Up`、`Right`、`Down`、`Home`、`End`。字母 A–Z 至少配一个 `Ctrl` 或 `Alt`。修饰键可组合 `Ctrl`、`Shift` 和 `Alt`，同一组合不能重复。输入法或终端先拦截的按键可以换成其他组合。

增加一个键位后，原快捷键仍然有效，除非也把它映射到 `Ignore` 或其他动作。`Set-SuperPwshOption @{ KeyMap = $null }` 只清除自定义键位。

## 面板如何排布

窗口宽度达到 57 列时，候选和提示并排。扣除一列分隔线后，左侧默认占 60%，至少 32 列，右侧至少 24 列。窄窗口按候选、提示、快捷键的顺序上下排列。左侧网格负责选择，右侧显示说明。导航结果会改用整行宽度。

默认取窗口高度的三分之一向下取整，先限制在 3–40 行，再受 `MaxRows` 和剩余空间限制。设置 `HeightPercent` 后改用指定的百分比，`MaxRows` 仍然生效。普通提示默认最多 3 行，`F1` 展开后最多 8 行。输入很长时，编辑器会优先留出输入和光标的位置。

下面的配置同时显示历史和补全。30 行高的窗口允许最多 12 行候选正文，20 行时上限降到 8 行。窗口有 101 列且左右空间充足时，候选占 65 列，分隔线占 1 列，提示占 35 列。

```powershell
Set-SuperPwshOption @{
    LayoutMode = 'StackedSections'
    MaxRows = 12
    HeightPercent = 40
    MenuWidthPercent = 65
    TipRows = 3
    ExpandedTipRows = 10
    MaxColumns = 2
}
```
