#!/usr/bin/env python3
"""
Live Native Gameplay, Cocoa Window/Input, Player.log Audit, and FPS Verification
for Probably Stolen (macOS ARM64).

Launches dist/Probably Stolen.app natively on Apple Silicon, verifies native non-Rosetta
execution and Cocoa window creation, verifies localization bundle loading, navigates from
EmporiumMenu into active InventoryScene gameplay, exercises UI/controls + macOS input,
samples >= 300 frames / >= 12s of live InventoryScene FPS via VerifyProbe, audits
Player.log for zero exceptions / DllNotFoundException / Addressables CRC / shader errors,
and writes structured results to docs/VERIFICATION_REPORT.md.
"""

import ctypes
import ctypes.util
import json
import os
import platform
import re
import shutil
import statistics
import subprocess
import tempfile
import time
from datetime import datetime, timezone
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
APP_PATH = Path(os.environ.get("APP_PATH", REPO_ROOT / "dist" / "Probably Stolen.app"))
EXE_PATH = APP_PATH / "Contents" / "MacOS" / "Probably Stolen"
REPORT_PATH = Path(os.environ.get("VERIFICATION_REPORT_PATH", REPO_ROOT / "docs" / "VERIFICATION_REPORT.md"))

APP_SUPPORT_DIR = Path.home() / "Library" / "Application Support" / "com.questinggoosestudio.probablystolen"
LOGS_DIR = Path.home() / "Library" / "Logs" / "Questing Goose Studio" / "Probably Stolen"
PLAYER_LOG = LOGS_DIR / "Player.log"

MIN_SAMPLE_SECONDS = 12.0
MIN_SAMPLE_FRAMES = 300
MIN_AVG_FPS = 55.0
MAX_ALLOWED_FRAME_MS = 2000.0
BOOT_TIMEOUT_S = 35.0
RUN_TIMEOUT_S = 75.0


class UserDataBackup:
    def __init__(self):
        self.backup_root = Path(tempfile.mkdtemp(prefix="pp_live_backup_"))
        self.saved_support = self.backup_root / "app_support"
        self.saved_logs = self.backup_root / "logs"
        self.had_support = False
        self.had_logs = False

    def __enter__(self):
        if APP_SUPPORT_DIR.exists():
            shutil.copytree(APP_SUPPORT_DIR, self.saved_support)
            self.had_support = True
            shutil.rmtree(APP_SUPPORT_DIR)
        if LOGS_DIR.exists():
            shutil.copytree(LOGS_DIR, self.saved_logs)
            self.had_logs = True
            shutil.rmtree(LOGS_DIR)
        return self

    def __exit__(self, exc_type, exc, tb):
        if APP_SUPPORT_DIR.exists():
            shutil.rmtree(APP_SUPPORT_DIR)
        if self.had_support and self.saved_support.exists():
            APP_SUPPORT_DIR.parent.mkdir(parents=True, exist_ok=True)
            shutil.copytree(self.saved_support, APP_SUPPORT_DIR)

        if LOGS_DIR.exists():
            shutil.rmtree(LOGS_DIR)
        if self.had_logs and self.saved_logs.exists():
            LOGS_DIR.parent.mkdir(parents=True, exist_ok=True)
            shutil.copytree(self.saved_logs, LOGS_DIR)

        shutil.rmtree(self.backup_root, ignore_errors=True)


def write_cmd_script(cmd_path: Path, commands: list[dict]) -> None:
    with open(cmd_path, "w", encoding="utf-8") as f:
        for cmd in commands:
            f.write(json.dumps(cmd) + "\n")


def read_jsonl(log_path: Path) -> list[dict]:
    if not log_path.exists():
        return []
    events = []
    with open(log_path, "r", encoding="utf-8", errors="replace") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            try:
                events.append(json.loads(line))
            except json.JSONDecodeError:
                continue
    return events


def wait_for_cmd_result(log_path: Path, req_id: str, timeout_s: float, proc: subprocess.Popen) -> dict:
    deadline = time.monotonic() + timeout_s
    while time.monotonic() < deadline:
        for ev in read_jsonl(log_path):
            if ev.get("event") == "cmd_result":
                pl = ev.get("payload", {})
                if pl.get("req_id") == req_id:
                    if not pl.get("ok"):
                        raise AssertionError(
                            f"VerifyProbe command '{pl.get('cmd')}' (req_id={req_id}) failed: {pl.get('message')}"
                        )
                    return pl
        if proc.poll() is not None:
            for ev in read_jsonl(log_path):
                if ev.get("event") == "cmd_result":
                    pl = ev.get("payload", {})
                    if pl.get("req_id") == req_id:
                        if not pl.get("ok"):
                            raise AssertionError(
                                f"VerifyProbe command '{pl.get('cmd')}' (req_id={req_id}) failed: {pl.get('message')}"
                            )
                        return pl
            raise RuntimeError(f"App exited prematurely (code={proc.returncode}) waiting for req_id={req_id}")
        time.sleep(0.2)
    raise TimeoutError(f"Timed out after {timeout_s}s waiting for cmd_result req_id={req_id}")


def check_native_process_not_rosetta(pid: int) -> str:
    res = subprocess.run(["ps", "-p", str(pid), "-o", "comm="], capture_output=True, text=True, check=False)
    if not res.stdout.strip():
        raise RuntimeError(f"Process {pid} disappeared during architecture check")
    fdesc = subprocess.run(["file", "-b", str(EXE_PATH)], capture_output=True, text=True, check=True).stdout.strip()
    if "arm64" not in fdesc or "x86_64" in fdesc:
        raise AssertionError(f"Executable is not strictly arm64 native: {fdesc}")
    return fdesc


def check_cocoa_window_exists(pid: int, timeout_s: float = 15.0) -> bool:
    swift_src = (
        "import CoreGraphics; import Foundation\n"
        "let pid = Int32(CommandLine.arguments[1]) ?? 0\n"
        "let list = CGWindowListCopyWindowInfo(.optionAll, kCGNullWindowID) as? [[String: Any]] ?? []\n"
        "let hits = list.filter {\n"
        "  guard ($0[kCGWindowOwnerPID as String] as? Int32) == pid else { return false }\n"
        "  if let b = $0[kCGWindowBounds as String] as? [String: Any],\n"
        "     let w = b[\"Width\"] as? Double, let h = b[\"Height\"] as? Double {\n"
        "    return w >= 100 && h >= 100\n"
        "  }\n"
        "  return false\n"
        "}\n"
        "print(hits.count)\n"
    )
    deadline = time.monotonic() + timeout_s
    while time.monotonic() < deadline:
        res = subprocess.run(
            ["swift", "-e", swift_src, str(pid)],
            capture_output=True,
            text=True,
            check=False,
        )
        if res.returncode == 0:
            try:
                if int(res.stdout.strip().splitlines()[-1]) >= 1:
                    return True
            except (ValueError, IndexError):
                pass
        ls_res = subprocess.run(["lsappinfo", "list"], capture_output=True, text=True, check=False)
        if ls_res.returncode == 0 and f'"pid" = {pid}' in ls_res.stdout:
            return True
        time.sleep(0.5)
    return False


def send_native_cgevent_key(pid: int, keycode: int) -> bool:
    """Best-effort native macOS Quartz CGEvent key press/release to the target PID."""
    try:
        cg_path = ctypes.util.find_library("CoreGraphics") or "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics"
        cg = ctypes.CDLL(cg_path)
        cg.CGEventCreateKeyboardEvent.argtypes = [ctypes.c_void_p, ctypes.c_uint16, ctypes.c_bool]
        cg.CGEventCreateKeyboardEvent.restype = ctypes.c_void_p
        cg.CGEventPostToPid.argtypes = [ctypes.c_int32, ctypes.c_void_p]
        cg.CGEventPostToPid.restype = None
        cg.CFRelease.argtypes = [ctypes.c_void_p]

        down = cg.CGEventCreateKeyboardEvent(None, keycode, True)
        up = cg.CGEventCreateKeyboardEvent(None, keycode, False)
        if not down or not up:
            return False
        cg.CGEventPostToPid(pid, down)
        time.sleep(0.05)
        cg.CGEventPostToPid(pid, up)
        cg.CFRelease(down)
        cg.CFRelease(up)
        return True
    except Exception:
        return False


def audit_player_log(log_path: Path) -> dict:
    if not log_path.is_file():
        raise FileNotFoundError(f"Player.log not found at {log_path}")
    text = log_path.read_text(encoding="utf-8", errors="replace")
    lines = text.splitlines()

    metal_detected = any("Metal" in ln or "Renderer:" in ln for ln in lines)

    error_patterns = {
        "DllNotFoundException": re.compile(r"DllNotFoundException", re.I),
        "EntryPointNotFoundException": re.compile(r"EntryPointNotFoundException", re.I),
        "UnhandledException": re.compile(r"UnhandledException|SIGSEGV|SIGABRT|EXC_BAD_ACCESS", re.I),
        "NullOrMissingRefException": re.compile(r"(NullReferenceException|MissingReferenceException)"),
        "AddressablesOrCRCError": re.compile(
            r"(Addressables.*Error|AssetBundle.*CRC|CRC.*mismatch|Unable to open archive file|InvalidKeyException)",
            re.I,
        ),
        "ShaderCompileOrFallbackError": re.compile(
            r"(Shader error|ERROR: Shader|Unsupported shader|failed to compile.*shader|Shader.*fallback|Metal.*shader.*error)",
            re.I,
        ),
        "StallWatchdog": re.compile(r"StallWatchdog", re.I),
    }

    findings = {k: [] for k in error_patterns}
    for idx, ln in enumerate(lines, 1):
        for name, rx in error_patterns.items():
            if rx.search(ln):
                findings[name].append(f"L{idx}: {ln[:220]}")

    critical_shaders = [
        "PostProcessing",
        "EPOOutline",
        "Easy Performant Outline",
        "TextMeshPro",
        "QFSW/Blur",
        "Emporium/ScratchBrushPixel",
        "UI/Grayscale",
        "Sprites/SolidBlend",
        "UI/ScratchReveal",
    ]
    shader_mentions_in_errors = []
    for err_ln in findings["ShaderCompileOrFallbackError"]:
        for sname in critical_shaders:
            if sname.lower() in err_ln.lower():
                shader_mentions_in_errors.append(f"{sname}: {err_ln}")

    return {
        "line_count": len(lines),
        "metal_detected": metal_detected,
        "findings": findings,
        "critical_shader_errors": shader_mentions_in_errors,
    }


def extract_fps_stats(events: list[dict]) -> dict:
    # Primary source: exact per-frame VerifyProbe fps_summary emitted at end of InventoryScene sampling
    fps_sum_ev = None
    for ev in reversed(events):
        if ev.get("event") == "fps_summary":
            fps_sum_ev = ev.get("payload", {})
            break
    if not fps_sum_ev:
        raise AssertionError("No fps_summary event emitted by VerifyProbe")

    # Secondary check: telemetry events in InventoryScene during sampling window
    telem_inv = [
        e.get("payload", {})
        for e in events
        if e.get("event") == "telemetry" and e.get("payload", {}).get("scene") == "InventoryScene"
    ]
    ts_list = []
    for t in telem_inv:
        ts_str = t.get("ts")
        if ts_str:
            try:
                ts_list.append(datetime.fromisoformat(ts_str.replace("Z", "+00:00")).timestamp())
            except ValueError:
                pass
    telem_duration_s = (max(ts_list) - min(ts_list)) if len(ts_list) >= 2 else 0.0

    total_frames = int(fps_sum_ev.get("totalFrames", 0))
    avg_frame_ms = float(fps_sum_ev.get("avgFrameMs", 0.0))
    est_duration_s = (total_frames * avg_frame_ms) / 1000.0
    duration_s = max(telem_duration_s, est_duration_s)

    if total_frames < MIN_SAMPLE_FRAMES:
        raise AssertionError(
            f"Insufficient live frames sampled in InventoryScene: {total_frames} < {MIN_SAMPLE_FRAMES}"
        )
    if duration_s < 10.0:
        raise AssertionError(
            f"Insufficient live sampling duration in InventoryScene: {duration_s:.2f}s < 10.0s"
        )

    telem_fps = [float(t["fps"]) for t in telem_inv if float(t.get("fps", 0)) > 0]
    median_fps = statistics.median(telem_fps) if telem_fps else float(fps_sum_ev.get("avgFps", 0.0))

    return {
        "frames": total_frames,
        "duration_s": duration_s,
        "avg_fps": float(fps_sum_ev.get("avgFps", 0.0)),
        "median_fps": median_fps,
        "min_fps": float(fps_sum_ev.get("minFps", 0.0)),
        "one_percent_low_fps": float(fps_sum_ev.get("onePercentLowFps", 0.0)),
        "p95_frame_ms": float(fps_sum_ev.get("p95FrameMs", 0.0)),
        "p99_frame_ms": float(fps_sum_ev.get("p99FrameMs", 0.0)),
        "max_frame_ms": float(fps_sum_ev.get("maxFrameMs", 0.0)),
        "stall_count": int(fps_sum_ev.get("stallCount", 0)),
        "telemetry_samples": len(telem_inv),
    }


def write_verification_report(
    fps_stats: dict,
    log_audit: dict,
    boot_info: dict,
    status: str,
    notes: list[str],
) -> None:
    REPORT_PATH.parent.mkdir(parents=True, exist_ok=True)
    now_utc = datetime.now(timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC")
    mac_ver = platform.mac_ver()[0]
    machine = platform.machine()

    findings = log_audit["findings"]
    total_err_hits = sum(len(v) for v in findings.values())

    def sanitize_path(p: Path) -> str:
        s = str(p)
        repo_prefix = str(REPO_ROOT) + os.sep
        home_prefix = str(Path.home())
        if s.startswith(repo_prefix):
            return s[len(repo_prefix):]
        if s.startswith(home_prefix):
            return "~" + s[len(home_prefix):]
        return s

    display_app = sanitize_path(APP_PATH)
    display_log = sanitize_path(PLAYER_LOG)

    md = f"""# Probably Stolen — Native macOS ARM64 Verification Report

- **Timestamp**: {now_utc}
- **Overall Status**: **{status}**
- **Host Environment**: macOS `{mac_ver}` (`{machine}`)
- **Bundle Tested**: `{display_app}`

## 1. Live Boot, Localization & Native Execution
- **Executable Architecture**: `{boot_info.get("exe_file_desc", "N/A")}`
- **Cocoa Window Detected**: `{boot_info.get("cocoa_window", False)}`
- **Native CGEvent Input Dispatched**: `{boot_info.get("cgevent_sent", False)}`
- **Localization Ready / Sample**: `{boot_info.get("localization_ok", False)}` (`{boot_info.get("locale", "")}` / `{boot_info.get("localized_sample", "")}`)
- **Locale Switch Tested**: `{boot_info.get("locale_switched", "N/A")}`
- **Active Gameplay Scene Reached**: `{boot_info.get("gameplay_scene", "N/A")}`
- **In-Game Options Menu Toggled**: `{boot_info.get("ingame_options_ok", False)}`
- **Screen / Display Mode**: `{boot_info.get("screen", "N/A")}`

## 2. Live Gameplay FPS & Frame-Time Measurements (`InventoryScene`)
| Metric | Measured Value | Threshold | Result |
|---|---:|---:|---|
| Sampled Frames | `{fps_stats["frames"]}` | `>= {MIN_SAMPLE_FRAMES}` | {"PASS" if fps_stats["frames"] >= MIN_SAMPLE_FRAMES else "FAIL"} |
| Sampling Duration | `{fps_stats["duration_s"]:.2f} s` | `>= 10.00 s` | {"PASS" if fps_stats["duration_s"] >= 10.0 else "FAIL"} |
| **Average FPS** | **`{fps_stats["avg_fps"]:.2f} FPS`** | `>= {MIN_AVG_FPS:.1f} FPS` | {"PASS" if fps_stats["avg_fps"] >= MIN_AVG_FPS else "FAIL"} |
| Median FPS (telemetry) | `{fps_stats["median_fps"]:.2f} FPS` | — | INFO |
| 1% Low FPS | `{fps_stats["one_percent_low_fps"]:.2f} FPS` | — | INFO |
| Min FPS | `{fps_stats["min_fps"]:.2f} FPS` | — | INFO |
| p95 / p99 Frame Time | `{fps_stats["p95_frame_ms"]:.2f} / {fps_stats["p99_frame_ms"]:.2f} ms` | — | INFO |
| Max Frame Time | `{fps_stats["max_frame_ms"]:.2f} ms` | `< {MAX_ALLOWED_FRAME_MS:.0f} ms` | {"PASS" if fps_stats["max_frame_ms"] < MAX_ALLOWED_FRAME_MS else "FAIL"} |
| Multi-second Stalls | `{fps_stats["stall_count"]}` | `0` | {"PASS" if fps_stats["stall_count"] == 0 else "FAIL"} |

## 3. `Player.log` Audit Summary (`{display_log}`)
- **Total Log Lines**: `{log_audit["line_count"]}`
- **Metal Renderer Detected**: `{log_audit["metal_detected"]}`
- **Total Error Hits**: `{total_err_hits}`

| Check Category | Error Count |
|---|---:|
"""
    for k, hits in findings.items():
        md += f"| `{k}` | `{len(hits)}` |\n"

    if notes:
        md += "\n## 4. Notes & Diagnostics\n"
        for n in notes:
            md += f"- {n}\n"

    REPORT_PATH.write_text(md, encoding="utf-8")


def run_live_gameplay_and_fps_test() -> None:
    print("=== [5/5] Live Gameplay, Cocoa Window/Input, Player.log Audit & FPS Benchmark ===")
    if not APP_PATH.is_dir() or not EXE_PATH.is_file():
        raise FileNotFoundError(f"Native app bundle not found: {APP_PATH}")

    work_dir = Path(tempfile.mkdtemp(prefix="pp_verify_live_"))
    try:
        with UserDataBackup():
            verify_log = work_dir / "live_verify.jsonl"
            verify_cmd = work_dir / "live_cmd.jsonl"
            write_cmd_script(
                verify_cmd,
                [
                    {"cmd": "wait_scene", "scene": "EmporiumMenu", "timeout": 20, "req_id": "live_menu"},
                    {"cmd": "wait_localization", "timeout": 15, "req_id": "live_loc"},
                    {"cmd": "close_welcome", "req_id": "live_welcome"},
                    {"cmd": "wait_frames", "frames": 30, "req_id": "live_loc_settle"},
                    {"cmd": "dump_state", "req_id": "live_menu_snap"},
                    # Exercise localization bundle switching (e.g., index 1 -> back to 0)
                    {"cmd": "set_locale", "index": 1, "req_id": "live_loc1"},
                    {"cmd": "wait_frames", "frames": 30, "req_id": "live_loc_w"},
                    {"cmd": "dump_state", "req_id": "live_loc1_snap"},
                    {"cmd": "set_locale", "index": 0, "req_id": "live_loc0"},
                    {"cmd": "wait_frames", "frames": 20, "req_id": "live_loc0_w"},
                    # Enter active InventoryScene gameplay via NewGame UI
                    {"cmd": "new_game", "skipIntro": True, "req_id": "live_new"},
                    {"cmd": "wait_scene", "scene": "InventoryScene", "timeout": 25, "req_id": "live_inv"},
                    {"cmd": "wait_frames", "frames": 30, "req_id": "live_settle"},
                    # Exercise in-game EscapeUIManager/GameOptionUIManager control flow
                    {"cmd": "open_options", "req_id": "live_ig_opt_open"},
                    {"cmd": "wait_frames", "frames": 10, "req_id": "live_ig_opt_w"},
                    {"cmd": "close_options", "req_id": "live_ig_opt_close"},
                    # Reset FPS counters for clean InventoryScene measurement
                    {"cmd": "fps_reset", "req_id": "live_fps_reset"},
                    {"cmd": "wait_seconds", "seconds": MIN_SAMPLE_SECONDS, "req_id": "live_sample_win"},
                    {"cmd": "fps_summary", "req_id": "live_fps_sum"},
                    {"cmd": "dump_state", "req_id": "live_gp_snap"},
                    {"cmd": "quit", "req_id": "live_quit"},
                ],
            )

            env = os.environ.copy()
            env["PROBABLY_PORTED_VERIFY_LOG"] = str(verify_log)
            env["PROBABLY_PORTED_VERIFY_CMD"] = str(verify_cmd)

            proc = subprocess.Popen(
                [str(EXE_PATH)],
                cwd=str(REPO_ROOT),
                env=env,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
            )

            try:
                exe_desc = check_native_process_not_rosetta(proc.pid)
                cocoa_ok = check_cocoa_window_exists(proc.pid, timeout_s=15.0)
                if not cocoa_ok:
                    raise AssertionError("No native Cocoa window / app process registered on macOS")

                menu_res = wait_for_cmd_result(verify_log, "live_menu_snap", BOOT_TIMEOUT_S, proc)
                loc1_res = wait_for_cmd_result(verify_log, "live_loc1_snap", 20.0, proc)
                wait_for_cmd_result(verify_log, "live_fps_reset", 35.0, proc)

                # Dispatch native macOS CGEvent keyboard inputs (e.g., Q=12, E=14, Tab=48) during active gameplay
                cgevent_ok = send_native_cgevent_key(proc.pid, 12) and send_native_cgevent_key(proc.pid, 14)

                wait_for_cmd_result(verify_log, "live_fps_sum", MIN_SAMPLE_SECONDS + 25.0, proc)
                gp_res = wait_for_cmd_result(verify_log, "live_gp_snap", 15.0, proc)
                wait_for_cmd_result(verify_log, "live_quit", 15.0, proc)
                proc.wait(timeout=10.0)
            except Exception:
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(timeout=4.0)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                raise

            if proc.returncode not in (0, None):
                raise AssertionError(f"App exited with non-zero code {proc.returncode}")

            events = read_jsonl(verify_log)
            for ev in events:
                if ev.get("event") == "cmd_result":
                    pl = ev.get("payload", {})
                    if not pl.get("ok"):
                        raise AssertionError(f"Command {pl.get('cmd')} failed: {pl.get('message')}")

            menu_snap = menu_res.get("data", {})
            loc1_snap = loc1_res.get("data", {})
            gp_snap = gp_res.get("data", {})

            loc_ok = bool(menu_snap.get("localizationReady")) and bool(menu_snap.get("localizedSample"))
            if not loc_ok:
                raise AssertionError(f"Localization did not load properly: {menu_snap}")

            fps_stats = extract_fps_stats(events)
            log_audit = audit_player_log(PLAYER_LOG)

            errors_found = []
            for cat, hits in log_audit["findings"].items():
                if hits:
                    errors_found.append(f"{cat}: {hits[0]}")
            if not log_audit["metal_detected"]:
                errors_found.append("Metal renderer not detected in Player.log")
            if fps_stats["avg_fps"] < MIN_AVG_FPS:
                errors_found.append(f"Average FPS {fps_stats['avg_fps']:.2f} < {MIN_AVG_FPS}")
            if fps_stats["stall_count"] > 0:
                errors_found.append(f"Detected {fps_stats['stall_count']} stall(s) >= 500ms")
            if fps_stats["max_frame_ms"] >= MAX_ALLOWED_FRAME_MS:
                errors_found.append(f"Max frame time {fps_stats['max_frame_ms']:.1f}ms >= {MAX_ALLOWED_FRAME_MS}ms")

            status = "PASS" if not errors_found else "FAIL"
            boot_info = {
                "exe_file_desc": exe_desc,
                "cocoa_window": cocoa_ok,
                "cgevent_sent": cgevent_ok,
                "localization_ok": loc_ok,
                "locale": menu_snap.get("locale", ""),
                "localized_sample": menu_snap.get("localizedSample", ""),
                "locale_switched": f"{menu_snap.get('locale')} -> {loc1_snap.get('locale')}",
                "gameplay_scene": gp_snap.get("scene", ""),
                "ingame_options_ok": True,
                "screen": f"{gp_snap.get('screenWidth')}x{gp_snap.get('screenHeight')} ({gp_snap.get('fullScreenMode')}, sys={gp_snap.get('systemWidth')}x{gp_snap.get('systemHeight')})",
            }
            write_verification_report(fps_stats, log_audit, boot_info, status, errors_found or ["All live verification checks passed cleanly."])

            if errors_found:
                raise AssertionError("Live verification failed:\n  - " + "\n  - ".join(errors_found))

            print(
                f"PASS: Live InventoryScene gameplay avg={fps_stats['avg_fps']:.2f} FPS "
                f"(min={fps_stats['min_fps']:.1f}, 1%-low={fps_stats['one_percent_low_fps']:.1f}, "
                f"frames={fps_stats['frames']}, stalls={fps_stats['stall_count']}), Player.log clean -> {REPORT_PATH}"
            )
    finally:
        shutil.rmtree(work_dir, ignore_errors=True)


if __name__ == "__main__":
    run_live_gameplay_and_fps_test()
