# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

ClipTyper for Windows is a tray app (C#/.NET 10, WinForms, no Visual Studio solution) that types text as synthetic keystrokes, for RDP sessions where paste is blocked. It is the Windows counterpart of ClipTyper for Mac (sibling folder `../ClipTyper`). Read the Mac app freely as the reference for behaviour and design, but do not modify it from here. UI strings and code comments are in Norwegian. Keep it that way.

## Status and plan

Built in phases, each one usable on its own:

1. Tray icon, typing the clipboard as keystrokes (hotkey Ctrl+Alt+Shift+V, or the menu with a countdown), Esc to cancel, target layout, Ctrl+Alt+End to RDP, start at login. **(builds; not yet tested on Windows)**
2. Clipboard history with hold-to-browse and the rolling-wheel overlay, mirroring the Mac design (`Picker.swift` there).
3. Password list (DPAPI / Credential Manager), functions (named commands), code mode, username ⇥ password.
4. Auto-update from this repo's GitHub Releases.

## Build and run

```bash
./build.sh    # on the Mac: dotnet publish → dist/ClipTyper.exe (win-x64, self-contained single file)
```

The build runs in a temp dir because this folder is in iCloud Drive. `dist/` is in iCloud too, so the user can fetch the exe on the Windows laptop. Claude cannot run the app. The user tests on a Windows 11 laptop and reports back, often with phone photos. There are no tests. Verify by building with zero warnings (`-warnaserror`).

Never put invisible or private-use characters raw in source files (zero-width, NBSP, line separators, icon-font glyphs). Write them as `\uXXXX` or numeric code points. Some editing tools turn `\u` escapes into the raw character, so check the file afterwards.

Keep it as a plain `.csproj` built by `build.sh`. Do not add a `.sln`, XAML or NuGet packages without asking. XAML/WPF markup compilation is unreliable when building on macOS. If WPF is needed (e.g. for the overlay), write it in code.

## Architecture

- `Program.cs`: single-instance mutex, then `TrayApp` (an `ApplicationContext`; no windows).
- `TrayApp`: owns settings, hotkeys, the tray menu and the typing flow (`Start` → `TypeText` on a background thread, UI updates marshalled through a hidden `Control`). Clicking the tray menu steals focus, so `ForegroundTracker` remembers the last real foreground window (not the taskbar, not us) and `Restore()` gives focus back before typing from the menu.
- `Typer`: `SendInput`. In scancode mode (Norwegian/US) every character, including modifiers, is sent as scan codes, because RDP forwards scan codes and the remote side applies its own layout. AltGr = right Alt (extended 0x38), optionally Ctrl+Alt. Unicode mode sends `KEYEVENTF_UNICODE` (VK_PACKET). Newline, tab and space are always scan codes. `timeBeginPeriod(1)` is active while typing, since `Sleep` otherwise rounds up to ~15.6 ms.
- `KeyMap`: char → `Stroke`, built from Windows itself (`LoadKeyboardLayout` + `VkKeyScanEx` + `MapVirtualKeyEx`), with dead keys detected by `ToUnicodeEx` (flag 0x4 so keyboard state isn't touched) and followed by a space when typed. A layout that wasn't already installed is unloaded again, so it doesn't appear in the user's language switcher.
- `Hooks.cs`: `HotKeys` (`RegisterHotKey` on a message-only `NativeWindow`), `EscWatcher` (a `WH_KEYBOARD_LL` hook, only while typing, which ignores `LLKHF_INJECTED` so our own keystrokes never cancel), and `ForegroundTracker` (`SetWinEventHook(EVENT_SYSTEM_FOREGROUND)`, RDP detection by process name `mstsc`/`msrdc`). Delegates passed to Win32 are kept in fields so the GC doesn't collect them.
- `TrayIcons`: icons drawn at runtime with the Segoe Fluent Icons / MDL2 keyboard glyph: idle (matches light/dark taskbar), yellow while typing, digits during the countdown.
- `Settings`: JSON in `%APPDATA%\ClipTyper\settings.json`. `Autostart`: `HKCU\...\Run`.

## Security invariants (same as the Mac app)

- Clipboard content, history and passwords must never be logged or written to disk in plaintext. Do not add logging of content. `settings.json` holds options only.
- Error messages for secret text must not reveal characters (the `secret` flag in `TypeText`).
- From phase 2: the overlay window must be excluded from screen capture (`SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)`), and secrets placed on the clipboard must be kept out of Windows clipboard history and cloud sync (`ExcludeClipboardContentFromMonitorProcessing` / `CanIncludeInClipboardHistory=0` formats).
