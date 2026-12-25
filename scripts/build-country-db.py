"""Pack a verified sapics/ip-location-db server-country.csv into the embedded IP index.

Usage: python scripts/build-country-db.py server-country.csv <release-asset-sha256>
See THIRD_PARTY_NOTICES.md for the source and current checksum. No network at build/runtime.
"""
import gzip
import hashlib
import socket
import struct
import sys
from pathlib import Path


def build(source, expected):
    data = source.read_bytes()
    if hashlib.sha256(data).hexdigest() != expected.lower():
        raise ValueError('Unexpected server-country.csv SHA-256')
    # Network byte order allows bytewise binary search. Inclusive ends preserve gaps.
    tables = {socket.AF_INET: bytearray(), socket.AF_INET6: bytearray()}
    ends = {}
    for line in data.splitlines():
        start, end, code = line.split(b',')
        family = socket.AF_INET6 if b':' in start else socket.AF_INET
        low = socket.inet_pton(family, start.decode('ascii'))
        high = socket.inet_pton(family, end.decode('ascii'))
        if low <= ends.get(family, b'') or low > high or len(code) != 2 or not code.isalpha() or not code.isupper():
            raise ValueError(f'Invalid or overlapping country range: {line!r}')
        tables[family].extend(low + high + code)
        ends[family] = high
    if not all(tables.values()):
        raise ValueError('Expected both IPv4 and IPv6 ranges')
    target = Path(__file__).resolve().parents[1] / 'src/ExitLink.Application/IpPool/server-country.gz'
    with target.open('wb') as raw, gzip.GzipFile(filename='', fileobj=raw, mode='wb', mtime=0) as out:
        for table in tables.values():
            out.write(struct.pack('<I', len(table)))
            out.write(table)


if __name__ == '__main__':
    build(Path(sys.argv[1]), sys.argv[2])
