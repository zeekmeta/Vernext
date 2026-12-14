"""生成两种 helper 共用的归档边界样本；只在维护样本时运行，不参与消费者构建。"""
import gzip
import io
import pathlib
import struct
import tarfile
import zipfile

root = pathlib.Path(__file__).resolve().parents[1] / 'sdk/fixtures/archives'
root.mkdir(parents=True, exist_ok=True)


def header(name, size, kind=b'0', mode=0o644):
    entry = tarfile.TarInfo(name)
    entry.size = size
    entry.type = kind
    entry.mode = mode
    return entry.tobuf(format=tarfile.USTAR_FORMAT)


def pax(key, value):
    body = (key + '=' + value + '\n').encode('utf-8')
    count = len(body) + 2
    while len(str(count)) + 1 + len(body) != count:
        count = len(str(count)) + 1 + len(body)
    return str(count).encode() + b' ' + body


def block(name, body, kind=b'0', declared=None, mode=0o644):
    return header(name, len(body) if declared is None else declared, kind, mode) + body + b'\0' * (-len(body) % 512)


def save(name, body):
    (root / name).write_bytes(gzip.compress(body + bytes(1024), mtime=0))


payload = b'bounded payload'
# macOS 目标以完整 bundle 替换。正例及校验和反例都提供主程序，避免缺失入口掩盖校验错误。
bundle = [
    ('Contents/Info.plist', b'<?xml version="1.0"?><plist version="1.0"><dict>'
     b'<key>CFBundleExecutable</key><string>ArchiveTest</string></dict></plist>', 0o644),
    ('Contents/MacOS/ArchiveTest', b'#!/bin/sh\nexit 0\n', 0o755),
]
bundle_tar = b''.join(block(name, data, mode=mode) for name, data, mode in bundle)
bad_tar = bytearray(block('app.txt', payload) + bundle_tar)
# 修改 mtime 字段的最低位，保留原条目头校验和。
bad_tar[146] ^= 1
save('tar-bad-checksum.tar.gz', bad_tar)
save('pax-size.tar.gz', block('PaxHeader', pax('path', '目录/程序.txt') + pax('size', str(len(payload))), b'x') +
     block('placeholder', payload, declared=0) + bundle_tar)
save('gnu-name.tar.gz', block('././@LongLink', ('目录/' + 'long' * 35 + '.txt\0').encode(), b'L') +
     block('placeholder', payload) + bundle_tar)
save('pax-large.tar.gz', block('PaxHeader', pax('comment', 'A' * (8 * 1024 * 1024)), b'x') + block('app.txt', payload))
# 扩展头声明超过预算，正文故意缺失；必须先报告元数据限额，而不是分配后读到 EOF。
save('pax-declared.tar.gz', header('PaxHeader', 2 * 1024 * 1024, b'x'))
save('gnu-declared.tar.gz', header('././@LongLink', 2 * 1024 * 1024, b'L'))
save('pax-total.tar.gz', b''.join(block('PaxHeader', pax('comment', 'A' * 1000000), b'x') + block('f' + str(i), b'x') for i in range(17)))
save('many-headers.tar.gz', b''.join(header('d' + str(i) + '/', 0, b'5') for i in range(7)) + block('app.txt', payload))
save('pax-file-limit.tar.gz', block('PaxHeader', pax('size', '100'), b'x') + header('app.txt', 0))
# size 前的记录在 tar 库中无效，旧预检却继续应用 size，把后面的超限扩展头吞作正文。
hidden = block('PaxHeader2', pax('comment', 'A' * (8 * 1024 * 1024)), b'x') + block('second.txt', payload)
for name, invalid in [('pax-hidden-newline.tar.gz', pax('comment', 'a\nb')),
                      ('pax-hidden-invalid-record.tar.gz', b'12 badfield\n')]:
    save(name, block('PaxHeader1', invalid + pax('size', str(len(hidden))), b'x') +
         block('first.txt', hidden, declared=0))
save('pax-size-reset.tar.gz', block('PaxHeader', pax('size', str(len(payload))), b'x') +
     block('first.txt', payload, declared=0) + block('second.txt', payload) + bundle_tar)

buffer = io.BytesIO()
with zipfile.ZipFile(buffer, 'w', zipfile.ZIP_DEFLATED) as archive:
    for name, data, mode in [('app.txt', payload, 0o644), *bundle]:
        entry = zipfile.ZipInfo(name, date_time=(2026, 1, 1, 0, 0, 0))
        entry.create_system = 3  # 在 Windows 生成 ZIP 时也要声明 Unix 权限。
        entry.external_attr = (0o100000 | mode) << 16
        entry.compress_type = zipfile.ZIP_DEFLATED
        archive.writestr(entry, data)
normal = buffer.getvalue()
end = len(normal) - 22
count, size, offset = struct.unpack_from('<HII', normal, end + 10)
bad_zip = bytearray(normal)
# 本地文件头和中央目录使用相同的错误 CRC，压缩数据保持原样。
bad_crc = struct.unpack_from('<I', normal, offset + 16)[0] ^ 1
struct.pack_into('<I', bad_zip, 14, bad_crc)
struct.pack_into('<I', bad_zip, offset + 16, bad_crc)
(root / 'zip-bad-crc.zip').write_bytes(bad_zip)
locator = struct.pack('<IIQI', 0x07064b50, 0, end, 1)
footer = bytearray(normal[end:])
struct.pack_into('<HHII', footer, 8, 65535, 65535, 0xffffffff, 0xffffffff)


def zip64(extra=b'', declared=None):
    record = struct.pack('<IQHHIIQQQQ', 0x06064b50, 44 + len(extra) if declared is None else declared,
                         45, 45, 0, 0, count, count, size, offset)
    return normal[:end] + record + extra + locator + footer


(root / 'zip64.zip').write_bytes(zip64())
(root / 'zip64-extra.zip').write_bytes(zip64(bytes(32)))
(root / 'zip64-truncated.zip').write_bytes(zip64(bytes(32), declared=44 + 33))
(root / 'zip64-short-record.zip').write_bytes(zip64(declared=43))
(root / 'zip64-overflow-record.zip').write_bytes(zip64(declared=2**64 - 1))
(root / 'zip64-record-gap.zip').write_bytes(zip64(bytes(32), declared=44))
# 大型零填充只压缩存储样本；验收脚本先还原 ZIP 字节，仍以 zip 格式交给 helper。
for name, extra_bytes in [('zip64-extra-limit.zip.gz', 17 * 1024 * 1024),
                          ('zip64-total-limit.zip.gz', 16 * 1024 * 1024),
                          ('zip64-budget-boundary.zip.gz', 16 * 1024 * 1024 - size)]:
    (root / name).write_bytes(gzip.compress(zip64(bytes(extra_bytes)), mtime=0))
oversized = bytearray(normal)
struct.pack_into('<I', oversized, end + 12, 16 * 1024 * 1024 + 1)
(root / 'zip-directory-limit.zip').write_bytes(oversized)
ambiguous = bytearray(normal)
comment = b'PK\x05\x06' + bytes(18) + b'padding'
struct.pack_into('<H', ambiguous, end + 20, len(comment))
(root / 'zip-ambiguous-end.zip').write_bytes(ambiguous + comment)
print('Generated', len(list(root.iterdir())), 'archive fixtures in', root)
