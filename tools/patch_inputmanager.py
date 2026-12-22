#!/usr/bin/env python3
"""
Remap SKALD: Against the Black Priory Windows XInput joystick axes inside
Unity 2020.3 globalgamemanagers (InputManager, ClassID 13) to Android Unity
joystick axis indices so Right Stick and D-Pad work natively under ua_host.
"""
import struct
import sys

# Android Unity Legacy InputManager 0-based joystick axis indices:
#   0 = AXIS_X     (Left Stick X)
#   1 = AXIS_Y     (Left Stick Y, invert=1)
#   2 = AXIS_Z     (Right Stick X)
#   3 = AXIS_RZ    (Right Stick Y, invert=1)
#   4 = AXIS_HAT_X (D-Pad X)
#   5 = AXIS_HAT_Y (D-Pad Y, invert=1 because Android HAT_Y is -1 Up / +1 Down)
AXIS_PATCHES = {
    "Horizontal2": (2, None),
    "Vertical2":   (3, 1),
    "Horizontal3": (4, None),
    "Vertical3":   (5, 1),
}


def read_unity_string(buf: bytes, offset: int) -> tuple[str, int]:
    length = struct.unpack("<i", buf[offset:offset + 4])[0]
    offset += 4
    text = buf[offset:offset + length].decode("utf-8", "ignore")
    offset += length
    if offset % 4:
        offset += 4 - (offset % 4)
    return text, offset


def patch_globalgamemanagers(path: str) -> None:
    buf = bytearray(open(path, "rb").read())
    meta_size, file_size, data_offset, _unk = struct.unpack(">IQQQ", buf[20:48])
    pos = 48
    end = buf.index(b"\x00", pos)
    pos = end + 1 + 4 + 1  # unity version + targetPlatform + enableTypeTree
    type_count = struct.unpack("<i", buf[pos:pos + 4])[0]
    pos += 4

    types: list[int] = []
    for _ in range(type_count):
        class_id = struct.unpack("<i", buf[pos:pos + 4])[0]
        pos += 4
        pos += 1 + 2 + (16 if class_id == 114 else 0) + 16
        types.append(class_id)

    obj_count = struct.unpack("<i", buf[pos:pos + 4])[0]
    pos += 4

    patched_input = False
    patched_time = False

    for _ in range(obj_count):
        if pos % 4:
            pos += 4 - (pos % 4)
        _pid, byte_start, byte_size, type_id = struct.unpack("<qQII", buf[pos:pos + 24])
        pos += 24
        cid = types[type_id]

        if cid == 5 and byte_size >= 12:  # TimeManager
            p = data_offset + byte_start
            fixed_dt, max_dt, time_scale = struct.unpack("<fff", buf[p:p + 12])
            # Cap Maximum Allowed Timestep to 0.034s (~2 FixedUpdate ticks) so a slow
            # tick can never snowball into Unity's default 0.333s (20x) catch-up spiral.
            new_max_dt = 0.034
            if max_dt > new_max_dt:
                struct.pack_into("<f", buf, p + 4, new_max_dt)
                print(
                    f"[patch_inputmanager] TimeManager: fixed={fixed_dt:.6f}, "
                    f"maxTimestep {max_dt:.4f}->{new_max_dt:.4f}, scale={time_scale:.2f}"
                )
            patched_time = True
            continue

        if cid != 13:  # InputManager
            continue

        p = data_offset + byte_start
        axis_count = struct.unpack("<i", buf[p:p + 4])[0]
        p += 4
        patched = 0
        for idx in range(axis_count):
            name, p = read_unity_string(buf, p)
            for _ in range(6):
                _, p = read_unity_string(buf, p)
            p += 12  # gravity, dead, sensitivity
            inv_off = p + 1
            p += 4   # snap, invert, padding
            ax_type, axis, _joy = struct.unpack("<iii", buf[p:p + 12])
            if ax_type == 2 and name in AXIS_PATCHES:
                new_axis, new_inv = AXIS_PATCHES[name]
                old_inv = buf[inv_off]
                struct.pack_into("<i", buf, p + 4, new_axis)
                if new_inv is not None:
                    buf[inv_off] = new_inv
                print(
                    f"[patch_inputmanager] InputManager[{idx}] {name}: "
                    f"axis {axis}->{new_axis}, inv {old_inv}->{buf[inv_off]}"
                )
                patched += 1
            p += 12

        if patched != len(AXIS_PATCHES):
            raise RuntimeError(f"Expected {len(AXIS_PATCHES)} patched axes, got {patched}")
        patched_input = True

    if not patched_input:
        raise RuntimeError("InputManager (ClassID 13) not found in globalgamemanagers")
    if not patched_time:
        raise RuntimeError("TimeManager (ClassID 5) not found in globalgamemanagers")

    with open(path, "wb") as f:
        f.write(buf)


if __name__ == "__main__":
    if len(sys.argv) != 2:
        print(f"Usage: {sys.argv[0]} <path-to-globalgamemanagers>", file=sys.stderr)
        sys.exit(2)
    patch_globalgamemanagers(sys.argv[1])
