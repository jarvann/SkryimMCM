#!/usr/bin/env python3
"""Dump records of a Skyrim SE plugin field by field (hex and a text guess), with no third-party modules.

Used to copy the layout of the game's own records (QUST, DIAL, INFO, DLBR, PACK...) before SkyLink's plugin writer writes them,
and to check what it wrote.

    python3 -I scripts/record-dump.py PLUGIN --type PACK [--edid REGEX] [--formid 0001A2B3] [--limit 5] [--children]
    python3 -I scripts/record-dump.py PLUGIN --seq        # the quests a SEQ file would list (start game enabled)

--children also prints a DIAL's INFO records (they sit in the topic's child group). Record form IDs are as in the file (the top
byte is the master index).
"""
import re
import struct
import sys
import zlib


def fields(data):
    out, p, big = [], 0, None
    while p + 6 <= len(data):
        t = data[p:p + 4].decode('latin1')
        size = struct.unpack_from('<H', data, p + 4)[0]
        p += 6
        if big is not None:
            size, big = big, None
        value = data[p:p + size]
        p += size
        if t == 'XXXX':
            big = struct.unpack_from('<I', value)[0]
            continue
        out.append((t, value))
    return out


def walk(buf, start, end, depth=0):
    """Yields (type, flags, formid, data, group-path) for every record, descending into groups."""
    p = start
    while p + 24 <= end:
        t = buf[p:p + 4].decode('latin1')
        size = struct.unpack_from('<I', buf, p + 4)[0]
        if t == 'GRUP':
            label = buf[p + 8:p + 12]
            gtype = struct.unpack_from('<i', buf, p + 12)[0]
            yield ('GRUP', gtype, struct.unpack_from('<I', label)[0], None, depth)
            yield from walk(buf, p + 24, p + size, depth + 1)
            p += size
            continue
        flags, formid = struct.unpack_from('<II', buf, p + 8)
        data = buf[p + 24:p + 24 + size]
        if flags & 0x40000:
            data = zlib.decompress(data[4:])
        yield (t, flags, formid, data, depth)
        p += 24 + size


def text(v):
    s = v.rstrip(b'\0')
    if s and all(32 <= c < 127 for c in s):
        return ' "' + s.decode('latin1') + '"'
    return ''


def show(t, flags, formid, data, depth):
    edid = next((v for k, v in fields(data) if k == 'EDID'), b'').rstrip(b'\0').decode('latin1')
    print(f"{'  ' * depth}{t} {formid:08X} flags={flags:X} {edid}")
    for k, v in fields(data):
        hx = v[:64].hex(' ')
        more = '...' if len(v) > 64 else ''
        print(f"{'  ' * depth}  {k}({len(v)}) {hx}{more}{text(v)}")


def main():
    args = sys.argv[1:]
    if not args:
        print(__doc__)
        return
    path = args[0]
    opt = {}
    i = 1
    while i < len(args):
        a = args[i]
        if a in ('--children', '--seq'):
            opt[a] = True
            i += 1
        else:
            opt[a] = args[i + 1]
            i += 2
    buf = open(path, 'rb').read()
    tes4size = struct.unpack_from('<I', buf, 4)[0]
    masters = [v.rstrip(b'\0').decode('latin1') for k, v in fields(buf[24:24 + tes4size]) if k == 'MAST']
    if '--seq' in opt:
        for t, flags, formid, data, depth in walk(buf, 24 + tes4size, len(buf)):
            if t != 'QUST' or (formid >> 24) != len(masters):
                continue
            f = dict(fields(data))
            qf = struct.unpack_from('<H', f.get('DNAM', b'\0\0'))[0]
            if qf & 1:
                print(f"{formid:08X} flags={qf:04X} {f.get('EDID', b'').rstrip(bytes(1)).decode('latin1')}")
        return
    want_type = opt.get('--type')
    edid_re = re.compile(opt['--edid'], re.I) if '--edid' in opt else None
    want_id = int(opt['--formid'], 16) if '--formid' in opt else None
    limit = int(opt.get('--limit', '5'))
    shown = 0
    in_children = None
    for t, flags, formid, data, depth in walk(buf, 24 + tes4size, len(buf)):
        if t == 'GRUP':
            # Group type 7: a topic's INFO records; label is the topic's form ID.
            in_children = formid if (flags == 7 and '--children' in opt and formid in printed_topics) else None
            continue
        if in_children is not None and t == 'INFO':
            show(t, flags, formid, data, depth)
            continue
        if want_type and t != want_type:
            continue
        if want_id is not None and formid != want_id:
            continue
        if edid_re:
            edid = next((v for k, v in fields(data) if k == 'EDID'), b'').decode('latin1')
            if not edid_re.search(edid):
                continue
        if shown >= limit:
            break
        show(t, flags, formid, data, depth)
        printed_topics.add(formid)
        shown += 1


printed_topics = set()

if __name__ == '__main__':
    main()
