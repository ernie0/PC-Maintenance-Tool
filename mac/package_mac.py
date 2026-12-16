"""把 `dotnet publish -r osx-*` 的結果包成「電腦維護工具.app」並壓成 zip。

用法：package_mac.py <publish 資料夾> <arm64|x64> <版本> <輸出資料夾> <repo 根目錄>

zip 保留 Unix 權限（主程式在 Mac 解壓後仍可執行）；.app 附 Info.plist 與從 Windows 版
app.ico 轉出的 .icns 圖示。印出 SHA-256，並檢查主程式的 Mach-O 架構與簽章。
"""
import hashlib
import struct
import sys
import zipfile
from pathlib import Path

EXE = "PcMaintenance"
BUNDLE = "電腦維護工具.app"
INFO_PLIST = """<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDevelopmentRegion</key><string>zh_TW</string>
  <key>CFBundleDisplayName</key><string>電腦維護工具</string>
  <key>CFBundleExecutable</key><string>{exe}</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundleIdentifier</key><string>com.ernie0.pcmaintenance</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>CFBundleName</key><string>電腦維護工具</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>{version}</string>
  <key>CFBundleVersion</key><string>{version}</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.utilities</string>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSHumanReadableCopyright</key><string>Copyright (c) 2026 ernie0</string>
</dict>
</plist>
"""

# icns 項目種類對應的像素大小（PNG 內容）
ICNS_TYPES = [(b"icp4", 16), (b"icp5", 32), (b"ic11", 32), (b"ic12", 64), (b"ic07", 128), (b"ic08", 256), (b"ic13", 256)]


def ico_pngs(ico: Path) -> dict:
    data = ico.read_bytes()
    _, _, count = struct.unpack_from("<HHH", data, 0)
    pngs = {}
    for i in range(count):
        w, _, _, _, _, _, size, offset = struct.unpack_from("<BBBBHHII", data, 6 + 16 * i)
        payload = data[offset:offset + size]
        if payload[:4] == b"\x89PNG":
            pngs[w or 256] = payload
    return pngs


def icns(ico: Path) -> bytes:
    pngs = ico_pngs(ico)
    body = b""
    for kind, size in ICNS_TYPES:
        if size in pngs:
            body += kind + struct.pack(">I", len(pngs[size]) + 8) + pngs[size]
    return b"icns" + struct.pack(">I", len(body) + 8) + body


def macho_report(path: Path) -> str:
    data = path.read_bytes()
    magic, cputype, _, _, ncmds, _, _ = struct.unpack_from("<IiiIIII", data, 0)
    if magic != 0xFEEDFACF:
        return f"不是 64 位元 Mach-O（magic {magic:#x}）"
    arch = {0x0100000C: "arm64", 0x01000007: "x86_64"}.get(cputype, hex(cputype))
    offset, signed = 32, False
    for _ in range(ncmds):
        cmd, size = struct.unpack_from("<II", data, offset)
        if cmd == 0x1D:  # LC_CODE_SIGNATURE
            signed = True
        offset += size
    return f"Mach-O {arch}，{'有' if signed else '沒有'}臨時簽章（ad-hoc）"


def main(publish: Path, arch: str, version: str, out: Path, repo: Path) -> None:
    out.mkdir(parents=True, exist_ok=True)
    zip_path = out / f"PcMaintenance-Mac-{version}-{arch}.zip"
    prefix = BUNDLE + "/Contents/"
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as z:
        def add(name: str, data: bytes, mode: int) -> None:
            info = zipfile.ZipInfo(name)
            info.create_system = 3  # Unix，下面的權限才有效
            info.external_attr = (0o100000 | mode) << 16
            info.compress_type = zipfile.ZIP_DEFLATED
            info.flag_bits |= 0x800  # 檔名是 UTF-8（中文 .app 名稱）
            z.writestr(info, data)

        add(prefix + "Info.plist", INFO_PLIST.format(exe=EXE, version=version).encode("utf-8"), 0o644)
        add(prefix + "PkgInfo", b"APPL????", 0o644)
        add(prefix + "Resources/AppIcon.icns", icns(repo / "src/PcMaintenance.App/Assets/app.ico"), 0o644)
        for file in sorted(publish.rglob("*")):
            if file.is_dir() or file.suffix == ".pdb":
                continue
            rel = file.relative_to(publish).as_posix()
            executable = rel in (EXE, "createdump")
            add(prefix + "MacOS/" + rel, file.read_bytes(), 0o755 if executable else 0o644)
        add("請先閱讀.txt", (repo / "mac/README-mac.txt").read_bytes(), 0o644)

    digest = hashlib.sha256(zip_path.read_bytes()).hexdigest().upper()
    (out / (zip_path.name + ".sha256")).write_text(f"{digest}  {zip_path.name}\n", encoding="ascii")
    print(f"{zip_path.name}: {zip_path.stat().st_size / 1e6:.1f} MB  SHA-256 {digest}")
    print("  主程式：", macho_report(publish / EXE))


if __name__ == "__main__":
    main(Path(sys.argv[1]), sys.argv[2], sys.argv[3], Path(sys.argv[4]), Path(sys.argv[5]))
