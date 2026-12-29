from argparse import ArgumentParser
from pathlib import Path
from shutil import which
from threading import Thread, Condition
from time import monotonic
from statistics import quantiles
import pyte
from winpty import Backend, PtyProcess

parser = ArgumentParser()
parser.add_argument('--module', help='Path to the module manifest with PSES. Defaults to the installed SuperPwsh module.')
parser.add_argument('--capture', action='store_true')
args = parser.parse_args()
root = Path(__file__).resolve().parents[1]
module = (root / args.module).resolve(strict=True) if args.module else 'SuperPwsh'
startup = (
    "$ErrorActionPreference='Stop';$global:SuperPwshConfigPath=(Resolve-Path ./resources/examples/super-pwsh.yml).Path;"
    "function global:docker {};function global:deno {};"
    "Import-Module '" + str(module).replace("'", "''") + "';"
    "Set-SuperPwshOption @{HistoryMode='MemoryOnly'; Language='en-US'};"
    "function global:prompt { 'PS demo> ' };function global:Find-SuperExample {param([string]$Target)}"
)
width, height = 104, 28
terminal = PtyProcess.spawn([which('pwsh'), '-NoLogo', '-NoProfile', '-NoExit', '-Command', startup],
    cwd=str(root), backend=Backend.ConPTY, dimensions=(height, width))
screen = pyte.Screen(width, height)
stream = pyte.Stream(screen)
changed = Condition()

def consume():
    try:
        while chunk := terminal.read(32768):
            with changed:
                stream.feed(chunk)
                changed.notify_all()
    except (ConnectionError, EOFError):
        return

def lines():
    return '\n'.join(line.rstrip() for line in screen.display).strip()

def expect(expected, timeout=15):
    with changed:
        if not changed.wait_for(lambda: expected in lines(), timeout):
            raise AssertionError(f'Missing {expected!r}\n{lines()}')

def prompt_rows():
    display = screen.display
    first = max(index for index, row in enumerate(display) if row.startswith('PS demo> '))
    last = max(index for index, row in enumerate(display) if row.strip())
    return range(first, last + 1)

def capture(name):
    if not args.capture:
        return
    from PIL import Image, ImageDraw, ImageFont
    with changed:
        rows = prompt_rows()
        background = '#1e1e2e'
        picture = Image.new('RGB', (width * 12 + 48, len(rows) * 29 + 48), background)
        draw = ImageDraw.Draw(picture)
        font = ImageFont.truetype('CascadiaMono.ttf', 20)
        for row, source in enumerate(rows):
            for column in range(width):
                cell = screen.buffer[source][column]
                point = (24 + column * 12, 24 + row * 29)
                color = '#' + cell.fg if len(cell.fg) == 6 and all(ch in '0123456789abcdef' for ch in cell.fg.lower()) else '#cdd6f4'
                fill = '#' + cell.bg if len(cell.bg) == 6 and all(ch in '0123456789abcdef' for ch in cell.bg.lower()) else background
                if cell.reverse:
                    color, fill = fill, color
                if fill != background:
                    draw.rectangle((*point, point[0]+11, point[1]+28), fill=fill)
                draw.text(point, cell.data, font=font, fill=color)
        folder = root / 'resources' / 'assets'
        folder.mkdir(exist_ok=True)
        picture.save(folder / (name+'.png'))

reader = Thread(target=consume, daemon=True)
reader.start()
try:
    expect('PS demo>')
    expect('^\\ Hints')
    terminal.write('\x1c')
    with changed:
        if not changed.wait_for(lambda: '^\\ Hints' not in lines(), 5):
            raise AssertionError(f'Could not hide shortcut bar\n{lines()}')
    terminal.write("Write-Output 'C:\\demo'\r")
    expect('\nC:\\demo')
    terminal.write('docker compose up --det')
    expect('--detach')
    if '^\\ Hints' in lines():
        raise AssertionError('Bar returned on the next prompt')
    terminal.write('\x1c')
    expect('^\\ Hints')
    expect('PS demo> docker compose up --det')
    terminal.write('\x03')
    terminal.write('taskkill /IM pws')
    expect('pwsh.exe')
    terminal.write('\x03')
    terminal.write('Get-ChildItem -')
    expect('Recurse')
    expect('[-Path')
    with changed:
        display = screen.display
        rows = [display[index] for index in prompt_rows()]
        divider = (width - 1) * 3 // 5
        if not ('Completions' in rows[1][:divider] and '[-Path' in rows[1][divider + 1:]
                and all(row[divider] == '│' for row in rows[1:-2])
                and any('^\\ Hints' in row for row in rows[-2:])):
            raise AssertionError(f'Unexpected menu, signature or shortcut layout\n{lines()}')
    print(lines(),flush=True)
    capture('completion')
    terminal.write('\x03')
    expect('^C')
    terminal.write('Find-SuperEx')
    expect('Find-SuperExample')
    terminal.write('\x03')
    terminal.write('(Get-SuperPwshStatus).LanguageServer\r')
    expect('Ready')
    terminal.write('Get-ChildItem')
    expect('Get-ChildItem [[-Path]')
    terminal.write('\x1bOP')
    expect('[-Depth')
    capture('tooltip')
    print(lines(),flush=True)
    terminal.write('\x03')
    terminal.write('gci\x1bOQ')
    expect('Code Actions')
    expect('Enter Apply')
    expect('PS demo> Get-ChildItem')
    terminal.write('\r\x1a')
    expect('PS demo> gci')
    terminal.write('\x03')
    terminal.write('$before = 1; $before\x1b[D\x1bOR')
    expect('Rename (current input only)')
    expect('Enter Preview')
    terminal.write('after\r')
    expect('PS demo> $after = 1; $after')
    terminal.write('\x1b')
    expect('PS demo> $before = 1; $before')
    terminal.write('\x03gci | select -First 1\x1b[1;2Q')
    expect('PS demo> Get-ChildItem | Select-Object -First 1')
    expect('Enter Apply')
    terminal.write('\r\x1a')
    expect('PS demo> gci | select -First 1')
    terminal.write('\x03function Get-Greeting { param($Name) $Name }\x1b[1;5Q')
    expect('.PARAMETER Name')
    expect('Enter Apply')
    terminal.write('\x1b')
    expect('PS demo> function Get-Greeting { param($Name) $Name }')
    terminal.write('\x03Get-Dat\x1b[20~')
    expect('PowerShell commands (')
    expect('Microsoft.PowerShell.Utility')
    terminal.write('\x1b')
    expect('PS demo> Get-Dat')
    terminal.write('e\x1b[20;2~')
    expect('Module details (')
    expect('Module path')
    terminal.write('\x1b[1;2P')
    expect('Command help (1/')
    terminal.write('\x1b[6~')
    with changed:
        if not changed.wait_for(lambda: 'Command help (' in lines() and 'Command help (1/' not in lines(), 5):
            raise AssertionError(f'PageDown did not advance the help panel\n{lines()}')
    terminal.write('\x1b')
    expect('PS demo> Get-Date')
    terminal.write('\x1b[D\x1bOR')
    expect('No rename available at cursor')
    terminal.write('\x1b')
    terminal.write('\x03')
    terminal.write('Write-Output "alpha-中文"\r')
    expect('\nalpha-中文')
    terminal.write('Write-Output "')
    expect('PS demo> Write-Output "')
    timings = []
    prefix = 'PS demo> Write-Output "'
    for letter in 'abcdefghijklmnopqrstuvwxyz0123456789':
        prefix += letter
        start = monotonic()
        terminal.write(letter)
        expect(prefix)
        timings.append((monotonic()-start)*1000)
    print(f'ConPTY key to screen P95 {quantiles(timings, n=20)[18]:.2f} ms, {len(timings)} keys')
    terminal.write("\x03Set-SuperPwshOption @{AutoSignatureHelp=$false}\r")
    terminal.write("Get-ChildItem -Path ")
    expect("-Path  <String[]>")
    terminal.write("\x1bOP")
    expect("Get-ChildItem [[-Path]")
    terminal.write("\x03Set-SuperPwshOption @{Language='zh-CN'}\r")
    expect('^R 历史')
    terminal.write('deno run --allow-n')
    expect('补全候选')
    expect('--allow-net')
    terminal.write('\x1b[B')
    expect('允许网络访问')
    terminal.write('\x03if (')
    expect('错误 ·')
    with changed:
        row = prompt_rows().start
        if not screen.buffer[row][len('PS demo> if ')].underscore:
            raise AssertionError(f'The diagnostic lost its underline\n{lines()}')
    terminal.write('\x03exit\r')
    reader.join(timeout=10)
    if reader.is_alive():
        raise AssertionError('PowerShell did not exit after the final prompt')
    print('PASS live ConPTY panels, PSES edits, undo, rename, commands, modules, paged help and Chinese diagnostics.')
finally:
    terminal.close(force=True)
