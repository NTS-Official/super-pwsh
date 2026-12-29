# 命令补全

[返回 README](../README.md) · [配置参考](configurations.md) · [编写 JSON 补全规则](specs.md)

在 SuperPwsh 读行界面键入下面的示例，停在给出的前缀或空格处就能看候选。用方向键预览，按 Tab 或 Enter 确认填入。`Ctrl+Space` 可以重新请求补全。

## 候选从哪里来

| 来源 | 提供的内容 |
| --- | --- |
| 静态 JSON 规则 | 外部命令的名称、子命令、选项、固定值和路径提示。规则内的固定候选无需安装或运行对应命令 |
| 原生动态适配器 | Git 分支、npm 脚本、Docker 容器等随环境变化的值，也能调用 CLI 自带的 PowerShell 补全接口 |
| PowerShell 本地补全和语言服务 | 当前会话中的命令、别名、变量、已注册的补全器，以及 PowerShell Editor Services 提供的候选 |

交互终端默认加载全部内置静态规则。运行 `Get-SuperPwshSpec` 查看当前版本的清单，列表会标出规则是否启用，以及来源是内置 `BuiltIn` 还是本会话 `Session`。运行 `Get-SuperPwshNativeAdapter` 查看动态适配器，`Enabled` 只说明当前配置允许它运行，`State` 和 `Executable` 需要在相关补全查询后查看。

## 可以直接试的静态候选

| 输入 | 预期候选 |
| --- | --- |
| `docker compose up --d` · `python -m pip install --up` · `rg --color=al` | `--detach`、`--upgrade`、`always` |
| `bazel build //... --conf` · `buck2 build //... --conf` | `--config`，Buck2 规则也收录了 `-c` |
| `meson setup build --back` · `meson setup build --backend ni` | `--backend`、`ninja` |
| `poetry install --wi` · `pipenv install --de` · `deno run --allow-n` | `--with`、`--dev`、`--allow-net` |
| `sc.exe config Example start= de` | `demand` |
| `clang++ -std=c++2` · `cl /std:c++2` | `c++20`、`c++23` |
| `.\gradlew.bat assembleD` · `adb logcat -b ev` · `android sdk list --all-v` | `assembleDebug`、`events`、`--all-versions` |
| `codex exec --color ne` · `opencode run --format j` | `never`、`json` |
| `claude -p --output-format stream` · `gemini --output-format stream` | `stream-json` |

静态规则随 SuperPwsh 发布，可能与本机安装的 CLI 版本有差异。Codex、Claude、OpenCode 和 Gemini 的规则适用于 PowerShell 命令行，各程序启动后的交互命令由各自处理。`python -m pip` 等入口会复用对应工具的规则。启用 `anyzig` 和 `zig` 两套规则时，如果 `PATH` 中优先解析到 Anyzig 包装程序，`zig` 会给出 Anyzig 的子命令和版本候选。`anyzig master build --su` 和 `anyzig 0.14.1 build-exe -O Rel` 可试出如何按指定版本补全 Zig 命令。

```powershell
Set-SuperPwshOption @{ BuiltInSpecs = @('git', 'cmake') }
Set-SuperPwshOption @{ BuiltInSpecs = @('*') }
```

`BuiltInSpecs = @()` 清空内置规则列表。`SpecCompletion = $false` 会暂停全部静态规则，包括会话中手动注册的规则。再设回 `$true` 就能继续用。需要自定义团队命令时，可以[注册自己的 JSON 规则](specs.md)。

### Windows C/C++ 工具链

在终端输入左列的片段，按 `Tab` 补全当前参数。静态规则不会运行编译器，也不会为你加载 Visual Studio 环境。执行前用 `Get-Command cl, clang, gcc -ErrorAction SilentlyContinue` 查看实际找到的工具。不同版本支持的选项以本机工具为准。

| 输入 | 可选结果 |
| --- | --- |
| `cl /analyze:qu` | `/analyze:quiet` |
| `clang-cl -diagnostics:co` | `column` |
| `clang-cl /clang:-std=c++2` | `c++23`，保留前面的 `/clang:-std=` |
| `clang --target=x86_64-w64-mi` | `x86_64-w64-mingw32` |
| `x86_64-w64-mingw32-clang++ -mwin` | `-mwindows` |
| `i686-w64-mingw32-g++ -Xlinker --subsystem=wi` | `windows` |
| `gcc -mcrtdll=ucrtb` | `ucrtbase` |

`-Xlinker` 只转交紧跟的一个参数。GCC 系列使用 `ld` 规则，Clang 对 `/` 开头的参数使用 `lld-link`，对 `-` 开头的参数使用 `ld.lld`。要传多个链接参数，分别写 `-Xlinker`。带逗号的 `-Wl,` 暂无嵌套补全。若手动缩小了 `completion.builtInSpecs`，请同时保留驱动程序和目标工具，例如 `[clang-cl, clang, lld-link, ld.lld]`。

ZLS 也支持版本前缀。可以试试 `zls --log-level de` 和 `anyzls 0.14.1 --log-level wa`。若希望 `zls` 自动识别包装程序，保留 `zls` 和 `anyzls` 两项规则。

## 动态值和本机环境

默认启用的适配器覆盖 Git、.NET、WinGet、GitHub CLI、Docker、SSH、Windows 本机命令、npm、pnpm、Bun、CMake，以及 Gradle 和部分 Android 工具。下表里的 `<空格>` 表示在该位置键入一个空格。

| 输入 | 候选要求 |
| --- | --- |
| `git switch <空格>` · `git fetch <空格>` | 在 Git 仓库中查询本地和远程跟踪分支、已配置的远程仓库名 |
| `ssh <空格>` | 读取用户 SSH 配置中的主机别名，也支持用 `-F` 选择配置文件 |
| `taskkill /IM <空格>` · `sc.exe query <空格>` · `schtasks /Query /TN <空格>` · `wsl -d <空格>` | 查询本机进程、服务、计划任务和已安装的 WSL 发行版。`taskkill /PID` 补全进程 ID |
| `npm run <空格>` · `pnpm run <空格>` · `bun run <空格>` | 从当前目录向上找最近的 `package.json`，读取 `scripts` 里的脚本名 |
| `cmake --preset <空格>` · `cmake -G <空格>` | 读取当前目录的 CMake 预设，或查询已安装 CMake 支持的生成器 |
| `docker compose up <空格>` · `docker exec <空格>` | 查询 Compose 服务、正在运行的容器。需要可用的 Docker 环境 |
| `.\gradlew <空格>` · `gradle <空格>` | 读取 Gradle 项目脚本中的字面声明和包装程序路径。补全时不会执行 Gradle 项目脚本，插件运行时创建的任务可能缺失 |
| `adb -s <空格>` · `emulator -avd <空格>` · `sdkmanager --uninstall <空格>` | 读取已运行的本机 ADB 服务中的设备、本地 AVD、本机已安装的 SDK 包 |

适配器按需查找可执行文件或受支持的本地包装脚本。查询可能访问本地配置、仓库、服务或网络。只启用你信任的工具，尤其要留意当前会话会从 `PATH` 解析到哪一个同名程序。适配器通常要求使用普通命令名和单行字面参数，`.\gradlew` 是支持的路径例外。插入变量表达式、使用重定向或切换到注册表等非文件系统位置会跳过部分动态查询。

### 启用或关闭适配器

```powershell
Set-SuperPwshOption @{ NativeAdapters = @('git', 'cmake', 'npm') }
Get-SuperPwshNativeAdapter | Where-Object Enabled
```

显式设置 `NativeAdapters` 会替换内置适配器列表。可以把内置清单里的命令名加进列表，`@('*')` 会启用清单里的全部适配器，`@()` 会清空内置适配器。单独配置的帮助解析和脚本仍可使用。用 `AutoLoadNativeCompleters = $false` 关闭 SuperPwsh 的全部动态适配器，此时 PowerShell 已注册的补全器仍能工作。`NativeCompletion = $false` 同时关闭 SuperPwsh 编辑器中的 PowerShell 本地补全和动态适配器。要保存这些设置，把配置放进 [`$PROFILE` 的安装区块之后](configurations.md)。

### 按需读取帮助或加载自定义脚本

`NativeHelpCommands` 和 `NativeCompletionScripts` 默认留空。下面的例子显式允许三个程序的帮助查询，并可选用自己的 kubectl 补全脚本。

```powershell
Set-SuperPwshOption @{
    NativeHelpCommands = @('ninja', 'cmake', 'uv')
    NativeCompletionTimeoutMs = 1500
}

# 文件准备好后再运行这一段。
Set-SuperPwshOption @{
    NativeCompletionScripts = @{ kubectl = "$HOME/.pwsh/completions/__kubectl.ps1" }
}
```

帮助解析按 `--help`、`-h`、`/?` 的顺序尝试，跟进帮助里已列出的子命令，提取能识别的子命令、选项和固定值。解析失败时仍可使用静态候选。不同程序可能会用其他方式解释这些参数，开启前先确认它的用法。一个命令可同时用内置适配器和帮助解析。

脚本要用绝对 `.ps1` 路径，并通过 `Register-ArgumentCompleter -Native -CommandName kubectl` 注册相应的补全器。脚本优先于 SuperPwsh 同名内置适配器，会在独立 pwsh 进程中以当前用户权限执行。PowerShell 会优先使用当前会话中按命令名注册的补全器，包括返回空列表的补全器。帮助列表和脚本映射中使用命令名，省略 `.exe`，两处不能同时使用同一个名字。

## 查不到候选时

```powershell
Get-SuperPwshStatus
Get-SuperPwshSpec | Where-Object Name -eq git
Get-SuperPwshNativeAdapter | Where-Object Name -eq git
Get-Command git -All
Clear-SuperPwshCompletionCache
```

`NotLoaded` 表示还没加载，可先输入一个能触发查询的示例。`Missing` 表示会话找不到该命令。`QueryFailed` 表示本次查询失败，换个参数或目录就能重新尝试。`Failed` 或 `TimedOut` 会缓存，本次会话里修好程序或脚本以后可清除缓存重试。适配器查询超时默认 1500 毫秒，可设为 100 到 30000 毫秒。已有另一个全局 PowerShell 原生后备补全器时，SuperPwsh 不会覆盖它。

Git 引用、Docker、进程和 ADB 查询缓存 2 秒，服务、计划任务和 WSL 发行版缓存 30 秒，CMake 生成器缓存 5 分钟。项目文件按路径、修改时间和大小识别变化，帮助页按程序路径、修改时间和子命令缓存。`Clear-SuperPwshCompletionCache` 清的是动态适配器缓存和加载状态。编辑了自定义规则文件时，用 `Register-SuperPwshSpec -Force` 重新读入。
