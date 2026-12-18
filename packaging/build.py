"""Build from the clean Angular output and a fresh self-contained publish directory."""
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import urllib.request
from pathlib import Path, PureWindowsPath
from xml.etree import ElementTree

root = Path(__file__).resolve().parents[1]
os.chdir(root)
version = ElementTree.parse('server/XenoBoard.csproj').findtext('.//Version')
rid = sys.argv[1]
if rid not in ('win-x64', 'linux-x64'):
    raise SystemExit('Choose win-x64 or linux-x64')
out = root / 'dist' / ('v' + version)
out.mkdir(parents=True, exist_ok=True)


def digest(path):
    with path.open('rb') as file:
        return hashlib.file_digest(file, 'sha256').hexdigest()


def publish(app):
    subprocess.run(['dotnet', 'publish', 'server', '-c', 'Release', '-r', rid,
                    '--self-contained', '-p:DesktopBuild=true', '-o', app], check=True)
    config = json.loads((app / 'XenoBoard.runtimeconfig.json').read_text())
    nuget = Path(os.getenv('NUGET_PACKAGES', Path.home() / '.nuget/packages'))
    for dep in config['runtimeOptions']['includedFrameworks']:
        package = nuget / (dep['name'].lower() + '.runtime.' + rid) / dep['version']
        for file in package.iterdir():
            if file.name.upper() in ('LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT'):
                shutil.copy(file, app / (dep['name'] + '-' + file.name))
    shutil.copy('client/dist/client/3rdpartylicenses.txt', app)
    if not (app / 'wwwroot/index.html').is_file():
        raise RuntimeError('Build the Angular frontend before packaging')
    allowed = re.compile(r'XenoBoard(?:\.exe|\.(?:runtimeconfig|deps|staticwebassets\.endpoints)\.json)?'
                         r'|createdump|[a-zA-Z0-9._+-]+\.(?:so|dll|exe)|3rdpartylicenses\.txt'
                         r'|Microsoft\.(?:NETCore|AspNetCore)\.App-(?:LICENSE|THIRD-PARTY-NOTICES)\.[Tt][Xx][Tt]'
                         r'|wwwroot/(?:index\.html|main-[\w-]+\.js|styles-[\w-]+\.css|media/[\w.-]+\.woff2?)(?:\.br|\.gz)?')
    for path in app.rglob('*'):
        if path.is_symlink() or not path.is_dir() and not allowed.fullmatch(path.relative_to(app).as_posix()):
            raise RuntimeError('Unexpected publish file: ' + str(path))


def windows(work):
    app = work / 'payload'
    publish(app)
    archive = out / 'XenoBoard-Portable-win-x64.zip'
    shutil.make_archive(str(archive.with_suffix('')), 'zip', app)
    shutil.copy('desktop/xenoboard.ico', work)
    shutil.copy('packaging/installer.nsi', work)
    # Never recursively delete a user-selected directory on uninstall.
    with (work / 'remove.nsh').open('w') as script:
        for path in sorted(app.rglob('*'), reverse=True):
            action = 'Delete' if path.is_file() else 'RMDir'
            script.write(f'{action} "$INSTDIR\\{PureWindowsPath(path.relative_to(app))}"\n')
    compiler = shutil.which('makensis') or r'C:\Program Files (x86)\NSIS\makensis.exe'
    flag = '/' if os.name == 'nt' else '-'
    subprocess.run([compiler, flag+'V2', flag+'DVERSION='+version, 'installer.nsi'], cwd=work, check=True)
    setup = out / 'XenoBoard-Setup-x64.exe'
    shutil.copy(work / setup.name, setup)
    return [archive, setup]


def linux(work):
    folder = work / 'XenoBoard'
    publish(folder / 'app')
    shutil.copy('packaging/AppRun', folder / 'AppRun')
    shutil.copy('packaging/xenoboard.desktop', folder)
    shutil.copy('desktop/xenoboard.svg', folder)
    (folder / 'XenoBoard').symlink_to('AppRun')
    (folder / '.DirIcon').symlink_to('xenoboard.svg')
    archive = out / 'XenoBoard-linux-x64.tar.gz'
    with tarfile.open(archive, 'w:gz', compresslevel=6) as tar:
        def anonymous(info):
            info.uid = info.gid = 0
            info.uname = info.gname = ''
            return info
        tar.add(folder, arcname=folder.name, filter=anonymous)
    image = work / 'XenoBoard-x86_64.AppImage'
    urllib.request.urlretrieve('https://github.com/AppImage/type2-runtime/releases/download/20251108/runtime-x86_64', image)
    if digest(image) != '2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d':
        raise RuntimeError('AppImage runtime checksum mismatch')
    filesystem = work / 'payload.squashfs'
    subprocess.run(['mksquashfs', folder, filesystem, '-noappend',
                    '-all-root', '-no-xattrs', '-comp', 'zstd', '-quiet', '-no-progress'], check=True)
    with image.open('ab') as output, filesystem.open('rb') as source:
        shutil.copyfileobj(source, output)
    image.chmod(0o755)
    shutil.copy(image, out)
    return [archive, out / image.name]


with tempfile.TemporaryDirectory() as tmp:
    packages = (windows if rid == 'win-x64' else linux)(Path(tmp))
    (out / ('SHA256SUMS-' + rid + '.txt')).write_text(
        ''.join(f'{digest(path)}  {path.name}\n' for path in packages), newline='\n')
