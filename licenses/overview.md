# Licenses and third-party notices

SuperPwsh uses the [BSD 3-Clause license](../LICENSE).

## Upstream projects

| Project | License | Use in SuperPwsh |
| --- | --- | --- |
| Notch-FGJ/PSAutocomplete 0.1.0 | [MIT](LICENSE.PSAutocomplete) | Editor, native adapters, specifications and tests. SuperPwsh adds language services, inline presentation, history integration, adapter controls and installation tooling. |
| JackScott7/PS7-Completion at `70fa1408ec2c020f74dd9f5b0026b0397e611c74` | [MIT](LICENSE.PS7-Completion) | Command and option tables. The lazy loading design also draws on daxian-dbw/PSNativeToolCompletion. Neither completion module is required at runtime. |
| PowerShell/PowerShellEditorServices 4.7.0 | [MIT](LICENSE.PowerShellEditorServices) | The installer downloads the language service separately. Its `LICENSE`, `NOTICE.txt` and bundled PowerShell modules stay in the installed module's `PSES/` directory. |

## Packaged dependencies

| Package | Version | License | Copyright or authors |
| --- | --- | --- | --- |
| FSharp.Core | Bundled with the build SDK | [MIT](LICENSE.MIT) | © Microsoft Corporation. All rights reserved. |
| System.IO.Pipelines | 11.0.0 | [MIT](LICENSE.MIT) | © Microsoft Corporation. All rights reserved. |
| System.Text.Encodings.Web | 11.0.1 | [MIT](LICENSE.MIT) | © Microsoft Corporation. All rights reserved. |
| System.Text.Json | 11.0.1 | [MIT](LICENSE.MIT) | © Microsoft Corporation. All rights reserved. |
| YamlDotNet | 18.1.2 | [MIT](LICENSE.MIT) | Copyright (c) Antoine Aubry and contributors |
