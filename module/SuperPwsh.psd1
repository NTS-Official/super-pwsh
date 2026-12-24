@{
    RootModule = 'SuperPwsh.psm1'
    ModuleVersion = '0.1.0'
    GUID = '7c8c7813-6386-4310-8452-f4f80d0c2e27'
    Author = 'SuperPwsh contributors'
    Description = 'Inline PowerShell editor with PSES language services, live completion, semantic highlighting and tooltips for Windows Terminal.'
    PowerShellVersion = '7.6'
    CompatiblePSEditions = @('Core')
    FunctionsToExport = @(
        'Enable-SuperPwsh'
        'Disable-SuperPwsh'
        'Get-SuperPwshOption'
        'Set-SuperPwshOption'
        'Register-SuperPwshSpec'
        'Get-SuperPwshSpec'
        'Unregister-SuperPwshSpec'
        'Get-SuperPwshNativeAdapter'
        'Get-SuperPwshStatus'
        'Restart-SuperPwshLanguageServer'
    )
    CmdletsToExport = @()
    AliasesToExport = @()
    VariablesToExport = @()
    PrivateData = @{
        PSData = @{
            Tags = @('PowerShell', 'Autocomplete', 'Completion', 'ReadLine', 'Terminal', 'Console', 'Windows')
            ReleaseNotes = 'Inline editor with PowerShell Editor Services, history prediction and configurable native completion.'
        }
    }
}
