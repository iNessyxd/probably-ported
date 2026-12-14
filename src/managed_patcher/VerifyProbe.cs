using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
#if HAS_STEAMWORKS
using Steamworks;
#endif
using UnityEngine;
using UnityEngine.Localization.Settings;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

public static class MacPortHelpers
{
    private static bool osxRecoveringDisplay;
    private static float osxLastDisplayRecovery = -100f;
    private const float OSX_RECOVERY_COOLDOWN = 3f;

    public static List<ModMonitor> GetMonitors()
    {
        var list = new List<ModMonitor>();
        try
        {
            Display[] displays = Display.displays;
            if (displays != null && displays.Length > 0)
            {
                for (int i = 0; i < displays.Length; i++)
                {
                    Display d = displays[i];
                    int w = d.systemWidth > 0 ? d.systemWidth : Screen.width;
                    int h = d.systemHeight > 0 ? d.systemHeight : Screen.height;
                    list.Add(new ModMonitor
                    {
                        Name = "Display " + (i + 1),
                        X = 0,
                        Y = 0,
                        Width = w,
                        Height = h,
                        WorkX = 0,
                        WorkY = 0,
                        WorkWidth = w,
                        WorkHeight = h,
                        IsPrimary = (i == 0)
                    });
                }
            }
        }
        catch (Exception ex)
        {
            UnityEngine.Debug.LogWarning("[ModWindowControl] macOS GetMonitors fallback error: " + ex.Message);
        }

        if (list.Count == 0)
        {
            int w = Screen.width > 0 ? Screen.width : 1920;
            int h = Screen.height > 0 ? Screen.height : 1080;
            list.Add(new ModMonitor
            {
                Name = "Primary",
                X = 0,
                Y = 0,
                Width = w,
                Height = h,
                WorkX = 0,
                WorkY = 0,
                WorkWidth = w,
                WorkHeight = h,
                IsPrimary = true
            });
        }

        return list;
    }

    public static string GetMacModsPath()
    {
        return Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "Mods"));
    }

    public static bool TryGetClientRect(out ModWindowRect rect)
    {
        rect = new ModWindowRect(0, 0, Screen.width, Screen.height);
        return true;
    }

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern void MacPort_ShowFatalAlert(string title, string message);

    private static void ShowFatalAlertSafe(string title, string message)
    {
        try
        {
            MacPort_ShowFatalAlert(title, message);
        }
        catch (Exception ex)
        {
            UnityEngine.Debug.LogError("[MacPort] " + title + ": " + message + " (alert error: " + ex.Message + ")");
        }
    }

#if HAS_STEAMWORKS
    public static void InitSteamVerified(out bool initialized, ref bool everInitialized)
    {
        initialized = false;
        const uint kProbablyStolenAppId = 4348910u;
        var appId = new AppId_t(kProbablyStolenAppId);
        try
        {
            initialized = SteamAPI.Init();
            if (!initialized)
            {
                const string msg =
                    "Steam initialization failed. Please launch Steam on macOS and sign into an account that owns Probably Stolen (AppID 4348910).";
                UnityEngine.Debug.LogError("[Steamworks.NET] " + msg);
                ShowFatalAlertSafe("Steam Ownership Verification Failed", msg);
                Application.Quit();
                return;
            }

            if (!SteamApps.BIsSubscribedApp(appId))
            {
                const string msg =
                    "Your currently signed-in Steam account does not own Probably Stolen (AppID 4348910). Please purchase the game on Steam and try again.";
                UnityEngine.Debug.LogError("[Steamworks.NET] " + msg);
                SteamAPI.Shutdown();
                initialized = false;
                ShowFatalAlertSafe("Steam License Required", msg);
                Application.Quit();
                return;
            }

            everInitialized = true;
            UnityEngine.Debug.Log("[Steamworks.NET] Verified Steam ownership for AppID 4348910 on macOS ARM64.");
        }
        catch (Exception ex)
        {
            string msg =
                "Could not verify Steam ownership via Valve's libsteam_api.dylib (" + ex.GetType().Name + ": " + ex.Message + ").";
            UnityEngine.Debug.LogError("[Steamworks.NET] " + msg);
            initialized = false;
            ShowFatalAlertSafe("Steamworks Error", msg);
            Application.Quit();
        }
    }
#endif

    public static IEnumerator WaitForResolutionThenAdjustMac(EmporiumOption opt, int targetW, int targetH)
    {
        // Let macOS Cocoa backing/display resize settle for up to 2 frames without re-issuing Screen.SetResolution,
        // because Retina / notched displays clamp usable height below Display.main.systemHeight.
        yield return null;
        yield return null;

        LetterboxManager.Refresh();
        if (opt != null)
        {
            opt.ApplyFpsCap();
        }
        if (EmporiumEntry.Instance != null)
        {
            EmporiumEntry.Instance.SetAspectRatio();
            EmporiumEntry.Instance.Validate();
            if (EmporiumEntry.Instance.outliner != null)
            {
                EmporiumEntry.Instance.outliner.enabled = false;
                EmporiumEntry.Instance.outliner.enabled = true;
            }
        }
    }

    public static IEnumerator RecoverDisplayAfterFocusMac(EmporiumOption opt)
    {
        if (opt == null || osxRecoveringDisplay)
        {
            yield break;
        }
        osxRecoveringDisplay = true;

        int w = Screen.width;
        int h = Screen.height;
        int stable = 0;
        while (stable < 5 && Application.isFocused)
        {
            yield return null;
            if (Screen.width == w && Screen.height == h)
            {
                stable++;
            }
            else
            {
                w = Screen.width;
                h = Screen.height;
                stable = 0;
            }
        }
        osxRecoveringDisplay = false;

        if (!Application.isFocused || opt.fullscreenMode == 2 || ModWindowControl.IsHeld)
        {
            yield break;
        }

        FullScreenMode targetMode = opt.fullscreenMode == 0
            ? FullScreenMode.ExclusiveFullScreen
            : (opt.fullscreenMode == 1 ? FullScreenMode.FullScreenWindow : FullScreenMode.Windowed);

        // On macOS Cocoa/Retina, Screen.width/height can differ from systemWidth/systemHeight due to notch/menu clamping.
        // Only restore if Cocoa actually dropped out of fullscreen into Windowed mode and restoreDisplayAfterFocus is on.
        if (Screen.fullScreenMode == targetMode)
        {
            LetterboxManager.Refresh();
            opt.ApplyPixelPerfectCamera();
            yield break;
        }

        if (Screen.fullScreenMode != FullScreenMode.Windowed || !opt.restoreDisplayAfterFocus)
        {
            yield break;
        }

        if (Time.unscaledTime - osxLastDisplayRecovery < OSX_RECOVERY_COOLDOWN)
        {
            yield break;
        }
        osxLastDisplayRecovery = Time.unscaledTime;

        int div = (opt.fullscreenMode == 1 && EmporiumOption.GetBorderlessDivisors().Contains(opt.borderlessDivisor))
            ? opt.borderlessDivisor
            : 1;
        int targetW = Display.main.systemWidth / div;
        int targetH = Display.main.systemHeight / div;
        if (EmporiumOption.IsMonitor16by9())
        {
            // Keep targetW/targetH from Screen if 16:9 was configured
            targetW = Display.main.systemWidth;
            targetH = Display.main.systemHeight;
        }

        UnityEngine.Debug.Log("[Display/macOS] Restoring " + targetW + "x" + targetH + " " + targetMode + " after focus (was " + Screen.width + "x" + Screen.height + " " + Screen.fullScreenMode + ")");
        Screen.SetResolution(targetW, targetH, targetMode);
        opt.ApplyPixelPerfectCamera();
        opt.StartCoroutine(WaitForResolutionThenAdjustMac(opt, targetW, targetH));
    }
}

public class VerifyProbe : MonoBehaviour
{
    private static VerifyProbe instance;

    private string logPath;
    private string cmdPath;
    private long cmdOffset;
    private string pendingLineFragment = "";
    private readonly Queue<string> cmdQueue = new Queue<string>();
    private bool busy;

    private float telemetryTimer;
    private const float TELEMETRY_INTERVAL = 0.25f;
    private const int MAX_FRAME_SAMPLES = 4096;
    private readonly List<float> frameMs = new List<float>(MAX_FRAME_SAMPLES);
    private int stallCount;
    private double totalFrameMs;
    private int totalFrames;

    public static void EnsureInstalled()
    {
        if (instance != null)
        {
            return;
        }
        string logEnv = Environment.GetEnvironmentVariable("PROBABLY_PORTED_VERIFY_LOG");
        string cmdEnv = Environment.GetEnvironmentVariable("PROBABLY_PORTED_VERIFY_CMD");
        if (string.IsNullOrEmpty(logEnv) && string.IsNullOrEmpty(cmdEnv))
        {
            return;
        }
        GameObject go = new GameObject("VerifyProbe");
        UnityEngine.Object.DontDestroyOnLoad(go);
        instance = go.AddComponent<VerifyProbe>();
    }

    private void Awake()
    {
        if (instance != null && instance != this)
        {
            UnityEngine.Object.Destroy(gameObject);
            return;
        }
        instance = this;
        UnityEngine.Object.DontDestroyOnLoad(gameObject);

        logPath = Environment.GetEnvironmentVariable("PROBABLY_PORTED_VERIFY_LOG");
        cmdPath = Environment.GetEnvironmentVariable("PROBABLY_PORTED_VERIFY_CMD");
        if (!string.IsNullOrEmpty(logPath))
        {
            string dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir))
            {
                System.IO.Directory.CreateDirectory(dir);
            }
        }

        EmitEvent("startup", BuildSnapshot());
    }

    private void Update()
    {
        float dtMs = Time.unscaledDeltaTime * 1000f;
        if (dtMs > 0f && dtMs < 30000f)
        {
            if (frameMs.Count >= MAX_FRAME_SAMPLES)
            {
                frameMs.RemoveAt(0);
            }
            frameMs.Add(dtMs);
            totalFrameMs += dtMs;
            totalFrames++;
            if (dtMs > 500f)
            {
                stallCount++;
            }
        }

        telemetryTimer += Time.unscaledDeltaTime;
        if (telemetryTimer >= TELEMETRY_INTERVAL)
        {
            telemetryTimer = 0f;
            EmitEvent("telemetry", BuildSnapshot());
        }

        PollCommands();
        if (!busy && cmdQueue.Count > 0)
        {
            string line = cmdQueue.Dequeue();
            StartCoroutine(ExecuteCommandLine(line));
        }
    }

    private void PollCommands()
    {
        if (string.IsNullOrEmpty(cmdPath) || !File.Exists(cmdPath))
        {
            return;
        }
        try
        {
            using (var fs = new FileStream(cmdPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (fs.Length < cmdOffset)
                {
                    cmdOffset = 0;
                    pendingLineFragment = "";
                }
                if (fs.Length == cmdOffset)
                {
                    return;
                }
                fs.Seek(cmdOffset, SeekOrigin.Begin);
                using (var sr = new StreamReader(fs, System.Text.Encoding.UTF8, false, 4096, true))
                {
                    string chunk = sr.ReadToEnd();
                    cmdOffset = fs.Position;
                    if (!string.IsNullOrEmpty(chunk))
                    {
                        string combined = pendingLineFragment + chunk;
                        string[] parts = combined.Split(new[] { '\n' }, StringSplitOptions.None);
                        int completeCount = parts.Length - 1;
                        pendingLineFragment = parts[parts.Length - 1];
                        for (int i = 0; i < completeCount; i++)
                        {
                            string trimmed = parts[i].Trim();
                            if (!string.IsNullOrEmpty(trimmed) && !trimmed.StartsWith("#"))
                            {
                                cmdQueue.Enqueue(trimmed);
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            UnityEngine.Debug.LogWarning("[VerifyProbe] Command poll error: " + ex.Message);
        }
    }

    private IEnumerator ExecuteCommandLine(string raw)
    {
        busy = true;
        JObject obj;
        try
        {
            if (raw.StartsWith("{"))
            {
                obj = JObject.Parse(raw);
            }
            else
            {
                obj = ParseSimpleCommand(raw);
            }
        }
        catch (Exception ex)
        {
            EmitCmdResult("parse", false, ex.Message, null);
            busy = false;
            yield break;
        }

        string cmd = (string)obj["cmd"] ?? "";
        string id = (string)obj["req_id"];
        bool ok = true;
        string msg = "ok";
        object extra = null;

        if (cmd == "wait_frames")
        {
            int frames = obj.Value<int?>("frames") ?? 10;
            for (int i = 0; i < frames; i++)
            {
                yield return null;
            }
        }
        else if (cmd == "wait_seconds")
        {
            float sec = obj.Value<float?>("seconds") ?? 1f;
            float end = Time.unscaledTime + sec;
            while (Time.unscaledTime < end)
            {
                yield return null;
            }
        }
        else if (cmd == "wait_scene")
        {
            string target = obj.Value<string>("scene") ?? "";
            float timeout = obj.Value<float?>("timeout") ?? 20f;
            float deadline = Time.unscaledTime + timeout;
            while (SceneManager.GetActiveScene().name != target && Time.unscaledTime < deadline)
            {
                yield return null;
            }
            if (SceneManager.GetActiveScene().name != target)
            {
                ok = false;
                msg = "Timed out waiting for scene " + target + " (active=" + SceneManager.GetActiveScene().name + ")";
            }
        }
        else if (cmd == "wait_localization")
        {
            float timeout = obj.Value<float?>("timeout") ?? 15f;
            float deadline = Time.unscaledTime + timeout;
            while (!LocalizationSettings.InitializationOperation.IsDone && Time.unscaledTime < deadline)
            {
                yield return null;
            }
            ok = LocalizationSettings.InitializationOperation.IsDone;
            if (!ok) msg = "Localization initialization timed out";
        }
        else if (cmd == "close_welcome")
        {
            try
            {
                if (MainMenuUIController.Instance != null &&
                    MainMenuUIController.Instance.welcomePanel != null &&
                    MainMenuUIController.Instance.welcomePanel.activeSelf)
                {
                    MainMenuUIController.Instance.CloseWelcomePanel();
                }
            }
            catch (Exception ex)
            {
                ok = false;
                msg = ex.Message;
            }
        }
        else if (cmd == "open_options")
        {
            try
            {
                if (MainMenuUIController.Instance != null)
                {
                    MainMenuUIController.Instance.OnOptionClick();
                }
                if (GameOptionUIManager.Instance != null && !GameOptionUIManager.Instance.IsOpen)
                {
                    if (StoreUIManager.Instance != null)
                    {
                        var esc = UnityEngine.Object.FindObjectOfType<EscapeUIManager>(true);
                        if (esc != null)
                        {
                            esc.OpenEscapeMenu();
                            esc.OnOption();
                        }
                        else
                        {
                            GameOptionUIManager.Instance.OpenUI();
                        }
                    }
                    else
                    {
                        GameOptionUIManager.Instance.OpenUI();
                    }
                }
                ok = GameOptionUIManager.Instance != null && GameOptionUIManager.Instance.IsOpen;
                if (!ok) msg = "GameOptionUIManager did not open";
            }
            catch (Exception ex)
            {
                ok = false;
                msg = ex.ToString();
            }
        }
        else if (cmd == "set_option")
        {
            try
            {
                string optId = obj.Value<string>("id") ?? "";
                JToken valTok = obj["value"];
                ok = SetOptionViaUI(optId, valTok, out msg);
            }
            catch (Exception ex)
            {
                ok = false;
                msg = ex.ToString();
            }
        }
        else if (cmd == "rebind_key")
        {
            try
            {
                string bindId = obj.Value<string>("id") ?? "";
                string keyName = obj.Value<string>("key") ?? "";
                ok = RebindKeyViaUI(bindId, keyName, out msg);
            }
            catch (Exception ex)
            {
                ok = false;
                msg = ex.ToString();
            }
        }
        else if (cmd == "apply_options")
        {
            try
            {
                ok = ApplyOptionsViaUI(out msg);
            }
            catch (Exception ex)
            {
                ok = false;
                msg = ex.ToString();
            }
        }
        else if (cmd == "close_options")
        {
            if (GameOptionUIManager.Instance != null)
            {
                GameOptionUIManager.Instance.CloseUI();
            }
        }
        else if (cmd == "set_locale")
        {
            try
            {
                int idx = obj.Value<int?>("index") ?? 0;
                if (MainMenuUIController.Instance != null && MainMenuUIController.Instance.localeDropdown != null)
                {
                    MainMenuUIController.Instance.localeDropdown.value = idx;
                    MainMenuUIController.Instance.OnLocaleChanged(idx);
                }
                else
                {
                    ok = false;
                    msg = "localeDropdown unavailable";
                }
            }
            catch (Exception ex)
            {
                ok = false;
                msg = ex.ToString();
            }
        }
        else if (cmd == "new_game")
        {
            bool skipIntro = obj.Value<bool?>("skipIntro") ?? true;
            string scenarioId = obj.Value<string>("scenario") ?? "generalist";
            yield return StartCoroutine(DriveNewGameUI(scenarioId, skipIntro, r => { ok = r.ok; msg = r.msg; }));
        }
        else if (cmd == "save_game")
        {
            try
            {
                if (PlayerStore.Instance == null)
                {
                    ok = false;
                    msg = "PlayerStore.Instance is null";
                }
                else
                {
                    PlayerStore.Instance.SaveGame();
                    extra = new
                    {
                        slotId = PlayerStore.Instance.saveSlotId,
                        runID = PlayerStore.Instance.runID,
                        playerCash = PlayerStore.Instance.playerCash,
                        dayCounter = StoreStation.Instance != null ? StoreStation.Instance.dayCounter : -1,
                        saveFile = SaveFiles.AbsolutePath(SaveFiles.Slot(PlayerStore.Instance.saveSlotId))
                    };
                }
            }
            catch (Exception ex)
            {
                ok = false;
                msg = ex.ToString();
            }
        }
        else if (cmd == "load_game")
        {
            int? slotOpt = obj.Value<int?>("slotId");
            yield return StartCoroutine(DriveLoadGameUI(slotOpt, r => { ok = r.ok; msg = r.msg; }));
        }
        else if (cmd == "fps_reset")
        {
            frameMs.Clear();
            totalFrameMs = 0.0;
            totalFrames = 0;
            stallCount = 0;
        }
        else if (cmd == "fps_summary")
        {
            extra = ComputeFpsSummary();
            EmitEvent("fps_summary", extra);
        }
        else if (cmd == "dump_state")
        {
            extra = BuildSnapshot();
            EmitEvent("snapshot", extra);
        }
        else if (cmd == "quit")
        {
            EmitCmdResult(cmd, true, "quitting", BuildSnapshot(), id);
            if (MainMenuUIController.Instance != null)
            {
                MainMenuUIController.Instance.OnExitClick();
            }
            else
            {
                var esc = UnityEngine.Object.FindObjectOfType<EscapeUIManager>(true);
                if (esc != null)
                {
                    esc.OnExit();
                }
                else
                {
                    Application.Quit();
                }
            }
            busy = false;
            yield break;
        }
        else
        {
            ok = false;
            msg = "Unknown command: " + cmd;
        }

        EmitCmdResult(cmd, ok, msg, extra ?? BuildSnapshot(), id);
        busy = false;
    }

    private JObject ParseSimpleCommand(string raw)
    {
        string[] parts = raw.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var o = new JObject();
        o["cmd"] = parts.Length > 0 ? parts[0] : "";
        if (parts.Length > 1)
        {
            if (o["cmd"].ToString() == "wait_frames" && int.TryParse(parts[1], out int f))
            {
                o["frames"] = f;
            }
            else if (o["cmd"].ToString() == "wait_seconds" && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float s))
            {
                o["seconds"] = s;
            }
            else if (o["cmd"].ToString() == "wait_scene")
            {
                o["scene"] = parts[1];
            }
            else if (o["cmd"].ToString() == "load_game" && int.TryParse(parts[1], out int slot))
            {
                o["slotId"] = slot;
            }
        }
        return o;
    }

    private CustomUIWindow GetOptionsWindow()
    {
        if (GameOptionUIManager.Instance == null || !GameOptionUIManager.Instance.IsOpen)
        {
            return null;
        }
        var f = typeof(GameOptionUIManager).GetField("window", BindingFlags.Instance | BindingFlags.NonPublic);
        return f?.GetValue(GameOptionUIManager.Instance) as CustomUIWindow;
    }

    private bool SetOptionViaUI(string optId, JToken valTok, out string msg)
    {
        msg = "ok";
        CustomUIWindow win = GetOptionsWindow();
        if (win == null)
        {
            msg = "Options window is not open";
            return false;
        }
        CustomUIElement elem = win.Get(optId);
        if (elem == null || !elem.IsAlive)
        {
            msg = "Option UI element not found: " + optId;
            return false;
        }
        GameOptionRegistry.Entry entry = GameOptionRegistry.Find(optId);
        if (entry == null)
        {
            msg = "GameOptionRegistry entry not found: " + optId;
            return false;
        }

        switch (entry.kind)
        {
            case GameOptionRegistry.Kind.Toggle:
                elem.SetBool(valTok != null && valTok.Value<bool>(), true);
                break;
            case GameOptionRegistry.Kind.Slider:
                elem.SetFloat(valTok != null ? valTok.Value<float>() : entry.min, true);
                break;
            case GameOptionRegistry.Kind.Dropdown:
                elem.SetIndex(valTok != null ? valTok.Value<int>() : 0, true);
                break;
            default:
                msg = "Use rebind_key for keybind option " + optId;
                return false;
        }
        return true;
    }

    private bool RebindKeyViaUI(string bindingId, string keyName, out string msg)
    {
        msg = "ok";
        if (GameOptionUIManager.Instance == null || !GameOptionUIManager.Instance.IsOpen)
        {
            msg = "Options window is not open";
            return false;
        }
        if (!Enum.TryParse<KeyCode>(keyName, true, out KeyCode key))
        {
            msg = "Invalid KeyCode: " + keyName;
            return false;
        }

        string optId = bindingId.StartsWith("key_") ? bindingId : GameOptionRegistry.KeyBindOptionId(bindingId);
        CustomUIWindow win = GetOptionsWindow();
        CustomUIElement btnElem = win?.Get(optId);
        if (btnElem == null || btnElem.button == null)
        {
            msg = "KeyBind button not found: " + optId;
            return false;
        }

        // Click the real keybind button to enter capture mode
        btnElem.button.onClick.Invoke();
        if (KeyBindHelper.CapturingOptionId != optId)
        {
            msg = "Did not enter key capture mode for " + optId;
            return false;
        }

        // Validate reserved/conflict using GameOptionUIManager's real rules
        if (KeyBindHelper.IsReserved(key))
        {
            typeof(GameOptionUIManager).GetMethod("EndCapture", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(GameOptionUIManager.Instance, null);
            msg = "Key is reserved: " + keyName;
            return false;
        }

        var pendingField = typeof(GameOptionUIManager).GetField("pendingKeys", BindingFlags.Instance | BindingFlags.NonPublic);
        var pending = pendingField?.GetValue(GameOptionUIManager.Instance) as Dictionary<string, KeyCode>;
        if (pending == null)
        {
            msg = "pendingKeys unavailable";
            return false;
        }

        var findOwner = typeof(GameOptionUIManager).GetMethod("FindPendingKeyOwner", BindingFlags.Instance | BindingFlags.NonPublic);
        string conflictOwner = findOwner?.Invoke(GameOptionUIManager.Instance, new object[] { key, optId }) as string;
        if (conflictOwner != null)
        {
            typeof(GameOptionUIManager).GetMethod("EndCapture", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(GameOptionUIManager.Instance, null);
            msg = "Key conflicts with " + conflictOwner;
            return false;
        }

        pending[optId] = key;
        typeof(GameOptionUIManager).GetMethod("SetKeyBindStatus", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(GameOptionUIManager.Instance, new object[] { "" });
        typeof(GameOptionUIManager).GetMethod("EndCapture", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(GameOptionUIManager.Instance, null);
        typeof(GameOptionUIManager).GetMethod("RefreshRules", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(GameOptionUIManager.Instance, null);
        return true;
    }

    private bool ApplyOptionsViaUI(out string msg)
    {
        msg = "ok";
        CustomUIWindow win = GetOptionsWindow();
        if (win == null)
        {
            msg = "Options window is not open";
            return false;
        }
        CustomUIElement applyBtn = win.Get("apply");
        if (applyBtn != null && applyBtn.button != null)
        {
            applyBtn.button.onClick.Invoke();
            return true;
        }
        GameOptionUIManager.Instance.OnApplySetting();
        return true;
    }

    private IEnumerator DriveNewGameUI(string scenarioId, bool skipIntro, Action<(bool ok, string msg)> done)
    {
        if (MainMenuUIController.Instance == null)
        {
            done((false, "MainMenuUIController.Instance is null"));
            yield break;
        }

        MainMenuUIController.Instance.OnNewGameClick();
        yield return null;

        if (!NewGameSpecializationUI.IsOpen)
        {
            done((false, "NewGameSpecializationUI did not open"));
            yield break;
        }

        // Click real continueButton on NewGameSpecializationUI
        var specFrameField = typeof(NewGameSpecializationUI).GetField("frame", BindingFlags.Static | BindingFlags.NonPublic);
        var specFrame = specFrameField?.GetValue(null) as NewGamePanelFrame;
        if (specFrame == null || specFrame.continueButton == null)
        {
            done((false, "NewGameSpecializationUI frame/continueButton missing"));
            yield break;
        }
        specFrame.continueButton.onClick.Invoke();
        yield return null;

        if (MainMenuUIController.Instance.confirmPanelUIManager != null &&
            MainMenuUIController.Instance.confirmPanelUIManager.panel != null &&
            MainMenuUIController.Instance.confirmPanelUIManager.panel.activeSelf)
        {
            MainMenuUIController.Instance.confirmPanelUIManager.OnYesClick();
            yield return null;
        }

        if (!NewGamePerksUI.IsOpen)
        {
            done((false, "NewGamePerksUI did not open"));
            yield break;
        }

        var perksFrameField = typeof(NewGamePerksUI).GetField("frame", BindingFlags.Static | BindingFlags.NonPublic);
        var perksFrame = perksFrameField?.GetValue(null) as NewGamePanelFrame;
        if (perksFrame == null || perksFrame.continueButton == null)
        {
            done((false, "NewGamePerksUI frame/continueButton missing"));
            yield break;
        }
        perksFrame.continueButton.onClick.Invoke();
        yield return null;

        if (!NewGameDifficultyUI.IsOpen)
        {
            done((false, "NewGameDifficultyUI did not open"));
            yield break;
        }

        var diffFrameField = typeof(NewGameDifficultyUI).GetField("frame", BindingFlags.Static | BindingFlags.NonPublic);
        var diffFrame = diffFrameField?.GetValue(null) as NewGameDifficultyFrame;
        if (diffFrame == null || diffFrame.continueButton == null)
        {
            done((false, "NewGameDifficultyUI frame/continueButton missing"));
            yield break;
        }

        if (skipIntro && !NewGameData.Instance.skipIntro && diffFrame.skipIntro != null && diffFrame.skipIntro.button != null)
        {
            diffFrame.skipIntro.button.onClick.Invoke();
            yield return null;
            if (MainMenuUIController.Instance.confirmPanelUIManager != null &&
                MainMenuUIController.Instance.confirmPanelUIManager.panel != null &&
                MainMenuUIController.Instance.confirmPanelUIManager.panel.activeSelf)
            {
                MainMenuUIController.Instance.confirmPanelUIManager.OnYesClick();
                yield return null;
            }
        }

        diffFrame.continueButton.onClick.Invoke();
        done((true, "ok"));
    }

    private IEnumerator DriveLoadGameUI(int? requestedSlotId, Action<(bool ok, string msg)> done)
    {
        if (MainMenuUIController.Instance == null)
        {
            done((false, "MainMenuUIController.Instance is null"));
            yield break;
        }

        MainMenuUIController.Instance.OnLoadGameClick();
        yield return null;

        if (!LoadGameUI.IsOpen)
        {
            done((false, "LoadGameUI did not open"));
            yield break;
        }

        List<int> slots = SaveUIManager.GetOrderedSlotIds();
        if (slots == null || slots.Count == 0)
        {
            done((false, "No save slots available"));
            yield break;
        }

        int slotId = requestedSlotId.HasValue && slots.Contains(requestedSlotId.Value) ? requestedSlotId.Value : slots[0];
        var onLoadMethod = typeof(LoadGameUI).GetMethod("OnLoadClicked", BindingFlags.Static | BindingFlags.NonPublic);
        if (onLoadMethod == null)
        {
            done((false, "LoadGameUI.OnLoadClicked not found"));
            yield break;
        }

        onLoadMethod.Invoke(null, new object[] { slotId, null, null });
        yield return null;

        // If a dialog appeared (e.g. locale mismatch), confirm it via LoadGameUI's dialogConfirm button
        var frameField = typeof(LoadGameUI).GetField("frame", BindingFlags.Static | BindingFlags.NonPublic);
        var lgFrame = frameField?.GetValue(null) as LoadGameFrame;
        if (lgFrame != null && lgFrame.dialogRoot != null && lgFrame.dialogRoot.activeSelf && lgFrame.dialogConfirm != null && lgFrame.dialogConfirm.button != null)
        {
            lgFrame.dialogConfirm.button.onClick.Invoke();
            yield return null;
        }

        done((true, "loading slot " + slotId));
    }

    private object ComputeFpsSummary()
    {
        int count = frameMs.Count;
        if (count == 0)
        {
            return new { count = 0, avgFps = 0f, minFps = 0f, p95FrameMs = 0f, p99FrameMs = 0f, onePercentLowFps = 0f, maxFrameMs = 0f, stallCount = stallCount };
        }
        var sorted = new List<float>(frameMs);
        sorted.Sort();
        float p95 = sorted[Mathf.Clamp((int)(0.95f * (count - 1)), 0, count - 1)];
        float p99 = sorted[Mathf.Clamp((int)(0.99f * (count - 1)), 0, count - 1)];
        float maxMs = sorted[count - 1];
        float avgMs = totalFrames > 0 ? (float)(totalFrameMs / totalFrames) : p95;
        float avgFps = avgMs > 0f ? 1000f / avgMs : 0f;
        float minFps = maxMs > 0f ? 1000f / maxMs : 0f;
        float onePctFps = p99 > 0f ? 1000f / p99 : 0f;
        return new
        {
            count = count,
            totalFrames = totalFrames,
            avgFrameMs = avgMs,
            avgFps = avgFps,
            minFps = minFps,
            p95FrameMs = p95,
            p99FrameMs = p99,
            onePercentLowFps = onePctFps,
            maxFrameMs = maxMs,
            stallCount = stallCount
        };
    }

    private object BuildSnapshot()
    {
        float lastMs = frameMs.Count > 0 ? frameMs[frameMs.Count - 1] : Time.unscaledDeltaTime * 1000f;
        float instFps = lastMs > 0f ? 1000f / lastMs : 0f;

        var opt = EmporiumOption.Instance;
        object optObj = opt == null ? null : new
        {
            masterVolume = opt.masterVolume,
            musicVolume = opt.musicVolume,
            backgroundVolume = opt.backgroundVolume,
            dialogVolume = opt.dialogVolume,
            fullscreenMode = opt.fullscreenMode,
            resolution = opt.resolution,
            borderlessDivisor = opt.borderlessDivisor,
            enableFpsCap = opt.enableFpsCap,
            fpsCapWhileMinimized = opt.fpsCapWhileMinimized,
            restoreDisplayAfterFocus = opt.restoreDisplayAfterFocus,
            dialogSpeed = opt.dialogSpeed,
            dialogBubbleScale = opt.dialogBubbleScale,
            enableTypewriterEffect = opt.enableTypewriterEffect,
            autoNextDialog = opt.autoNextDialog,
            autoCallNext = opt.autoCallNext,
            saveHistoryDays = opt.saveHistoryDays,
            singleClickInteract = opt.singleClickInteract,
            disableSortMenu = opt.disableSortMenu,
            sortAutoRotate = opt.sortAutoRotate,
            consentAnalytics = opt.consentAnalytics
        };

        var keybinds = new Dictionary<string, string>();
        try
        {
            foreach (var b in KeyBindHelper.Bindings)
            {
                keybinds[b.id] = KeyBindHelper.Get(b.id).ToString();
            }
        }
        catch { }

        List<int> activeSlots = null;
        try
        {
            activeSlots = SaveFiles.IndexLoad("activeSaveSlotId", new List<int>());
        }
        catch { }

        bool locReady = false;
        string localeCode = "";
        string locSample = "";
        try
        {
            locReady = LocalizationSettings.InitializationOperation.IsDone;
            localeCode = LocHelper.GetCurrentLocaleCode();
            if (locReady)
            {
                locSample = LocHelper.GetLocalizedMainMenu("load_game");
            }
        }
        catch { }

        object playerStoreObj = null;
        try
        {
            if (PlayerStore.Instance != null)
            {
                int itemCount = -1;
                if (EmporiumEntry.Instance != null)
                {
                    itemCount = EmporiumEntry.Instance.GetAllItems().Count;
                }
                playerStoreObj = new
                {
                    saveSlotId = PlayerStore.Instance.saveSlotId,
                    runID = PlayerStore.Instance.runID,
                    playerCash = PlayerStore.Instance.playerCash,
                    dayCounter = StoreStation.Instance != null ? StoreStation.Instance.dayCounter : -1,
                    itemCount = itemCount
                };
            }
        }
        catch { }

        bool steamInit = false;
        try
        {
            var sField = typeof(SteamManager).GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic);
            var sInst = sField?.GetValue(null) as SteamManager;
            if (sInst != null)
            {
                steamInit = SteamManager.Initialized;
            }
        }
        catch { }

        return new
        {
            ts = DateTime.UtcNow.ToString("O"),
            frame = Time.frameCount,
            scene = SceneManager.GetActiveScene().name,
            fps = instFps,
            frameTimeMs = lastMs,
            fpsSummary = ComputeFpsSummary(),
            screenWidth = Screen.width,
            screenHeight = Screen.height,
            systemWidth = Display.main != null ? Display.main.systemWidth : 0,
            systemHeight = Display.main != null ? Display.main.systemHeight : 0,
            fullScreenMode = Screen.fullScreenMode.ToString(),
            vSyncCount = QualitySettings.vSyncCount,
            targetFrameRate = Application.targetFrameRate,
            audioListenerVolume = AudioListener.volume,
            persistentDataPath = Application.persistentDataPath,
            steamInitialized = steamInit,
            optionsOpen = GameOptionUIManager.Instance != null && GameOptionUIManager.Instance.IsOpen,
            options = optObj,
            keybinds = keybinds,
            activeSaveSlots = activeSlots,
            playerStore = playerStoreObj,
            localizationReady = locReady,
            locale = localeCode,
            localizedSample = locSample
        };
    }

    private void EmitCmdResult(string cmd, bool ok, string message, object data, string reqId = null)
    {
        EmitEvent("cmd_result", new
        {
            cmd = cmd,
            req_id = reqId,
            ok = ok,
            message = message,
            data = data
        });
    }

    private void EmitEvent(string ev, object payload)
    {
        if (string.IsNullOrEmpty(logPath))
        {
            return;
        }
        try
        {
            string line = JsonConvert.SerializeObject(new
            {
                @event = ev,
                payload = payload
            }, Formatting.None);
            File.AppendAllText(logPath, line + "\n");
        }
        catch (Exception ex)
        {
            UnityEngine.Debug.LogWarning("[VerifyProbe] Failed to write telemetry: " + ex.Message);
        }
    }
}
