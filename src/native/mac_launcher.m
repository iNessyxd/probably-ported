// Native macOS ARM64 launcher for Unity 2021.3.45f2 Standalone Player.
// Registers Unity's PlayerApplication + PlayerAppDelegate and standard Cocoa menu bar
// (normally instantiated by MainMenu.nib when built from Unity Editor) before entering PlayerMain.
// For Steam builds (when Contents/PlugIns/libsteam_api.dylib is present), verifies that the
// macOS Steam client is running before booting Unity so Steamworks can verify app ownership.

#import <Cocoa/Cocoa.h>
#include <dlfcn.h>
#include <libgen.h>
#include <limits.h>
#include <mach-o/dyld.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

extern int _Z10PlayerMainiPPKc(int argc, const char** argv);

static bool g_headless = false;
static id g_playerDelegate = nil;

static bool has_arg(int argc, const char** argv, const char* flag) {
    for (int i = 1; i < argc; i++) {
        if (argv[i] && strcmp(argv[i], flag) == 0) {
            return true;
        }
    }
    return false;
}

__attribute__((visibility("default")))
void MacPort_ShowFatalAlert(const char* title, const char* message) {
    const char* safeTitle = title ? title : "Probably Stolen";
    const char* safeMsg = message ? message : "Unable to start Probably Stolen.";
    fprintf(stderr, "[Probably Stolen] %s: %s\n", safeTitle, safeMsg);
    if (g_headless) {
        return;
    }
    void (^showBlock)(void) = ^{
        @autoreleasepool {
            [NSApplication sharedApplication];
            [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
            [NSApp activateIgnoringOtherApps:YES];
            NSAlert* alert = [[NSAlert alloc] init];
            [alert setAlertStyle:NSAlertStyleCritical];
            [alert setMessageText:[NSString stringWithUTF8String:safeTitle]];
            [alert setInformativeText:[NSString stringWithUTF8String:safeMsg]];
            [alert addButtonWithTitle:@"Quit"];
            [alert runModal];
        }
    };
    if ([NSThread isMainThread]) {
        showBlock();
    } else {
        dispatch_sync(dispatch_get_main_queue(), showBlock);
    }
}

static bool get_steam_dylib_path(char* outBuf, size_t outSize) {
    uint32_t size = PATH_MAX;
    char rawPath[PATH_MAX];
    if (_NSGetExecutablePath(rawPath, &size) != 0) {
        return false;
    }
    char resolved[PATH_MAX];
    const char* exePath = realpath(rawPath, resolved) ? resolved : rawPath;
    char dirBuf[PATH_MAX];
    strncpy(dirBuf, exePath, sizeof(dirBuf) - 1);
    dirBuf[sizeof(dirBuf) - 1] = '\0';
    char* exeDir = dirname(dirBuf);
    int written = snprintf(outBuf, outSize, "%s/../PlugIns/libsteam_api.dylib", exeDir);
    return written > 0 && (size_t)written < outSize;
}

static bool preflight_steam_if_required(void) {
    char dylibPath[PATH_MAX];
    if (!get_steam_dylib_path(dylibPath, sizeof(dylibPath))) {
        return true;
    }
    if (access(dylibPath, R_OK) != 0) {
        // Non-Steam DRM-free build (no Steamworks dylib bundled)
        return true;
    }

    // Probably Stolen (Steam AppID 4348910) currently ships Windows depots only on Steam,
    // so SteamAPI_RestartAppIfNecessary cannot relaunch via steam://rungameid/4348910 on macOS.
    // Setting SteamAppId/SteamGameId lets Valve's official libsteam_api.dylib connect directly
    // to the running macOS Steam client, where SteamAPI_Init() + BIsSubscribedApp(4348910)
    // still enforce real Steam account ownership.
    setenv("SteamAppId", "4348910", 0);
    setenv("SteamGameId", "4348910", 0);

    void* handle = dlopen(dylibPath, RTLD_NOW | RTLD_LOCAL);
    if (!handle) {
        MacPort_ShowFatalAlert(
            "Steamworks Library Missing",
            "Could not load Valve's libsteam_api.dylib. Please rebuild the port with ./scripts/build_port.sh.");
        return false;
    }

    typedef bool (*IsSteamRunningFn)(void);
    IsSteamRunningFn isSteamRunning = (IsSteamRunningFn)dlsym(handle, "SteamAPI_IsSteamRunning");
    if (!isSteamRunning) {
        dlclose(handle);
        MacPort_ShowFatalAlert(
            "Invalid Steamworks Library",
            "libsteam_api.dylib does not export SteamAPI_IsSteamRunning. Please rebuild the port cleanly.");
        return false;
    }

    bool running = isSteamRunning();
    dlclose(handle);
    if (!running) {
        MacPort_ShowFatalAlert(
            "Steam Must Be Running",
            "Probably Stolen requires Steam to be running and signed into an account that owns the game (AppID 4348910).\n\n"
            "Please launch Steam on macOS and open Probably Stolen again.");
        return false;
    }
    return true;
}

static void setup_main_menu(id delegate) {
    NSMenu* mainMenu = [[NSMenu alloc] initWithTitle:@""];

    // App menu
    NSMenuItem* appMenuItem = [[NSMenuItem alloc] init];
    [mainMenu addItem:appMenuItem];
    NSMenu* appMenu = [[NSMenu alloc] initWithTitle:@"Probably Stolen"];

    [appMenu addItemWithTitle:@"Hide Probably Stolen"
                       action:@selector(hide:)
                keyEquivalent:@"h"];
    NSMenuItem* hideOthers = [appMenu addItemWithTitle:@"Hide Others"
                                                action:@selector(hideOtherApplications:)
                                         keyEquivalent:@"h"];
    [hideOthers setKeyEquivalentModifierMask:(NSEventModifierFlagOption | NSEventModifierFlagCommand)];
    [appMenu addItemWithTitle:@"Show All"
                       action:@selector(unhideAllApplications:)
                keyEquivalent:@""];
    [appMenu addItem:[NSMenuItem separatorItem]];
    [appMenu addItemWithTitle:@"Quit Probably Stolen"
                       action:@selector(terminate:)
                keyEquivalent:@"q"];
    [appMenuItem setSubmenu:appMenu];

    // Window menu
    NSMenuItem* windowMenuItem = [[NSMenuItem alloc] init];
    [mainMenu addItem:windowMenuItem];
    NSMenu* windowMenu = [[NSMenu alloc] initWithTitle:@"Window"];
    [windowMenu addItemWithTitle:@"Minimize"
                          action:@selector(performMiniaturize:)
                   keyEquivalent:@"m"];
    NSMenuItem* fsItem = [[NSMenuItem alloc] initWithTitle:@"Toggle Full Screen"
                                                    action:@selector(ToggleFullscreen:)
                                             keyEquivalent:@"f"];
    [fsItem setKeyEquivalentModifierMask:(NSEventModifierFlagControl | NSEventModifierFlagCommand)];
    [fsItem setTarget:delegate];
    [windowMenu addItem:fsItem];
    [windowMenuItem setSubmenu:windowMenu];

    [NSApp setMainMenu:mainMenu];
    [NSApp setWindowsMenu:windowMenu];
}

int main(int argc, const char** argv) {
    @autoreleasepool {
        g_headless = has_arg(argc, argv, "-batchmode") || has_arg(argc, argv, "-nographics");

        if (!preflight_steam_if_required()) {
            return 1;
        }

        if (!g_headless) {
            Class appCls = NSClassFromString(@"PlayerApplication");
            Class delCls = NSClassFromString(@"PlayerAppDelegate");
            if (appCls && delCls) {
                [appCls sharedApplication];
                g_playerDelegate = [[delCls alloc] init];
                [NSApp setDelegate:g_playerDelegate];
                setup_main_menu(g_playerDelegate);
            }
        }
    }
    return _Z10PlayerMainiPPKc(argc, argv);
}
