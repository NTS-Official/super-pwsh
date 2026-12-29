[CmdletBinding()]
param([string]$ModulePath = (Get-Module -ListAvailable SuperPwsh | Select-Object -First 1).Path, [string]$Signal)
$ErrorActionPreference='Stop'
if (!$Signal) {
    if (!$ModulePath) { throw 'Install SuperPwsh or pass -ModulePath with a module that includes PSES.' }
    $name = 'super-pwsh-' + [guid]::NewGuid()
    $path = Join-Path $PSScriptRoot "../.tmp/$name.txt"
    $event = [Threading.EventWaitHandle]::new($false, 'ManualReset', $name)
    try {
        $target = (Resolve-Path -LiteralPath $ModulePath).Path
        & wt.exe -w new new-tab --title SuperPwsh-Integration pwsh.exe -NoLogo -NoProfile -File $PSCommandPath -ModulePath $target -Signal $name
        if (!$event.WaitOne(45000)) { throw 'No test result from Windows Terminal.' }
        $report = [IO.File]::ReadAllText($path)
        if (!$report.StartsWith('PASS')) { throw $report }
        $report
    } finally {
        $event.Dispose()
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
    return
}
$event = [Threading.EventWaitHandle]::OpenExisting($Signal)
try {
    if (!$env:WT_SESSION) { throw 'Missing WT_SESSION.' }
    Import-Module PSReadLine
    Import-Module $ModulePath
    Set-SuperPwshOption @{HistoryMode='MemoryOnly'; Language='en-US'}
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
public static class ConsoleSample {
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32.dll")] static extern bool WriteConsoleInputW(IntPtr input, byte[] records, int count, out int written);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern bool ReadConsoleOutputCharacterW(IntPtr output, char[] cells, int count, int coord, out int read);
    static void Type(string value) {
        var entries = new byte[20 * value.Length];
        for(int index=0;index<value.Length;index++) {
            int offset = 20*index;
            entries[offset]=1; entries[offset+4]=1; entries[offset+8]=1;
            entries[offset+10]=(byte)char.ToUpperInvariant(value[index]);
            entries[offset+14]=(byte)value[index];
        }
        if (!WriteConsoleInputW(GetStdHandle(-10),entries,value.Length,out int count) || count!=value.Length)
            throw new InvalidOperationException("Console input unavailable.");
    }
    public static async Task<string> Play() {
        await Task.Delay(450);
        Type("Get-ChildItem -");
        await Task.Delay(7000);
        char[] cells = new char[Console.BufferWidth * Console.BufferHeight];
        bool success=ReadConsoleOutputCharacterW(GetStdHandle(-11),cells,cells.Length,0,out int read);
        Type("\r");
        return success ? new string(cells,0,read).TrimEnd() : "";
    }
}
'@
    [Console]::Clear()
    [Console]::Write('PS demo> ')
    $sample = [ConsoleSample]::Play()
    $line = PSConsoleHostReadLine
    $screen = $sample.GetAwaiter().GetResult()
    $status = (Get-SuperPwshStatus).LanguageServer
    if ($line -cne 'Get-ChildItem -' -or $status -ne 'Ready' -or !$screen.Contains('Recurse') -or !$screen.Contains('[-Path') -or !$screen.Contains('^\ Hints')) {
        throw "Text=$line Server=$status Screen=$screen"
    }
    Disable-SuperPwsh
    $report = "PASS Windows Terminal, $status, inline completion and signature, exact input"
} catch { $report = $_.ToString() }
finally {
    $directory = [IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot '../.tmp'))
    [IO.File]::WriteAllText((Join-Path $directory.FullName "$Signal.txt"),$report)
    $null = $event.Set()
    $event.Dispose()
}
