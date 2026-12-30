"""Opens a test copy of Bar Tab next to the installed one and clicks through it, unseen.

  python docs/real-check/walk.py build
  python docs/real-check/walk.py run <folder for pictures> <step> [<step> ...]

Steps: flyout | click:x,y | wait:seconds | shot:name | clip
The copy is a native build of this repository's files with its own data folder, autostart name and single-instance
name. It runs on a hidden desktop, so it never takes the screen, pointer or focus. With "clip" it runs in a window
station of its own instead, which has its own clipboard but can't draw, so "clip" and "shot" need separate runs.
Every run is a first start: the data folder is removed before and after. "x,y" are pixels in the flyout at 100% scale.
"""
import ctypes as C
import os, pathlib, shutil, struct, subprocess, sys, tempfile, time, zlib
from ctypes import wintypes as W

REPO = pathlib.Path(__file__).resolve().parents[2]
WORK = pathlib.Path(tempfile.gettempdir()) / "bartab-real-check"
NAME = "BarTab real check"
DATA = pathlib.Path(os.environ["APPDATA"]) / NAME
u, k, g = C.WinDLL("user32", use_last_error=True), C.WinDLL("kernel32", use_last_error=True), C.WinDLL("gdi32")
for f in (u.CreateWindowStationW, u.CreateDesktopW, u.FindWindowW, u.GetDC, u.GetClipboardData, k.GlobalLock,
          g.CreateCompatibleDC, g.CreateDIBSection, g.SelectObject):
    f.restype = C.c_void_p
u.PostMessageW.argtypes = [C.c_void_p, W.UINT, C.c_size_t, C.c_ssize_t]


def build():
    shutil.rmtree(WORK, ignore_errors=True)
    for d in ("src", "assets"):
        shutil.copytree(REPO / d, WORK / "repo" / d)
    for f in ("BarTab.csproj", "app.manifest"):
        shutil.copy(REPO / f, WORK / "repo")
    for f, old, new in (("Program.cs", r"Local\ExtraPotions.BarTab", rf"Local\{NAME}"), ("Program.cs", '"BarTab")', f'"{NAME}")'),
                        ("Settings.cs", '"BarTab")', f'"{NAME}")'), ("KeyStore.cs", '"BarTab")', f'"{NAME}")'),
                        ("Controller.cs", 'RunValue = "BarTab"', f'RunValue = "{NAME}"')):
        p = WORK / "repo" / "src" / f
        t = p.read_text(encoding="utf-8-sig")
        assert t.count(old) == 1, f"{f}: {old} found {t.count(old)} times"
        p.write_text(t.replace(old, new), encoding="utf-8")
    env = dict(os.environ, PATH=os.path.expandvars(r"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer;") + os.environ["PATH"])
    subprocess.run(["dotnet", "publish", "-c", "Release", "-o", str(WORK / "exe"), "-nologo", "-v", "q"], cwd=WORK / "repo", env=env, check=True)
    commit = subprocess.run(["git", "describe", "--always", "--dirty"], cwd=REPO, capture_output=True, text=True).stdout.strip()
    (WORK / "commit.txt").write_text(commit)
    print("built", commit)


class StartupInfo(C.Structure):
    _fields_ = [("cb", W.DWORD), ("reserved", W.LPWSTR), ("desktop", W.LPWSTR), ("title", W.LPWSTR)] + \
               [(n, W.DWORD) for n in ("x", "y", "w", "h", "cw", "ch", "fill", "flags")] + \
               [("show", W.WORD), ("cb2", W.WORD), ("reserved2", C.c_void_p), ("stdin", W.HANDLE), ("stdout", W.HANDLE), ("stderr", W.HANDLE)]


class ProcessInfo(C.Structure):
    _fields_ = [("process", W.HANDLE), ("thread", W.HANDLE), ("pid", W.DWORD), ("tid", W.DWORD)]


def start(env, own_clipboard):
    name = C.create_unicode_buffer("WinSta0", 256)
    if own_clipboard:
        station = u.CreateWindowStationW(None, 0, 0x37F, None)
        assert station and u.SetProcessWindowStation(C.c_void_p(station)), C.get_last_error()
        u.GetUserObjectInformationW(C.c_void_p(station), 2, name, 512, None)
    desk = u.CreateDesktopW("walk", None, None, 0, 0x101FF, None)
    assert desk and u.SetThreadDesktop(C.c_void_p(desk)), C.get_last_error()
    si, pi = StartupInfo(), ProcessInfo()
    si.cb, si.desktop = C.sizeof(si), name.value + r"\walk"
    block = C.create_unicode_buffer("\0".join(f"{a}={b}" for a, b in sorted(env.items(), key=lambda x: x[0].upper())) + "\0\0")
    assert k.CreateProcessW(str(WORK / "exe" / "BarTab.exe"), None, None, None, False, 0x400, block, str(WORK), C.byref(si), C.byref(pi)), C.get_last_error()
    return pi


def window(cls, seconds=10):
    end = time.time() + seconds
    while time.time() < end:
        h = u.FindWindowW(cls, None)
        # IsWindowVisible is always false in a window station without a screen, so ask for the window's own flag.
        if h and (cls != "BarTabFlyout" or u.GetWindowLongW(C.c_void_p(h), -16) & 0x10000000):
            return h
        time.sleep(0.05)
    raise SystemExit(f"{cls} did not appear")


def shot(h, path):
    r = W.RECT()
    u.GetClientRect(C.c_void_p(h), C.byref(r))
    w, hh = r.right, r.bottom
    head = struct.pack("<IiiHHIIiiII", 40, w, -hh, 1, 32, 0, 0, 0, 0, 0, 0)
    bits, screen = C.c_void_p(), u.GetDC(None)
    dc = g.CreateCompatibleDC(C.c_void_p(screen))
    bmp = g.CreateDIBSection(C.c_void_p(dc), head, 0, C.byref(bits), None, 0)
    g.SelectObject(C.c_void_p(dc), C.c_void_p(bmp))
    u.PrintWindow(C.c_void_p(h), C.c_void_p(dc), 3)
    raw = C.string_at(bits, w * hh * 4)
    rows = b"".join(b"\0" + bytes(v for x in range(w) for v in (raw[i + x * 4 + 2], raw[i + x * 4 + 1], raw[i + x * 4])) for i in range(0, len(raw), w * 4))
    chunk = lambda t, d: struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d))
    pathlib.Path(path).write_bytes(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, hh, 8, 2, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b""))
    print("picture", path, f"{w}x{hh}")


def clipboard():
    if not u.OpenClipboard(None):
        return "(not available)"
    try:
        h = u.GetClipboardData(13)
        return C.wstring_at(k.GlobalLock(C.c_void_p(h))) if h else "(empty)"
    finally:
        u.CloseClipboard()


def run(folder, steps):
    if "clip" in steps and any(s.startswith("shot") for s in steps):
        raise SystemExit("clip and shot need separate runs")
    os.makedirs(folder, exist_ok=True)
    shutil.rmtree(DATA, ignore_errors=True)
    pi = start(dict(os.environ), "clip" in steps)
    print("version", (WORK / "commit.txt").read_text())
    try:
        main = window("BarTabController")
        for s in steps:
            what, _, arg = s.partition(":")
            if what == "flyout":
                u.PostMessageW(main, 0x8010, 1, 0x202)
                window("BarTabFlyout")
            elif what == "click":
                x, y = map(int, arg.split(","))
                h = window("BarTabFlyout")
                for m, b in ((0x200, 0), (0x201, 1), (0x202, 0)):
                    u.PostMessageW(h, m, b, y << 16 | x)
                time.sleep(0.4)
            elif what == "wait":
                time.sleep(float(arg))
            elif what == "shot":
                shot(window("BarTabFlyout"), os.path.join(folder, arg + ".png"))
            elif what == "clip":
                print(clipboard())
            else:
                raise SystemExit(f"unknown step {s}")
        u.PostMessageW(main, 0x10, 0, 0)
        print("closed by itself:", k.WaitForSingleObject(pi.process, 5000) == 0)
    finally:
        k.TerminateProcess(pi.process, 1)
        k.WaitForSingleObject(pi.process, 5000)
        shutil.rmtree(DATA, ignore_errors=True)


if __name__ == "__main__":
    if sys.argv[1:] == ["build"]:
        build()
    elif len(sys.argv) > 3 and sys.argv[1] == "run":
        run(sys.argv[2], sys.argv[3:])
    else:
        print(__doc__)
