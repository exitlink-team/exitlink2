"""Linux integration check: sudo unshare -n python3 tests/exitlink-bandwidth.py"""
import os
from pathlib import Path
import socket
import subprocess
import time


def run(*args, stdin=None):
    return subprocess.run(args, input=stdin, text=True, check=True, stdout=subprocess.PIPE).stdout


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
    # Same landing IP, different ports; independent IPv4 and IPv6 IPs; direct exit across destinations.
    flows = {
        'shared': [pair('127.0.0.2', 0x01000000), pair('127.0.0.2', 0x01000000)],
        'other': [pair('127.0.0.3', 0x01000000)],
        'ipv6': [pair('::1', 0x01000000)],
        'direct': [pair('127.0.0.2', 0x01000001), pair('::1', 0x01000001)],
        'unmarked': [pair('127.0.0.2', 0)],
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
        if name == 'unmarked':
            assert min(rates) > 8, rates
        else:
            assert all(4.4 < mbps < 5.1 for mbps in rates), rates


if __name__ == '__main__':
    if os.path.samefile('/proc/self/ns/net', '/proc/1/ns/net') or socket.if_nameindex() != [(1, 'lo')]:
        raise SystemExit('Requires an isolated network namespace: sudo unshare -n python3 tests/exitlink-bandwidth.py')
    run('ip', 'link', 'set', 'lo', 'up')
    rules = (Path(__file__).resolve().parents[1] / 'deploy/exitlink.nft').read_text()
    rules = rules.replace('"exitlink"', str(os.getuid()))
    run('nft', '--check', '-f', '-', stdin=rules)
    run('nft', '-f', '-', stdin=rules)
    try:
        exercise()
    finally:
        run('nft', 'delete', 'table', 'inet', 'exitlink_qos')
