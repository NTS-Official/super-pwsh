# 编写 JSON 补全规则

[返回 README](../README.md) · [命令补全](completion.md) · [开发与验证](development.md)

静态规则描述一个外部命令的结构。键入命令时，SuperPwsh 用规则补全子命令、选项和固定值。规则是 JSON 数据，可以先写规则、预览候选，再安装实际命令。需要 Git 分支或本机进程等实时数据时，使用[动态补全](completion.md#动态值和本机环境)。

## 试用随附示例

在包含 `resources/` 的仓库根目录或发布包目录运行下面的命令。也可以把 [`teamctl.json`](../resources/examples/teamctl.json) 下载到自己的配置目录，再传入文件路径。

```powershell
Register-SuperPwshSpec -Path .\resources\examples\teamctl.json
Get-SuperPwshSpec | Where-Object Name -eq teamctl
```

键入 `teamctl build --pro` 会看到 `--profile`，键入 `teamctl build --profile rel` 会看到 `release` 和 `release candidate`。`teamctl build --config=.` 可以补配置文件路径。`teamctl build --target ` 允许 PowerShell 已注册的补全器给出动态候选，示例 JSON 没有附带补全脚本。

规则注册在当前模块会话。编辑文件后加 `-Force` 重新载入。同名内置规则或已注册规则默认会拒绝覆盖，用 `-Force` 可以在当前会话替换它。移除这份会话规则后，如果同名内置规则在 `BuiltInSpecs` 中启用，就会恢复内置规则。`Set-SuperPwshOption -Reset` 会重置选项，保留当前会话注册的规则。

```powershell
Register-SuperPwshSpec -Path .\resources\examples\teamctl.json -Force
Unregister-SuperPwshSpec -Name teamctl
```

也可用 `Register-SuperPwshSpec -Spec` 传入含这些字段的 PowerShell 哈希表。要在新窗口自动注册，把注册命令放到 `$PROFILE` 里 SuperPwsh 安装区块之后，并用文件的绝对路径。

## 完整例子

将下面内容保存为 `shipctl.json`，用 `Register-SuperPwshSpec -Path .\shipctl.json` 注册。键入 `shipctl.cmd p --pro` 可补 `--profile`，键入 `shipctl publish release --format j` 可补 `json`。用过 `-p` 或 `--profile` 后，两个拼法都不会再次出现在这次补全里。

```json
{
  "version": 1,
  "name": "shipctl",
  "aliases": ["shipctl.cmd"],
  "description": "Publish team artifacts",
  "descriptions": { "zh-CN": "发布团队构建产物" },
  "options": [
    {
      "name": "--profile",
      "aliases": ["-p"],
      "choices": ["local", "staging"],
      "global": true,
      "repeatable": false
    }
  ],
  "subcommands": [
    {
      "name": "publish",
      "aliases": ["p"],
      "positionals": [
        { "choices": ["debug", "release", "release candidate"] },
        { "value": "path", "repeatable": true }
      ],
      "options": [
        { "name": "--format", "choices": ["json", "text"] },
        { "name": "--config=", "value": "path" },
        { "name": "--dry-run", "excludes": ["--apply"] },
        { "name": "--apply" }
      ]
    }
  ]
}
```

例如先键入 `shipctl publish --dry-run --a`，候选里不会出现 `--apply`。再单独试 `shipctl publish rel`，选择 `release candidate` 时会自动加引号。选好第一个位置参数后，后续位置可以继续补路径。这些字段只影响补全候选，执行时仍由 CLI 检查参数是否合法。

## v1 字段参考

根对象必须包含 `version: 1` 和 `name`。根对象和每个子命令都能放以下命令字段。`description` 和 `descriptions` 也可用于选项及位置参数，优先取当前语言的说明，缺失或为空白时依次回退到 `en-US` 和 `description`。

| 字段 | 取值与用法 |
| --- | --- |
| `name` · `aliases` | 命令名称必填。`aliases` 为可选的字符串数组，用来列出可识别的其他拼法，也可列 `shipctl.cmd` 等包装命令名称 |
| `description` · `descriptions` | 简短说明字符串和按语言标签组织的说明对象，例如 `{"zh-CN":"发布","en-US":"Publish"}` |
| `subcommands` · `options` · `positionals` | 分别是子命令、命名选项、按顺序排列的位置参数数组 |
| `argument` | 命令节点的位置参数回退方式。设为 `path` 可补路径，设为 `native` 交给 PowerShell 补全。某个位置单独定义了 `value` 或 `choices` 时会优先用它 |
| `showPathsOnEmpty` | 默认 `true`。当前命令明确把第一个位置设为路径时，可设为 `false`，在该位置为空时暂时隐藏文件和目录。键入路径前缀或用 `--` 结束选项后仍会补路径 |
| `stopAtPositional` | 默认 `false`。设为 `true` 后，读到第一个位置参数就停止补全本层选项，适合后面跟另一条命令的入口 |
| `ignoreCase` | 仅根对象，默认 `false`。设为 `true` 后，子命令、选项和固定值的匹配忽略大小写。规则的根命令名始终按不区分大小写的方式查找 |
| `executableOnly` | 仅根对象，默认 `false`。设为 `true` 后，输入名必须带 `.exe` 才会应用规则，例如规则名 `sc` 用于 `sc.exe` |

选项对象必须有 `name`。没写 `value` 或非空 `choices` 时，它是一个不带值的开关。

| 字段 | 取值与用法 |
| --- | --- |
| `name` · `aliases` | 常用拼法有 `--profile`、`-p`、`/IM`。末尾加 `=` 或 `:` 可把值接在同一个参数里，例如 `--config=文件` 或 `/Target:值`。`start=` 这种字母开头的拼法也支持把值放在下一个词，例如 `sc.exe config Example start= demand` |
| `choices` | 非空字符串数组，例如 `["debug", "release candidate"]`。按前缀补固定值，必要时自动加引号。与 `value` 二选一 |
| `value` | `path` 向 PowerShell 请求文件和目录候选。`text` 表示自由文本，`native` 留给动态补全。`text` 和 `native` 都不会由 JSON 规则生成固定值，也不会注册补全器 |
| `joined` | 默认 `false`。设为 `true` 可识别无分隔符的连写值，例如 `-IC:\include`。选项此时必须定义 `value` 或 `choices` |
| `global` | 默认 `false`。设为 `true` 后子命令也能用这个选项，子命令可以自己定义同名拼法 |
| `repeatable` | 选项默认 `true`。设为 `false` 时，输入过该选项后，它的各个拼法都会从候选中隐藏 |
| `excludes` | 当前作用域中的其他选项拼法数组，包括继承的全局选项。一方已使用，另一方就从候选里隐藏 |

位置参数对象使用相同的 `value` 或 `choices`，省略 `name`。位置参数的 `repeatable` 默认 `false`，仅最后一个位置可开启，供后续位置使用。`--` 结束选项识别，后面继续按位置参数补全。

字段名区分大小写，使用上表的 camelCase 写法。未知字段、重复属性和重复拼法会被拒绝。命令名和命令别名以 ASCII 字母或数字开头，可以包含 `-`、`_`、`.`、`+`，最长 80 个字符。子命令和它的别名还可带 `/` 前缀。子命令最多嵌套 8 层，单份 JSON 文本最多 262144 个字符，会话中最多注册 256 套规则。

## 给内置规则补内容

规则放在 `src/Resources/spec/`，随程序集发布。每个命令、选项和位置参数都要填写 `description` 及 `descriptions` 中的 `zh-CN` 和 `en-US`。先参考现有同类规则，把确认过的命令拼法和固定值写进去，再补一条输入和期望候选的用例。通用外部命令放 `tests/SpecExamples.json`，Agent CLI 放 `tests/AgentExamples.json`，Android 和 Gradle 放 `tests/MobileExamples.json`。比如 `{"line":"cargo build --rel","expected":"--release"}`。

从仓库根目录用 PowerShell 运行 `Test-Phase1A.ps1`。脚本会构建测试程序集，检查这三组静态用例、内置规则覆盖和中英文说明。修改 Gradle 和 Android 的动态值时也可运行 `Test-Mobile.ps1`。其他动态适配器或帮助解析的测试见[开发文档](development.md)。

```powershell
.\tests\Test-Phase1A.ps1
.\tests\Test-Mobile.ps1
```
