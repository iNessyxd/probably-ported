// Native macOS ARM64 launcher for Unity 2021.3.45f2 Standalone Player.
// Registers Unity's PlayerApplication + PlayerAppDelegate and standard Cocoa menu bar
// (normally instantiated by MainMenu.nib when built from Unity Editor) before entering PlayerMain.

#import <Cocoa/Cocoa.h>
#include <stdbool.h>
#include <stdlib.h>
#include <string.h>

extern int _Z10PlayerMainiPPKc(int argc, const char** argv);

static id g_playerDelegate = nil;

static bool has_arg(int argc, const char** argv, const char* flag) {
    for (int i = 1; i < argc; i++) {
        if (argv[i] && strcmp(argv[i], flag) == 0) {
            return true;
        }
    }
    return false;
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
        // Provide AppID for Valve's libsteam_api.dylib when Steam for macOS is running
        // (Probably Stolen ships a Windows depot only on Steam, so Steam cannot launch it directly on macOS).
        setenv("SteamAppId", "4348910", 0);
        setenv("SteamGameId", "4348910", 0);

        bool headless = has_arg(argc, argv, "-batchmode") || has_arg(argc, argv, "-nographics");
        if (!headless) {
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
