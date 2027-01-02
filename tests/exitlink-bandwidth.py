"""Linux integration check: sudo unshare -n python3 tests/exitlink-bandwidth.py"""
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time


def run(*args, **kwargs):
    return subprocess.run(args, text=True, check=True, stdout=subprocess.PIPE, **kwargs).stdout


def pair(ip, mark):
    family = socket.AF_INET6 if ':' in ip else socket.AF_INET
    client = socket.socket(family, socket.SOCK_DGRAM)
    peer = socket.socket(family, socket.SOCK_DGRAM)
    peer.bind((ip, 0))
    client.setsockopt(socket.SOL_SOCKET, socket.SO_MARK, mark)
    client.connect(peer.getsockname())
    peer.connect(client.getsockname())
    client.setblocking(False)
    peer.setblocking(False)
    return client, peer


def exercise():
    # Marked ports on the same IP share a bucket. Other IPs, families and directions are independent.
    flows = {
        'shared': [pair('127.0.0.2', 0x01000000), pair('127.0.0.2', 0x01000000)],
        'other': [pair('127.0.0.3', 0x01000000)],
        'ipv6': [pair('::1', 0x01000000)],
        'legacy-direct': [pair('127.0.0.2', 0x01000001)],
        'unmarked': [pair('127.0.0.2', 0)],
        'unmarked6': [pair('::1', 0)],
    }
    counts = {name: [0, 0] for name in flows}
    data = b'x' * 1200
    start = time.monotonic()
    warmup = 2
    duration = 5
    # 9.6 Mbit/s offered in each direction on each connection. Measure received bytes, not writes.
    for tick in range((warmup + duration) * 1000):
        time.sleep(max(0, start + tick / 1000 - time.monotonic()))
        for name, pairs in flows.items():
            for sockets in pairs:
                for direction in (0, 1):
                    try:
                        sockets[direction].send(data)
                        size = len(sockets[1 - direction].recv(2048))
                    except (PermissionError, BlockingIOError):
                        # A local OUTPUT drop can return EPERM; an INPUT drop leaves the receiver empty.
                        continue
                    if tick >= warmup * 1000:
                        counts[name][direction] += size
    elapsed = time.monotonic() - start - warmup
    for name, totals in counts.items():
        rates = [round(n * 8 / elapsed / 1e6, 2) for n in totals]
        print(name, 'up/down Mbps:', *rates)
        if name in ('unmarked', 'unmarked6', 'legacy-direct'):
            assert min(rates) > 8, rates
        else:
            assert all(4.4 < mbps < 5.1 for mbps in rates), rates


def check_hooks(work):
    deploy = Path(__file__).resolve().parents[1] / 'deploy'
    # Run the real hooks without writing to the host's /run or requiring an installed service user.
    rules = (deploy / 'exitlink.nft').read_text().replace('"exitlink"', str(os.getuid()))
    (work / 'exitlink.nft').write_text(rules)
    hook = (deploy / 'exitlink-qos').read_text().replace('/run/', f'{work}/')
    server = (deploy / 'exitlink-server').read_text().replace('/run/', f'{work}/').replace('cd /opt/exitlink/current', 'cd .')
    server = server.replace('exec ./ExitLink.Web "$@"', 'echo "$Xray__ExternalIpLimitEnabled"')
    invocation = 'a' * 32
    table = f'exitlink_qos_{invocation}'
    env = dict(os.environ, INVOCATION_ID=invocation, EXITLINK_EXTERNAL_QOS='1')

    def manage(action, enabled='1', **kwargs):
        return run('bash', '-c', hook, 'exitlink-qos', action, cwd=work,
                   env=dict(env, EXITLINK_EXTERNAL_QOS=enabled), **kwargs)

    def marking():
        return run('sh', '-c', server, cwd=work, env=env).strip()

    manage('start', enabled='0')
    assert marking() == 'false' and table not in run('nft', 'list', 'tables')
    # If creation fails (name in use), do not tag traffic or delete the pre-existing table.
    run('nft', 'create', 'table', 'inet', table)
    assert 'NOT active' in manage('start', stderr=subprocess.STDOUT)
    assert marking() == 'false'
    manage('stop')
    run('nft', 'delete', 'table', 'inet', table)
    run('nft', 'create', 'table', 'inet', 'unrelated')
    manage('start')
    try:
        assert marking() == 'true'
        run('nft', '-t', 'list', 'table', 'inet', table)
        exercise()
    finally:
        manage('stop')
    assert marking() == 'false' and table not in run('nft', 'list', 'tables')
    run('nft', 'delete', 'table', 'inet', 'unrelated')


if __name__ == '__main__':
    if os.path.samefile('/proc/self/ns/net', '/proc/1/ns/net') or socket.if_nameindex() != [(1, 'lo')]:
        raise SystemExit('Requires an isolated network namespace: sudo unshare -n python3 tests/exitlink-bandwidth.py')
    run('ip', 'link', 'set', 'lo', 'up')
    with tempfile.TemporaryDirectory() as tmp:
        check_hooks(Path(tmp))
