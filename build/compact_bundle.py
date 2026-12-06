"""Optimize a Windows x64 .NET 10 SDK bundle without changing its extracted files."""
import argparse
from concurrent.futures import ProcessPoolExecutor
from dataclasses import dataclass
from hashlib import sha256
from io import BytesIO
import os
from pathlib import Path
import struct
import tempfile
import zlib

import zopfli.zlib

# Microsoft.NET.HostModel.Bundle, format 6.0. The native host reads the pointer
# immediately before this signature. Deps/runtime JSON must remain directly readable.
SIGNATURE = bytes.fromhex("8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae")
ENTRY = struct.Struct("<qqqB")
LOCATIONS = struct.Struct("<qqqqQ")


def read_string(reader):
    size = 0
    for shift in range(0, 35, 7):
        value = reader.read(1)[0]
        size |= (value & 127) << shift
        if value < 128:
            return reader.read(size).decode("utf-8")
    raise ValueError("Invalid bundle string length")


@dataclass(frozen=True)
class Entry:
    offset: int
    size: int
    compressed: int
    kind: int
    name: str
    record: int

    def stored(self, data):
        return data[self.offset:self.offset + (self.compressed or self.size)]

    def unpack(self, data):
        stored = self.stored(data)
        raw = zlib.decompress(stored, -15) if self.compressed else stored
        if len(raw) != self.size:
            raise ValueError(f"Size mismatch for {self.name}")
        return raw


class Bundle:
    def __init__(self, data):
        pe = struct.unpack_from("<I", data, 60)[0]
        if data[:2] != b"MZ" or data[pe:pe+6] != b"PE\x00\x00\x64\x86":
            raise ValueError("Expected an x64 PE application")
        optional = pe + 24
        if struct.unpack_from("<H", data, optional)[0] != 0x20b:
            raise ValueError("Expected a PE32+ optional header")
        if any(struct.unpack_from("<II", data, optional + 112 + 8 * 4)):
            raise ValueError("Compress the unsigned SDK output before signing")
        self.pointer = data.index(SIGNATURE) - 8
        self.header = struct.unpack_from("<q", data, self.pointer)[0]
        if not 0 < self.pointer < self.header < len(data):
            raise ValueError("Invalid bundle header offset")
        reader = BytesIO(data[self.header:])
        major, minor, count = struct.unpack("<IIi", reader.read(12))
        if (major, minor) != (6, 0) or not 0 < count < 10000:
            raise ValueError("Unsupported SDK bundle layout")
        self.id = read_string(reader)
        self.locations = reader.tell()
        deps, deps_size, config, config_size, flags = LOCATIONS.unpack(reader.read(LOCATIONS.size))
        self.entries = []
        end = self.pointer + 8 + len(SIGNATURE)
        for _ in range(count):
            record = reader.tell()
            offset, size, compressed, kind = ENTRY.unpack(reader.read(ENTRY.size))
            entry = Entry(offset, size, compressed, kind, read_string(reader), record)
            if min(size, compressed) < 0 or offset < end or kind > 5:
                raise ValueError(f"Invalid record for {entry.name}")
            end = offset + (compressed or size)
            if end > self.header:
                raise ValueError(f"Out-of-bounds record for {entry.name}")
            self.entries.append(entry)
        if reader.read(1) or flags != 1:
            raise ValueError("Expected the SDK's extract-all bundle with no trailing data")
        for kind, location, length in ((3, deps, deps_size), (4, config, config_size)):
            entries = [e for e in self.entries if e.kind == kind]
            if len(entries) != 1 or (entries[0].offset, entries[0].size, entries[0].compressed) != (location, length, 0):
                raise ValueError("Invalid SDK JSON location")


def compress(raw):
    # The zlib wrapper adds a two-byte header and a four-byte Adler checksum.
    return zopfli.zlib.compress(raw, numiterations=15)[2:-4]


def optimize(source, destination):
    data = source.read_bytes()
    sdk = Bundle(data)
    prefix = data[:sdk.entries[0].offset]
    header = bytearray(data[sdk.header:])
    destination.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=destination.parent, delete=False) as temp:
        pending = Path(temp.name)
    try:
        with pending.open("wb") as output, ProcessPoolExecutor(max_workers=min(6, os.cpu_count() or 1)) as workers:
            output.write(prefix)
            jobs = {e.name: workers.submit(compress, e.unpack(data)) for e in
                    sorted(sdk.entries, key=lambda e: -e.size) if e.kind not in (3, 4)}
            for entry in sdk.entries:
                payload = entry.stored(data)
                compressed = entry.compressed
                if entry.name in jobs:
                    candidate = jobs.pop(entry.name).result()
                    if len(candidate) < len(payload):
                        payload, compressed = candidate, len(candidate)
                if entry.kind == 1 and not compressed:
                    output.write(bytes(-output.tell() % 4096))
                offset = output.tell()
                output.write(payload)
                ENTRY.pack_into(header, entry.record, offset, entry.size, compressed, entry.kind)
                if entry.kind in (3, 4):
                    struct.pack_into("<q", header, sdk.locations + 16 * (entry.kind - 3), offset)
            pos = output.tell()
            output.write(header)
            output.seek(sdk.pointer)
            output.write(struct.pack("<q", pos))

        optimized = pending.read_bytes()
        check = Bundle(optimized)
        if sdk.id != check.id or len(sdk.entries) != len(check.entries):
            raise ValueError("Bundle identity or file count changed")
        for left, right in zip(sdk.entries, check.entries):
            if (left.name, left.kind, left.unpack(data)) != (right.name, right.kind, right.unpack(optimized)):
                raise ValueError(f"Round-trip mismatch for {left.name}")
        if optimized[:sdk.pointer] != prefix[:sdk.pointer] or optimized[sdk.pointer+8:len(prefix)] != prefix[sdk.pointer+8:]:
            raise ValueError("The native application host was modified")
        if len(optimized) > len(data):
            raise ValueError("Optimized bundle grew")
        os.replace(pending, destination)
        print(f"Verified {len(check.entries)} entries. {len(data):,} -> {len(optimized):,} bytes.")
        print(f"{sha256(optimized).hexdigest()}  {destination.name}")
    finally:
        pending.unlink(missing_ok=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sdk_exe", type=Path)
    parser.add_argument("output_exe", type=Path)
    args = parser.parse_args()
    if args.sdk_exe.resolve() == args.output_exe.resolve():
        parser.error("Use separate SDK input and distribution output paths")
    optimize(args.sdk_exe, args.output_exe)
