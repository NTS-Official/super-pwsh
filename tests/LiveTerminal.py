from argparse import ArgumentParser
from pathlib import Path
from shutil import which
from threading import Thread, Condition
from time import monotonic
from statistics import quantiles
import pyte
from winpty import Backend, PtyProcess

parser = ArgumentParser()
parser.add_argument('--module', default='.artifacts/live/SuperPwsh/SuperPwsh.psd1')
parser.add_argument('--capture', action='store_true')
args = parser.parse_args()
root = Path(__file__).resolve().parents[1]
module = (root / args.module).resolve(strict=True)
startup = (
    "$ErrorActionPreference='Stop';Import-Module '" + str(module).replace("'", "''") + "';"
    "Set-SuperPwshOption @{HistoryMode='MemoryOnly'};"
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

def capture(name):
    if not args.capture:
        return
    from PIL import Image, ImageDraw, ImageFont
    with changed:
        rows = len(lines().splitlines())
        background = '#1e1e2e'
        picture = Image.new('RGB', (width * 12 + 48, rows * 29 + 48), background)
        draw = ImageDraw.Draw(picture)
        font = ImageFont.truetype('CascadiaMono.ttf', 20)
        for row in range(rows):
            for column in range(width):
                cell = screen.buffer[row][column]
                point = (24 + column * 12, 24 + row * 29)
                color = '#' + cell.fg if len(cell.fg) == 6 and all(ch in '0123456789abcdef' for ch in cell.fg.lower()) else '#cdd6f4'
                if len(cell.bg) == 6 and all(ch in '0123456789abcdef' for ch in cell.bg.lower()):
                    draw.rectangle((*point, point[0]+12, point[1]+29), fill='#'+cell.bg)
                draw.text(point, cell.data, font=font, fill=color)
        folder = root / 'docs'
        folder.mkdir(exist_ok=True)
        picture.save(folder / (name+'.png'))

Thread(target=consume, daemon=True).start()
try:
    expect('PS demo>')
    terminal.write('Get-ChildItem -')
    expect('Recurse')
    expect('[-Path')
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
    terminal.write('\x03exit\r')
    print('PASS live ConPTY completion, PSES status, prompt and session function.')
finally:
    terminal.close(force=True)
