"""Create a Linux archive from a clean dotnet publish directory plus verified Xray."""
import hashlib
import io
import json
import os
import re
import subprocess
import sys
import tarfile
import time
from pathlib import Path


EXECUTABLES = {'ExitLink.Web', 'tools/xray/xray', 'exitlink-server', 'exitlink-cli', 'exitlink-qos', 'install.sh', 'createdump'}


def permissions(info):
    if not (info.isdir() or info.isfile()):
        raise ValueError(f'Unexpected file type: {info.name}')
    if 'data' in Path(info.name).parts or info.name.lower().endswith(('.token', '.db', '.key', '.pem', '.cred', '.sealed', '.pfx', '.elv')):
        raise ValueError(f'Refusing to include private file: {info.name}')
    if Path(info.name).name.lower().startswith('exitlink.accountgateway'):
        raise ValueError(f'Refusing to include the operator gateway: {info.name}')
    info.uid = info.gid = 0
    info.uname = info.gname = 'root'
    info.mode = 0o755 if info.isdir() or info.name.removeprefix('./') in EXECUTABLES else 0o644
    return info


def include_notices(archive, stage):
    assets = json.loads(Path('src/ExitLink.Web/obj/project.assets.json').read_bytes())
    libraries = json.loads((stage / 'ExitLink.Web.deps.json').read_bytes())['libraries']
    for name, entry in libraries.items():
        if entry['type'] == 'project' or (entry['type'] == 'reference' and name.startswith('ExitLink.Commercial.Policy/')):
            continue
        package = name.removeprefix('runtimepack.').lower()
        directory = next((Path(root) / package for root in assets['packageFolders']
                          if (Path(root) / package).is_dir()), None)
        if directory is None:
            raise FileNotFoundError(f'NuGet package not found: {package}')
        for file in directory.iterdir():
            if file.is_file() and file.stem.lower() in ('license', 'third-party-notices', 'notice', 'copying'):
                archive.add(file, f'LICENSES/{package}/{file.name}', filter=permissions)


def release_version():
    """Tag for release builds, otherwise the commit. `exitlink version` and `exitlink update` read it."""
    version = os.environ.get('EXITLINK_VERSION', '')
    if not version and os.environ.get('GITHUB_REF_TYPE') == 'tag':
        version = os.environ.get('GITHUB_REF_NAME', '')
    if not version:
        try:
            version = subprocess.run(['git', 'describe', '--tags', '--always', '--dirty'],
                                     capture_output=True, text=True, check=True).stdout.strip()
        except (OSError, subprocess.CalledProcessError):
            version = 'dev'
    if not re.fullmatch(r'[0-9A-Za-z][0-9A-Za-z._+-]{0,63}', version):
        raise ValueError(f'Invalid version: {version!r}')
    return version


def verify_release_policy(stage):
    # The .NET host must resolve the pinned assembly from the release root on both architectures.
    name = 'ExitLink.Commercial.Policy.dll'
    pin = Path('components', name + '.sha256').read_bytes()
    component = stage / name
    expected = f'{hashlib.sha256(component.read_bytes()).hexdigest()}  {name}\n'.encode()
    if pin != expected or component.with_suffix('.dll.sha256').read_bytes() != pin:
        raise ValueError('Missing or mismatched inventory policy checksum')
    deps = json.loads((stage / 'ExitLink.Web.deps.json').read_bytes())
    target = deps['targets'][deps['runtimeTarget']['name']]
    if not any(lib.startswith('ExitLink.Commercial.Policy/') and name in entry.get('runtime', {})
               for lib, entry in target.items()):
        raise ValueError('Commercial component missing from runtime dependencies')
    if (stage / 'components' / name).exists():
        raise ValueError('Unexpected legacy policy table in release')
    print(f'Included {name}: {expected[:64].decode()}')


def publishable_credential(path):
    # Deliberately opt in, never pick up an operator credential from the publish tree.
    if not path:
        return None
    source = Path(path)
    if (not source.name.endswith('.publishable.elv') or source.is_symlink() or not source.is_file()
            or not 65 <= source.stat().st_size <= 576):
        raise ValueError('Expected an explicitly publishable client credential')
    data = source.read_bytes()
    if not data.startswith(b'ELV1') or not 65 <= len(data) <= 576:
        raise ValueError('Invalid verification credential envelope')
    return data


def bundle(arch, stage, *, output=Path('artifacts')):
    verify_release_policy(stage)
    machine = {'x64': 62, 'arm64': 183}[arch]
    for binary in ['ExitLink.Web', 'tools/xray/xray']:
        with (stage / binary).open('rb') as stream:
            header = stream.read(20)
        if not header.startswith(b'\x7fELF\x02\x01') or int.from_bytes(header[18:20], 'little') != machine:
            raise ValueError(f'Not a Linux {arch} executable: {binary}')

    version = release_version()
    if os.environ.get('EXITLINK_ACCOUNT_CREDENTIAL'):
        raise ValueError('Client archives cannot accept a provider credential')
    credential = publishable_credential(os.environ.get('EXITLINK_PUBLISHABLE_VERIFY_FILE'))
    target = output / f'exitlink-linux-{arch}.tar.gz'
    target.parent.mkdir(parents=True, exist_ok=True)
    with tarfile.open(target, 'w:gz', compresslevel=6) as archive:
        archive.add(stage, '.', filter=permissions)
        if credential is not None:
            info = tarfile.TarInfo('exitlink-account-verify.elv')
            info.size = len(credential)
            info.mode = 0o644  # Intentionally recoverable by the customer, never a privileged token.
            archive.addfile(info, io.BytesIO(credential))
        for file in ['deploy/exitlink.service', 'deploy/exitlink-server', 'deploy/exitlink-cli',
                     'deploy/exitlink-qos', 'deploy/exitlink.nft',
                     'deploy/exitlink-update.socket', 'deploy/exitlink-update@.service', 'install.sh',
                     'LICENSES', 'README.md', 'README.en.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md']:
            archive.add(file, Path(file).name, filter=permissions)
        archive.add('src/ExitLink.Grpc.Xray/Protos', 'LICENSES/Xray-Protos', filter=permissions)
        include_notices(archive, stage)
        content = f'{version}\n'.encode()
        info = tarfile.TarInfo('VERSION')
        info.size, info.mtime = len(content), int(time.time())
        archive.addfile(permissions(info), io.BytesIO(content))
    digest = hashlib.sha256(target.read_bytes()).hexdigest()
    Path(f'{target}.sha256').write_bytes(f'{digest}  {target.name}\n'.encode())
    print(f'{target} ({version}): {digest}')


if __name__ == '__main__':
    bundle(sys.argv[1], Path(sys.argv[2]))
