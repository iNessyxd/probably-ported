# Probably Stolen — Native macOS ARM64 Verification Report

- **Timestamp**: 2026-12-14 16:26:03 UTC
- **Overall Status**: **PASS**
- **Host Environment**: macOS `27.2.1` (`arm64`)
- **Bundle Tested**: `dist/Probably Stolen.app`

## 1. Live Boot, Localization & Native Execution
- **Executable Architecture**: `Mach-O 64-bit executable arm64`
- **Cocoa Window Detected**: `True`
- **Native CGEvent Input Dispatched**: `True`
- **Localization Ready / Sample**: `True` (`ru` / `Загрузить игру`)
- **Locale Switch Tested**: `ru -> zh`
- **Active Gameplay Scene Reached**: `InventoryScene`
- **In-Game Options Menu Toggled**: `True`
- **Screen / Display Mode**: `3024x1898 (FullScreenWindow, sys=3024x1964)`

## 2. Live Gameplay FPS & Frame-Time Measurements (`InventoryScene`)
| Metric | Measured Value | Threshold | Result |
|---|---:|---:|---|
| Sampled Frames | `1435` | `>= 300` | PASS |
| Sampling Duration | `12.27 s` | `>= 10.00 s` | PASS |
| **Average FPS** | **`119.34 FPS`** | `>= 55.0 FPS` | PASS |
| Median FPS (telemetry) | `119.68 FPS` | — | INFO |
| 1% Low FPS | `107.63 FPS` | — | INFO |
| Min FPS | `59.70 FPS` | — | INFO |
| p95 / p99 Frame Time | `8.95 / 9.29 ms` | — | INFO |
| Max Frame Time | `16.75 ms` | `< 2000 ms` | PASS |
| Multi-second Stalls | `0` | `0` | PASS |

## 3. `Player.log` Audit Summary (`~/Library/Logs/Questing Goose Studio/Probably Stolen/Player.log`)
- **Total Log Lines**: `350`
- **Metal Renderer Detected**: `True`
- **Total Error Hits**: `0`

| Check Category | Error Count |
|---|---:|
| `DllNotFoundException` | `0` |
| `EntryPointNotFoundException` | `0` |
| `UnhandledException` | `0` |
| `NullOrMissingRefException` | `0` |
| `AddressablesOrCRCError` | `0` |
| `ShaderCompileOrFallbackError` | `0` |
| `StallWatchdog` | `0` |

## 4. Notes & Diagnostics
- All live verification checks passed cleanly.
