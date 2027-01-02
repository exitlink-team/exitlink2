"""Run: sudo unshare -n python3 -I tests/exitlink-tc.py /path/to/ExitLink.Web (Linux, Python 3.12+)."""
from contextlib import contextmanager
import json
import os
import tempfile
from pathlib import Path
import socket
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
MARK = '0x01000000'


def run(*args, data=None):
    return subprocess.run(args, text=True, check=True, stdout=subprocess.PIPE, input=data).stdout


def queues():
    return json.loads(run('tc', '-j', 'qdisc', 'show'))


@contextmanager
def peer():
    if os.path.samefile('/proc/self/ns/net','/proc/1/ns/net') or socket.if_nameindex() != [(1, 'lo')]:
        raise SystemExit('requires unshare -n')
    proc = subprocess.Popen(['unshare', '-n', 'sh', '-c', 'echo ready; exec sleep 90'], stdout=subprocess.PIPE)
    try:
        assert proc.stdout.readline() == b'ready\n'
        run('ip', 'link', 'add', 'lab0', 'type', 'veth', 'peer', 'name', 'lab1', 'netns', str(proc.pid))
        run('ip', 'address', 'add', '192.0.2.1/24', 'dev', 'lab0')
        run('ip', 'link', 'set', 'dev', 'lab0', 'up')
        for ip in ('192.0.2.2', '192.0.2.3', '192.0.2.4'):
            run('nsenter', '-t', str(proc.pid), '-n', 'ip', 'address', 'add', ip+'/24', 'dev', 'lab1')
        run('nsenter', '-t', str(proc.pid), '-n', 'ip', 'link', 'set', 'dev', 'lab1', 'up')
        run('ip', '-6', 'address', 'add', '2001:db8::1/64', 'dev', 'lab0', 'nodad')
        run('nsenter', '-t', str(proc.pid), '-n', 'ip', '-6', 'address', 'add', '2001:db8::2/64', 'dev', 'lab1', 'nodad')
        with open(f'/proc/{proc.pid}/ns/net','rb') as remote, open('/proc/self/ns/net','rb') as local:
            def pair(ip, marked=True, tcp=False):
                kind = socket.SOCK_STREAM if tcp else socket.SOCK_DGRAM
                family = socket.AF_INET6 if ':' in ip else socket.AF_INET
                client = socket.socket(family, kind)
                if marked:
                    client.setsockopt(socket.SOL_SOCKET, socket.SO_MARK, int(MARK, 16))
                os.setns(remote.fileno(), os.CLONE_NEWNET)
                try:
                    server = socket.socket(family, kind)
                    server.bind((ip, 0))
                    if tcp:
                        server.listen()
                finally:
                    os.setns(local.fileno(), os.CLONE_NEWNET)
                client.settimeout(3)
                client.connect(server.getsockname())
                if tcp:
                    listener = server
                    server, _ = listener.accept()
                    listener.close()
                else:
                    server.connect(client.getsockname())
                    client.send(b'warmup')
                    server.settimeout(2)
                    assert server.recv(64) == b'warmup'
                for s in (client, server):
                    s.setblocking(False)
                return client, server
            yield pair
    finally:
        proc.terminate()
        proc.wait(timeout=5)


def measure(groups, tcp=False):
    data = bytes(16384 if tcp else 1200)
    counts = {name: [0, 0] for name in groups}
    start = time.monotonic()
    # Drive each UDP connection at 9.6 Mbit/s each way. Count only received data.
    try:
        for tick in range(8000):
            time.sleep(max(0, start+tick/1000-time.monotonic()))
            for name, pairs in groups.items():
                for pair in pairs:
                    for direction in (0,1):
                        try:
                            pair[direction].send(data)
                        except (BlockingIOError,PermissionError):
                            pass
                        try:
                            while size := len(pair[1-direction].recv(65536)):
                                if tick >= 3000:
                                    counts[name][direction] += size
                        except BlockingIOError:
                            pass
        elapsed = time.monotonic()-start-3
        rates = {k:[round(n*8/elapsed/1e6,2) for n in v] for k,v in counts.items()}
        print('TCP' if tcp else 'UDP', 'up/down Mbps:', rates, flush=True)
        for name, (up,down) in rates.items():
            if name == 'unmarked':
                assert min(up,down)>8, rates
            else:
                assert (3.8 if tcp else 4.3)<min(up,down) and max(up,down)<5.15, rates
    finally:
        for pairs in groups.values():
            for pair in pairs:
                for s in pair:
                    s.close()


def wait_for(worker, count):
    for _ in range(100):
        assert worker.poll() is None, worker.returncode
        if sum(q['kind']=='cake' for q in queues()) == count * 2:
            return
        time.sleep(.1)
    raise AssertionError(f'expected {count} pairs of queues')


@contextmanager
def controller(invocation, path):
    worker = subprocess.Popen([sys.argv[1], '--tc-worker', invocation, str(path)])
    try:
        yield worker
    finally:
        worker.terminate()
        assert worker.wait(timeout=15) == 0


def main():
    with peer() as pair, tempfile.TemporaryDirectory() as directory:
        invocation = 'a'*32
        table = 'exitlink_qos_' + invocation
        rules = (ROOT/'deploy/exitlink.nft').read_text().replace('exitlink_qos',table).replace('"exitlink"',str(os.getuid()))
        run('nft','-f','-',data=rules)
        path = Path(directory)/'tc-targets'
        first, second, ipv6 = '192.0.2.2', '192.0.2.3', '2001:db8::2'
        # One unreachable address must not block the routable addresses after it.
        path.write_text(f'198.51.100.1\n{first}\n{first}\n{second}\n{ipv6}\n')
        with controller(invocation, path) as worker:
            wait_for(worker, 3)
            measure({'shared':[pair(first),pair(first)],'separate':[pair(second)],'ipv6':[pair(ipv6)],
                     'unmarked':[pair(first,False)],'nft-fallback':[pair('192.0.2.4')]})
            for q in queues():
                if q['kind']=='cake':
                    assert 'Sent 0 bytes' not in run('tc','-s','qdisc','show','dev',q['dev'])
            path.write_text(first+'\n')
            wait_for(worker, 1)
            measure({'shared':[pair(first,tcp=True),pair(first,tcp=True)]}, True)
            path.write_text('')
            wait_for(worker, 0)
            path.write_text(second+'\n')
            wait_for(worker, 1)
        assert not any(q['kind'] in ('cake','clsact') for q in queues())
        assert 'eltc' not in run('ip','link','show')
        assert 'elements' not in run('nft','list','set','inet',table,'tc4')
        measure({'restored':[pair(second)]})
        run('tc','qdisc','add','dev','lab0','clsact')
        with controller(invocation, path) as worker:
            time.sleep(1)
            wait_for(worker, 0)
        assert any(q['kind']=='clsact' for q in queues())
        print('TC update, rollback and existing clsact protection verified')


if __name__ == '__main__':
    main()
