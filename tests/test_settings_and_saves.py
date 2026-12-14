#!/usr/bin/env python3
"""
Black-box Settings Persistence & Save/Load Verification for Probably Stolen (macOS ARM64).

Drives real UI controllers (MainMenuUIController, GameOptionUIManager, CustomUIElement,
KeyBindHelper, NewGame*UI, PlayerStore, LoadGameUI) via the opt-in VerifyProbe harness
(PROBABLY_PORTED_VERIFY_LOG / PROBABLY_PORTED_VERIFY_CMD), inspects Easy Save 3 files on
disk (SaveFile.es3, saves_index.es3, save_<slotId>.es3), and verifies clean-restart
persistence across all 5 settings categories and full save/load round-trips.
"""

import json
import os
import shutil
import subprocess
import tempfile
import time
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
APP_PATH = Path(os.environ.get("APP_PATH", REPO_ROOT / "dist" / "Probably Stolen.app"))
EXE_PATH = APP_PATH / "Contents" / "MacOS" / "Probably Stolen"

APP_SUPPORT_DIR = Path.home() / "Library" / "Application Support" / "com.questinggoosestudio.probablystolen"
LOGS_DIR = Path.home() / "Library" / "Logs" / "Questing Goose Studio" / "Probably Stolen"
PLAYER_LOG = LOGS_DIR / "Player.log"

BOOT_TIMEOUT_S = 35.0
STEP_TIMEOUT_S = 30.0


class UserDataBackup:
    """Backs up and restores the user's real Application Support & Logs directories."""

    def __init__(self):
        self.backup_root = Path(tempfile.mkdtemp(prefix="pp_userdata_backup_"))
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


def wait_for_cmd_result(
    log_path: Path,
    req_id: str,
    timeout_s: float,
    proc: subprocess.Popen,
) -> dict:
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
        time.sleep(0.15)
    raise TimeoutError(f"Timed out after {timeout_s}s waiting for cmd_result req_id={req_id}")


def assert_all_cmds_ok(log_path: Path) -> None:
    for ev in read_jsonl(log_path):
        if ev.get("event") == "cmd_result":
            pl = ev.get("payload", {})
            if not pl.get("ok"):
                raise AssertionError(
                    f"Command '{pl.get('cmd')}' (req_id={pl.get('req_id')}) failed: {pl.get('message')}"
                )


def launch_native_app(verify_log: Path, verify_cmd: Path) -> subprocess.Popen:
    if not EXE_PATH.is_file():
        raise FileNotFoundError(f"Native executable not found: {EXE_PATH}")
    env = os.environ.copy()
    env["PROBABLY_PORTED_VERIFY_LOG"] = str(verify_log)
    env["PROBABLY_PORTED_VERIFY_CMD"] = str(verify_cmd)
    return subprocess.Popen(
        [str(EXE_PATH)],
        cwd=str(REPO_ROOT),
        env=env,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )


def stop_app(proc: subprocess.Popen, timeout_s: float = 12.0) -> None:
    if proc.poll() is not None:
        return
    try:
        proc.wait(timeout=timeout_s)
        return
    except subprocess.TimeoutExpired:
        proc.terminate()
    try:
        proc.wait(timeout=5.0)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait(timeout=5.0)


def _normalize_es3_json(raw: str) -> str:
    """Quotes unquoted dictionary keys (e.g., ES3 Dictionary<int, T>) outside strings."""
    out = []
    i = 0
    n = len(raw)
    in_str = False
    esc = False
    expect_key = False
    while i < n:
        ch = raw[i]
        if in_str:
            out.append(ch)
            if esc:
                esc = False
            elif ch == "\\":
                esc = True
            elif ch == '"':
                in_str = False
            i += 1
            continue
        if ch == '"':
            in_str = True
            expect_key = False
            out.append(ch)
            i += 1
            continue
        if ch in "{,":
            expect_key = True
            out.append(ch)
            i += 1
            continue
        if expect_key and not ch.isspace():
            if ch in "}[]":
                expect_key = False
                out.append(ch)
                i += 1
                continue
            # Check if this unquoted token is followed by ':'
            j = i
            while j < n and raw[j] not in ":,{}[]\"\r\n":
                j += 1
            k = j
            while k < n and raw[k].isspace():
                k += 1
            if k < n and raw[k] == ":":
                tok = raw[i:j].strip()
                out.append(f'"{tok}"')
                expect_key = False
                i = j
                continue
            expect_key = False
        if ch == ":":
            expect_key = False
        out.append(ch)
        i += 1
    return "".join(out)


def load_es3_json(path: Path) -> dict:
    if not path.is_file():
        raise FileNotFoundError(f"Expected ES3 file not found: {path}")
    raw = path.read_text(encoding="utf-8-sig")
    try:
        data = json.loads(raw)
    except json.JSONDecodeError:
        data = json.loads(_normalize_es3_json(raw))
    if not isinstance(data, dict) or not data:
        raise AssertionError(f"ES3 file {path} is empty or invalid JSON object")
    return data


def es3_val(es3: dict, key: str):
    if key not in es3:
        raise KeyError(f"Key '{key}' missing from ES3 data (keys={sorted(es3.keys())[:25]})")
    entry = es3[key]
    if isinstance(entry, dict) and "value" in entry:
        return entry["value"]
    return entry


def check_player_log_clean() -> None:
    if not PLAYER_LOG.is_file():
        raise AssertionError(f"Player.log not created at {PLAYER_LOG}")
    text = PLAYER_LOG.read_text(encoding="utf-8", errors="replace")
    forbidden = [
        "DllNotFoundException",
        "EntryPointNotFoundException",
        "UnhandledException",
        "ES3FileNotFoundException",
        "FormatException: Error reading ES3",
    ]
    for pat in forbidden:
        if pat in text:
            raise AssertionError(f"Forbidden error pattern '{pat}' found in Player.log")


def run_settings_and_saves_test() -> None:
    print("=== [4/5] Settings Persistence (All 5 Categories) & Save/Load Round-Trip ===")
    if not APP_PATH.is_dir():
        raise FileNotFoundError(f"App bundle not found: {APP_PATH}")

    work_dir = Path(tempfile.mkdtemp(prefix="pp_verify_settings_"))
    try:
        with UserDataBackup():
            # ---------------------------------------------------------------
            # Phase 1: Launch clean, drive all 5 settings categories via UI, apply, quit
            # ---------------------------------------------------------------
            log1 = work_dir / "verify_phase1.jsonl"
            cmd1 = work_dir / "cmd_phase1.jsonl"
            write_cmd_script(
                cmd1,
                [
                    {"cmd": "wait_scene", "scene": "EmporiumMenu", "timeout": 20, "req_id": "p1_scene"},
                    {"cmd": "wait_localization", "timeout": 15, "req_id": "p1_loc"},
                    {"cmd": "close_welcome", "req_id": "p1_welcome"},
                    {"cmd": "open_options", "req_id": "p1_open_opt"},
                    # 1. Gameplay settings
                    {"cmd": "set_option", "id": "single_click_interact", "value": True, "req_id": "p1_gp1"},
                    {"cmd": "set_option", "id": "sort_auto_rotate", "value": False, "req_id": "p1_gp2"},
                    {"cmd": "set_option", "id": "auto_call_next", "value": True, "req_id": "p1_gp3"},
                    {"cmd": "set_option", "id": "save_history_days", "value": 7.0, "req_id": "p1_gp4"},
                    # 2. Audio settings (master, music, background, dialogue)
                    {"cmd": "set_option", "id": "master_volume", "value": 0.65, "req_id": "p1_aud1"},
                    {"cmd": "set_option", "id": "music_volume", "value": 0.40, "req_id": "p1_aud2"},
                    {"cmd": "set_option", "id": "background_volume", "value": 0.55, "req_id": "p1_aud3"},
                    {"cmd": "set_option", "id": "dialogue_volume", "value": 0.80, "req_id": "p1_aud4"},
                    # 3. Display settings: test all 3 fullscreen modes (0, 1, 2) on 3024x1964 Retina
                    {"cmd": "set_option", "id": "fullscreen", "value": 0, "req_id": "p1_fs0"},
                    {"cmd": "wait_frames", "frames": 15, "req_id": "p1_w0"},
                    {"cmd": "set_option", "id": "fullscreen", "value": 1, "req_id": "p1_fs1"},
                    {"cmd": "wait_frames", "frames": 15, "req_id": "p1_w1"},
                    {"cmd": "set_option", "id": "fullscreen", "value": 2, "req_id": "p1_fs2"},
                    {"cmd": "wait_frames", "frames": 15, "req_id": "p1_w2"},
                    {"cmd": "set_option", "id": "resolution", "value": 1, "req_id": "p1_res"},
                    {"cmd": "set_option", "id": "enable_fps_cap", "value": True, "req_id": "p1_vsync"},
                    {"cmd": "set_option", "id": "restore_display_after_focus", "value": False, "req_id": "p1_focus"},
                    # 4. Dialogue settings
                    {"cmd": "set_option", "id": "dialogue_speed", "value": 0.75, "req_id": "p1_dlg0"},
                    {"cmd": "set_option", "id": "dialogue_bubble_scale", "value": 11.0, "req_id": "p1_dlg1b"},
                    {"cmd": "set_option", "id": "typewriter_effect", "value": False, "req_id": "p1_dlg1"},
                    {"cmd": "set_option", "id": "auto_advance_dialogue", "value": True, "req_id": "p1_dlg2"},
                    # 5. Controls / KeyBindHelper rebinds (non-reserved macOS keys)
                    {"cmd": "rebind_key", "id": "open_options", "key": "K", "req_id": "p1_kb1"},
                    {"cmd": "rebind_key", "id": "sort_menu", "key": "LeftCommand", "req_id": "p1_kb2"},
                    # Apply & persist via real Apply button -> GameOptionUIManager.OnApplySetting()
                    {"cmd": "apply_options", "req_id": "p1_apply"},
                    {"cmd": "wait_frames", "frames": 15, "req_id": "p1_w3"},
                    {"cmd": "dump_state", "req_id": "p1_snap"},
                    {"cmd": "quit", "req_id": "p1_quit"},
                ],
            )

            print("Phase 1: Launching app and applying all 5 settings categories via real UI...")
            proc1 = launch_native_app(log1, cmd1)
            try:
                wait_for_cmd_result(log1, "p1_snap", BOOT_TIMEOUT_S + STEP_TIMEOUT_S, proc1)
                wait_for_cmd_result(log1, "p1_quit", STEP_TIMEOUT_S, proc1)
            finally:
                stop_app(proc1)

            assert_all_cmds_ok(log1)
            check_player_log_clean()

            save_file = APP_SUPPORT_DIR / "SaveFile.es3"
            es3_settings = load_es3_json(save_file)
            assert abs(float(es3_val(es3_settings, "masterVolume")) - 0.65) < 0.02, "masterVolume mismatch in SaveFile.es3"
            assert abs(float(es3_val(es3_settings, "musicVolume")) - 0.40) < 0.02, "musicVolume mismatch in SaveFile.es3"
            assert abs(float(es3_val(es3_settings, "backgroundVolume")) - 0.55) < 0.02, "backgroundVolume mismatch in SaveFile.es3"
            assert abs(float(es3_val(es3_settings, "dialogVolume")) - 0.80) < 0.02, "dialogVolume mismatch in SaveFile.es3"
            assert int(es3_val(es3_settings, "fullscreenMode")) == 2, "fullscreenMode=2 mismatch in SaveFile.es3"
            assert int(es3_val(es3_settings, "resolution")) == 1, "resolution=1 mismatch in SaveFile.es3"
            assert bool(es3_val(es3_settings, "enableFpsCap")) is True, "enableFpsCap mismatch in SaveFile.es3"
            assert bool(es3_val(es3_settings, "restoreDisplayAfterFocus")) is False, "restoreDisplayAfterFocus mismatch in SaveFile.es3"
            assert bool(es3_val(es3_settings, "singleClickInteract")) is True, "singleClickInteract mismatch in SaveFile.es3"
            assert bool(es3_val(es3_settings, "sortAutoRotate")) is False, "sortAutoRotate mismatch in SaveFile.es3"
            assert bool(es3_val(es3_settings, "autoCallNext")) is True, "autoCallNext mismatch in SaveFile.es3"
            assert int(es3_val(es3_settings, "saveHistoryDays")) == 7, "saveHistoryDays mismatch in SaveFile.es3"
            assert abs(float(es3_val(es3_settings, "dialogSpeed")) - 0.75) < 0.02, "dialogSpeed mismatch in SaveFile.es3"
            assert abs(float(es3_val(es3_settings, "dialogBubbleScale")) - 1.1) < 0.05, "dialogBubbleScale mismatch in SaveFile.es3"
            assert bool(es3_val(es3_settings, "enableTypewriterEffect")) is False, "enableTypewriterEffect mismatch in SaveFile.es3"
            assert bool(es3_val(es3_settings, "autoNextDialog")) is True, "autoNextDialog mismatch in SaveFile.es3"

            keybind_open = str(es3_val(es3_settings, "keybind_open_options"))
            keybind_sort = str(es3_val(es3_settings, "keybind_sort_menu"))
            assert keybind_open in ("K", "107") or "K" in keybind_open, f"Expected open_options='K' (107) in SaveFile.es3, got {keybind_open!r}"
            assert any(x in keybind_sort for x in ("LeftApple", "LeftCommand", "LeftMeta", "310")), f"Expected sort_menu='LeftApple/LeftCommand/LeftMeta' (310) in SaveFile.es3, got {keybind_sort!r}"
            print("PASS Phase 1: SaveFile.es3 persisted all modified settings across all 5 categories.")

            # ---------------------------------------------------------------
            # Phase 2: Clean restart -> verify settings reload into live UI & runtime
            # ---------------------------------------------------------------
            log2 = work_dir / "verify_phase2.jsonl"
            cmd2 = work_dir / "cmd_phase2.jsonl"
            write_cmd_script(
                cmd2,
                [
                    {"cmd": "wait_scene", "scene": "EmporiumMenu", "timeout": 20, "req_id": "p2_scene"},
                    {"cmd": "wait_localization", "timeout": 15, "req_id": "p2_loc"},
                    {"cmd": "close_welcome", "req_id": "p2_welcome"},
                    {"cmd": "open_options", "req_id": "p2_open_opt"},
                    {"cmd": "wait_frames", "frames": 10, "req_id": "p2_w1"},
                    {"cmd": "dump_state", "req_id": "p2_reloaded"},
                    # Switch back to FullScreenWindow (1) & restoreDisplayAfterFocus=True to confirm Retina borderless stability
                    {"cmd": "set_option", "id": "fullscreen", "value": 1, "req_id": "p2_fs1"},
                    {"cmd": "set_option", "id": "restore_display_after_focus", "value": True, "req_id": "p2_focus"},
                    {"cmd": "apply_options", "req_id": "p2_apply"},
                    {"cmd": "close_options", "req_id": "p2_close_opt"},
                    # Start new game via real NewGame UI and save slot
                    {"cmd": "new_game", "skipIntro": True, "req_id": "p2_new"},
                    {"cmd": "wait_scene", "scene": "InventoryScene", "timeout": 25, "req_id": "p2_inv"},
                    {"cmd": "wait_frames", "frames": 30, "req_id": "p2_w2"},
                    {"cmd": "save_game", "req_id": "p2_save"},
                    {"cmd": "wait_frames", "frames": 15, "req_id": "p2_w3"},
                    {"cmd": "dump_state", "req_id": "p2_after_save"},
                    {"cmd": "quit", "req_id": "p2_quit"},
                ],
            )

            print("Phase 2: Relaunching app to verify reloaded settings + create/save run...")
            proc2 = launch_native_app(log2, cmd2)
            try:
                reloaded_res = wait_for_cmd_result(log2, "p2_reloaded", BOOT_TIMEOUT_S + STEP_TIMEOUT_S, proc2)
                save_res = wait_for_cmd_result(log2, "p2_save", BOOT_TIMEOUT_S + STEP_TIMEOUT_S, proc2)
                after_save_res = wait_for_cmd_result(log2, "p2_after_save", STEP_TIMEOUT_S, proc2)
                wait_for_cmd_result(log2, "p2_quit", STEP_TIMEOUT_S, proc2)
            finally:
                stop_app(proc2)

            assert_all_cmds_ok(log2)
            check_player_log_clean()

            snap2 = reloaded_res.get("data", {})
            rt_opt = snap2.get("options", {})
            assert abs(float(rt_opt.get("masterVolume", -1)) - 0.65) < 0.02, f"Reloaded masterVolume mismatch: {rt_opt}"
            assert abs(float(rt_opt.get("musicVolume", -1)) - 0.40) < 0.02, f"Reloaded musicVolume mismatch: {rt_opt}"
            assert abs(float(rt_opt.get("backgroundVolume", -1)) - 0.55) < 0.02, f"Reloaded backgroundVolume mismatch: {rt_opt}"
            assert abs(float(rt_opt.get("dialogVolume", -1)) - 0.80) < 0.02, f"Reloaded dialogVolume mismatch: {rt_opt}"
            assert abs(float(snap2.get("audioListenerVolume", -1)) - 0.65) < 0.02, f"AudioListener.volume mismatch: {snap2}"
            assert int(rt_opt.get("fullscreenMode", -1)) == 2, f"Reloaded fullscreenMode mismatch: {rt_opt}"
            assert snap2.get("fullScreenMode") == "Windowed", f"Screen.fullScreenMode mismatch: {snap2.get('fullScreenMode')}"
            assert int(rt_opt.get("resolution", -1)) == 1, f"Reloaded resolution mismatch: {rt_opt}"
            assert bool(rt_opt.get("enableFpsCap")) is True, f"Reloaded enableFpsCap mismatch: {rt_opt}"
            assert int(snap2.get("vSyncCount", -1)) == 1, f"QualitySettings.vSyncCount mismatch: {snap2.get('vSyncCount')}"
            assert bool(rt_opt.get("restoreDisplayAfterFocus")) is False, f"Reloaded restoreDisplayAfterFocus mismatch: {rt_opt}"
            assert bool(rt_opt.get("singleClickInteract")) is True, f"Reloaded singleClickInteract mismatch: {rt_opt}"
            assert bool(rt_opt.get("sortAutoRotate")) is False, f"Reloaded sortAutoRotate mismatch: {rt_opt}"
            assert bool(rt_opt.get("autoCallNext")) is True, f"Reloaded autoCallNext mismatch: {rt_opt}"
            assert int(rt_opt.get("saveHistoryDays", -1)) == 7, f"Reloaded saveHistoryDays mismatch: {rt_opt}"
            assert abs(float(rt_opt.get("dialogSpeed", -1)) - 0.75) < 0.02, f"Reloaded dialogSpeed mismatch: {rt_opt}"
            assert abs(float(rt_opt.get("dialogBubbleScale", -1)) - 1.1) < 0.05, f"Reloaded dialogBubbleScale mismatch: {rt_opt}"
            assert bool(rt_opt.get("enableTypewriterEffect")) is False, f"Reloaded enableTypewriterEffect mismatch: {rt_opt}"
            assert bool(rt_opt.get("autoNextDialog")) is True, f"Reloaded autoNextDialog mismatch: {rt_opt}"

            rt_keys = snap2.get("keybinds", {})
            assert rt_keys.get("open_options") == "K", f"Reloaded open_options keybind mismatch: {rt_keys}"
            assert rt_keys.get("sort_menu") in ("LeftApple", "LeftCommand", "LeftMeta"), f"Reloaded sort_menu keybind mismatch: {rt_keys}"
            print("PASS Phase 2a: Live reloaded runtime & UI settings match persisted SaveFile.es3.")

            # Verify saves_index.es3 & save_<slotId>.es3 on disk
            save_info = save_res.get("data", {})
            slot_id = int(save_info["slotId"])
            saves_index = load_es3_json(APP_SUPPORT_DIR / "saves_index.es3")
            active_slots = es3_val(saves_index, "activeSaveSlotId")
            assert slot_id in active_slots, f"slotId {slot_id} missing from saves_index activeSaveSlotId={active_slots}"
            slot_file = APP_SUPPORT_DIR / f"save_{slot_id}.es3"
            es3_slot = load_es3_json(slot_file)
            assert len(es3_slot) > 0, f"{slot_file} has no saved entries"

            pre_store = after_save_res.get("data", {}).get("playerStore", {})
            assert pre_store and pre_store.get("runID"), f"Missing playerStore runID after save: {pre_store}"
            print(f"PASS Phase 2b: Created & saved slot {slot_id} ({slot_file.name}, playerStore={pre_store}).")

            # ---------------------------------------------------------------
            # Phase 3: Relaunch cleanly -> Load saved slot -> Assert exact match
            # ---------------------------------------------------------------
            log3 = work_dir / "verify_phase3.jsonl"
            cmd3 = work_dir / "cmd_phase3.jsonl"
            write_cmd_script(
                cmd3,
                [
                    {"cmd": "wait_scene", "scene": "EmporiumMenu", "timeout": 20, "req_id": "p3_scene"},
                    {"cmd": "wait_localization", "timeout": 15, "req_id": "p3_loc"},
                    {"cmd": "close_welcome", "req_id": "p3_welcome"},
                    {"cmd": "load_game", "slotId": slot_id, "req_id": "p3_load"},
                    {"cmd": "wait_scene", "scene": "InventoryScene", "timeout": 25, "req_id": "p3_inv"},
                    {"cmd": "wait_frames", "frames": 30, "req_id": "p3_w1"},
                    {"cmd": "dump_state", "req_id": "p3_after_load"},
                    {"cmd": "quit", "req_id": "p3_quit"},
                ],
            )

            print("Phase 3: Relaunching app and loading saved slot across restart...")
            proc3 = launch_native_app(log3, cmd3)
            try:
                after_load_res = wait_for_cmd_result(log3, "p3_after_load", BOOT_TIMEOUT_S + STEP_TIMEOUT_S, proc3)
                wait_for_cmd_result(log3, "p3_quit", STEP_TIMEOUT_S, proc3)
            finally:
                stop_app(proc3)

            assert_all_cmds_ok(log3)
            check_player_log_clean()

            post_store = after_load_res.get("data", {}).get("playerStore", {})
            for field in ("saveSlotId", "runID", "playerCash", "dayCounter", "itemCount"):
                assert pre_store.get(field) == post_store.get(field), (
                    f"Save/load mismatch on '{field}': saved={pre_store.get(field)!r} "
                    f"!= loaded={post_store.get(field)!r}"
                )
            print(f"PASS Phase 3: Save/Load round-trip exact match across restart ({post_store}).")
    finally:
        shutil.rmtree(work_dir, ignore_errors=True)


if __name__ == "__main__":
    run_settings_and_saves_test()
