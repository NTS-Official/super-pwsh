# 源码导览

[返回首页](../README.md) · [构建和测试](development.md)

从 [模块入口](../resources/module/SuperPwsh.psm1) 开始读。导入时它加载程序集、读取 YAML，并按启动设置接管 `PSConsoleHostReadLine`。`Disable-SuperPwsh` 恢复先前的读行器。

```mermaid
flowchart LR
    P[PowerShell 模块] --> S[EditorSession]
    S --> R[Reader]
    R --> E[LineEditor]
    R --> H[LineHints]
    H --> C[本地与外部命令补全]
    H --> L[LanguageService]
    L <-->|JSON-RPC| B[PSES 子进程]
```

| 要改什么 | 从哪里看 |
| --- | --- |
| 新增用户设置 | [EditorOptions](../src/Editor/EditorOptions.fs) 定义默认值和范围，[YamlConfiguration](../src/Hosting/YamlConfiguration.fs) 映射 YAML。同步更新[模板](../resources/examples/super-pwsh.yml)、[手册](configurations.md) 和 [配置测试](../tests/Test-Configuration.ps1) |
| 命令参数 | [内置 JSON](../src/Resources/spec) 经 SpecCatalog 校验，SpecRegistry 选择启用项和自定义规则，SpecCompletion 决定候选和替换范围。详见[规则格式](specs.md) |
| 编辑和按键 | [LineEditor](../src/Editor/LineEditor.fs) 维护输入、选区和菜单，[KeyBindings](../src/Editor/KeyBindings.fs) 处理键位映射 |
| 语言服务 | [LanguageService](../src/Language/LanguageService.fs) 按输入版本发送请求，[LanguageNavigation](../src/Language/LanguageNavigation.fs) 生成跳转项，[LanguageActions](../src/Language/LanguageActions.fs) 校验编辑范围并生成预览 |
| 界面文字 | [中英文目录](../src/Resources/i18n) 的键和格式占位符保持一致，构建时由 [MergeLocalization](../src/Localization/MergeLocalization.fsx) 检查 |

F# 文件按 [SuperPwsh.fsproj](../SuperPwsh.fsproj) 中的顺序编译。添加源码时放在依赖项之后、调用方之前。规则和语言目录作为资源嵌入程序集，修改后需重新构建并用新进程验证。
