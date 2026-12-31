"""Shows two version numbers in the properties of the finished installer: label.py <Setup.exe> <1.1.0> <1.1>.
Velopack insists on three. Only the texts people see are shortened, in place, so nothing in the file moves."""
import struct
import sys

path, long, short = sys.argv[1:]
data = bytearray(open(path, "rb").read())
size = len(data)
for name in ("FileVersion", "ProductVersion"):
    # A version text is stored as: length of the block, length of the value, type 1, name, padding, value.
    key, value, new = (name + "\0").encode("utf-16le"), (long + "\0").encode("utf-16le"), (short + "\0").encode("utf-16le")
    places = []
    at = data.find(key)
    while at >= 0:
        text = (at + len(key) + 3) & ~3
        if struct.unpack_from("<HH", data, at - 4) == (len(long) + 1, 1) and data[text:text + len(value)] == value:
            places.append((at, text))
        at = data.find(key, at + 1)
    if len(places) != 1:
        sys.exit(f"{name} {long} was found {len(places)} times in {path}. Nothing was changed.")
    at, text = places[0]
    data[text:text + len(value)] = new.ljust(len(value), b"\0")
    struct.pack_into("<H", data, at - 4, len(short) + 1)
assert len(data) == size
open(path, "wb").write(data)
print(f"{path} says {short}")
