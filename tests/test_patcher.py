"""Exercise the executable against synthetic PE/Go fixtures; no account data."""

import ctypes
import json
import pathlib
import struct
import subprocess
import tempfile
import unittest


PACKAGE = pathlib.Path(__file__).resolve().parents[1]
EXECUTABLE = PACKAGE / "AgyUsagePatcher.exe"
GATE_NAME = (
    "google3/third_party/jetski/cli/backend/backend."
    "(*ServerBackend).handleAuthResult.func1"
)
ERROR_NAME = (
    "google3/third_party/jetski/cli/backend/backend.IneligibilityFromResult"
)
TEXT_OFFSET = 0x400
GATE_ENTRY = 0x120
PATCH_OFFSET = TEXT_OFFSET + GATE_ENTRY + 9
STOCK = bytes.fromhex("80 79 08 00")
PATCHED = bytes.fromhex("48 85 c9 90")


def signature(entry, error_entry=0x300):
    return b"".join(
        [
            bytes.fromhex("48 85 c9 0f 84"),
            struct.pack("<i", 0x280 - (entry + 9)),
            STOCK,
            bytes.fromhex("0f 85"),
            struct.pack("<i", 0x280 - (entry + 19)),
            bytes.fromhex("48 89 c8 90 e8"),
            struct.pack("<i", error_entry - (entry + 28)),
            bytes.fromhex(
                "48 89 84 24 e0 00 00 00 "
                "48 89 9c 24 e8 00 00 00 "
                "48 89 8c 24 f0 00 00 00"
            ),
        ]
    )


def fixture():
    binary = bytearray(0x2400)
    binary[:2] = b"MZ"
    struct.pack_into("<I", binary, 0x3C, 0x80)
    binary[0x80:0x84] = b"PE\0\0"
    struct.pack_into("<HH", binary, 0x84, 0x8664, 2)
    struct.pack_into("<H", binary, 0x94, 0xF0)
    struct.pack_into("<H", binary, 0x98, 0x20B)
    struct.pack_into("<Q", binary, 0x98 + 24, 0x140000000)
    for index, (name, address, offset) in enumerate(
        [(b".text", 0x1000, TEXT_OFFSET), (b".rdata", 0x2000, 0x1400)]
    ):
        struct.pack_into(
            "<8sIIII", binary, 0x188 + index * 40,
            name, 0x1000, address, 0x1000, offset,
        )
    binary[TEXT_OFFSET:0x1400] = b"\xcc" * 0x1000
    gate = signature(GATE_ENTRY)
    binary[TEXT_OFFSET + GATE_ENTRY:TEXT_OFFSET + GATE_ENTRY + len(gate)] = gate
    header = 0x1400
    names = ["internal/abi.fixture", GATE_NAME, ERROR_NAME]
    name_block = b""
    name_offsets = []
    for name in names:
        name_offsets.append(len(name_block))
        name_block += name.encode() + b"\0"
    table_offset = (72 + len(name_block) + 7) & ~7
    binary[header:header + 8] = bytes.fromhex("f1 ff ff ff 00 00 01 08")
    struct.pack_into("<8Q", binary, header + 8, 3, 1, 0, 72, 72, 72, 72, table_offset)
    binary[header + 72:header + 72 + len(name_block)] = name_block
    table = header + table_offset
    for index, entry in enumerate([0, 0x100, 0x300]):
        record_offset = 32 + index * 44
        struct.pack_into("<II", binary, table + index * 8, entry, record_offset)
        struct.pack_into("<II", binary, table + record_offset, entry, name_offsets[index])
    struct.pack_into("<II", binary, table + 24, 0x400, 0)
    return bytes(binary)


class PatcherTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = pathlib.Path(self.temporary.name)
        self.target = self.root / "agy.exe"
        self.original = fixture()
        self.target.write_bytes(self.original)
        self.backups = self.root / "backups"

    def run_patcher(self, action, expected_code=0, extra=()):
        process = subprocess.run(
            [
                str(EXECUTABLE), action, "--json", "--path", str(self.target),
                "--backup-dir", str(self.backups), *extra,
            ],
            capture_output=True, encoding="utf-8-sig", timeout=20,
        )
        self.assertEqual(process.returncode, expected_code, process.stdout + process.stderr)
        result = json.loads(process.stdout)
        return result["targets"][0]

    def test_check_is_read_only(self):
        result = self.run_patcher("--check", 2)
        self.assertEqual(result["status"], "stock")
        self.assertEqual(result["offset"], PATCH_OFFSET)
        self.assertFalse(self.backups.exists())
        self.assertEqual(self.target.read_bytes(), self.original)

    def test_apply_changes_only_gate_and_saves_verified_original(self):
        result = self.run_patcher("--apply")
        self.assertEqual(result["status"], "patched")
        expected = bytearray(self.original)
        expected[PATCH_OFFSET:PATCH_OFFSET + 4] = PATCHED
        self.assertEqual(self.target.read_bytes(), expected)
        self.assertEqual(pathlib.Path(result["backup"]).read_bytes(), self.original)
        self.assertEqual(self.run_patcher("--check")["status"], "already-patched")

    def test_apply_is_idempotent(self):
        self.run_patcher("--apply")
        manifest = next(self.backups.rglob("latest.json"))
        before = manifest.read_bytes()
        self.assertEqual(self.run_patcher("--apply")["status"], "already-patched")
        self.assertEqual(manifest.read_bytes(), before)
        self.assertEqual(len(list(self.backups.rglob("*.bak"))), 1)

    def test_restore_preserves_unrelated_changes_existing_before_apply(self):
        original = bytearray(self.original)
        original[0x1100:0x1104] = b"demo"
        self.target.write_bytes(original)
        self.run_patcher("--apply")
        self.assertEqual(self.run_patcher("--restore")["status"], "restored")
        self.assertEqual(self.target.read_bytes(), original)
        self.assertEqual(self.run_patcher("--restore")["status"], "stock")
        self.run_patcher("--apply")
        self.run_patcher("--restore")
        self.assertEqual(self.target.read_bytes(), original)

    def test_refuses_restore_after_other_file_change(self):
        self.run_patcher("--apply")
        modified = bytearray(self.target.read_bytes())
        modified[0x1100] ^= 1
        self.target.write_bytes(modified)
        self.assertEqual(self.run_patcher("--restore", 1)["status"], "error")
        self.assertEqual(self.target.read_bytes(), modified)

    def test_refuses_corrupt_backup(self):
        result = self.run_patcher("--apply")
        pathlib.Path(result["backup"]).write_bytes(b"corrupt")
        before = self.target.read_bytes()
        self.run_patcher("--restore", 1)
        self.assertEqual(self.target.read_bytes(), before)

    def test_unknown_binary_is_unchanged(self):
        self.target.write_bytes(b"unknown!" * 100)
        self.assertEqual(self.run_patcher("--apply", 3)["status"], "unsupported")
        self.assertFalse(self.backups.exists())
        self.assertEqual(self.target.read_bytes(), b"unknown!" * 100)

    def test_refuses_other_architecture(self):
        modified = bytearray(self.original)
        struct.pack_into("<H", modified, 0x84, 0xAA64)
        self.target.write_bytes(modified)
        self.run_patcher("--apply", 3)
        self.assertEqual(self.target.read_bytes(), modified)

    def test_refuses_wrong_error_call(self):
        modified = bytearray(self.original)
        modified[TEXT_OFFSET + GATE_ENTRY + 24] ^= 1
        self.target.write_bytes(modified)
        self.run_patcher("--apply", 3)
        self.assertEqual(self.target.read_bytes(), modified)

    def test_refuses_branch_targets_that_differ(self):
        modified = bytearray(self.original)
        modified[TEXT_OFFSET + GATE_ENTRY + 15] ^= 1
        self.target.write_bytes(modified)
        self.run_patcher("--apply", 3)

    def test_refuses_signature_in_wrong_function(self):
        self.target.write_bytes(self.original.replace(b"handleAuthResult", b"handleFakeResult"))
        self.run_patcher("--apply", 3)

    def test_refuses_ambiguous_signature(self):
        modified = bytearray(self.original)
        second = signature(0x180)
        modified[TEXT_OFFSET + 0x180:TEXT_OFFSET + 0x180 + len(second)] = second
        self.target.write_bytes(modified)
        self.run_patcher("--apply", 3)

    def test_restore_without_record_leaves_file_unchanged(self):
        modified = bytearray(self.original)
        modified[PATCH_OFFSET:PATCH_OFFSET + 4] = PATCHED
        self.target.write_bytes(modified)
        self.run_patcher("--restore", 1)
        self.assertEqual(self.target.read_bytes(), modified)

    def test_truncated_binary_leaves_file_unchanged(self):
        truncated = self.original[:300]
        self.target.write_bytes(truncated)
        self.run_patcher("--apply", 3)
        self.assertEqual(self.target.read_bytes(), truncated)

    def test_conflicting_actions_are_rejected(self):
        process = subprocess.run(
            [str(EXECUTABLE), "--apply", "--check", "--path", str(self.target)],
            capture_output=True, encoding="utf-8-sig", timeout=20,
        )
        self.assertEqual(process.returncode, 1)
        self.assertEqual(self.target.read_bytes(), self.original)

    def test_interactive_menu_can_select_check(self):
        process = subprocess.run(
            [str(EXECUTABLE), str(self.target)],
            input="2\n", capture_output=True, encoding="utf-8", timeout=20,
        )
        self.assertEqual(process.returncode, 2, process.stdout + process.stderr)
        self.assertIn("Требуется исправление", process.stdout)
        self.assertEqual(self.target.read_bytes(), self.original)

    def test_locked_target_is_not_modified(self):
        create_file = ctypes.windll.kernel32.CreateFileW
        create_file.argtypes = [
            ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32,
            ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_void_p,
        ]
        create_file.restype = ctypes.c_void_p
        close_handle = ctypes.windll.kernel32.CloseHandle
        close_handle.argtypes = [ctypes.c_void_p]
        handle = create_file(str(self.target), 0x80000000, 0, None, 3, 0, None)
        self.assertNotEqual(handle, ctypes.c_void_p(-1).value)
        try:
            result = self.run_patcher("--apply", 1)
            self.assertEqual(result["status"], "error")
            self.assertIn("файл", result["message"])
            self.assertFalse(self.backups.exists())
        finally:
            close_handle(handle)
        self.assertEqual(self.target.read_bytes(), self.original)

    def test_discovers_t3_active_copy(self):
        t3 = self.root / "t3"
        managed = t3 / "tools" / "antigravity-acp" / "win32-x64"
        release_id = "a" * 64
        active = managed / "versions" / release_id / "agy.exe"
        active.parent.mkdir(parents=True)
        active.write_bytes(self.original)
        (managed / "active.json").write_text(json.dumps({"releaseId": release_id}))
        short_path = ctypes.windll.kernel32.GetShortPathNameW
        short_path.argtypes = [ctypes.c_wchar_p, ctypes.c_wchar_p, ctypes.c_uint32]
        short_path.restype = ctypes.c_uint32
        buffer = ctypes.create_unicode_buffer(32768)
        length = short_path(str(t3), buffer, len(buffer))
        self.assertGreater(length, 0)
        self.assertLess(length, len(buffer))
        process = subprocess.run(
            [str(EXECUTABLE), "--check", "--json", "--t3-home", buffer.value],
            capture_output=True, encoding="utf-8-sig", timeout=30,
        )
        result = json.loads(process.stdout)
        # .NET expands Windows 8.3 paths; compare the actual file, not its spelling.
        matches = [
            target for target in result["targets"]
            if target["path"] and pathlib.Path(target["path"]).samefile(active)
        ]
        self.assertEqual(len(matches), 1, result)
        self.assertEqual(matches[0]["status"], "stock")
        self.assertEqual(active.read_bytes(), self.original)


if __name__ == "__main__":
    unittest.main()
