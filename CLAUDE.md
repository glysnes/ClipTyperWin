# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

ClipTyper for Windows is a tray app (C#/.NET 10, WinForms, no Visual Studio solution) that types text as synthetic keystrokes, for RDP sessions where paste is blocked. It is the Windows counterpart of ClipTyper for Mac (sibling folder `../ClipTyper`). Read the Mac app freely as the reference for behaviour and design, but do not modify it from here. UI strings and code comments are in Norwegian. Keep it that way.

## Status and plan

Built in phases, each one usable on its own:

1. Tray icon, typing the clipboard as keystrokes (hotkey Ctrl+Alt+Shift+V, or the menu with a countdown), Esc to cancel, target layout, Ctrl+Alt+End to RDP, start at login. **(builds; not yet tested on Windows)**
2. Clipboard history with hold-to-browse (Ctrl+Shift+V) and the rolling-wheel overlay, mirroring the Mac design (`Picker.swift` there). **(builds; not yet tested on Windows)**
3. Password list (DPAPI / Credential Manager), functions (named commands), code mode, username ⇥ password.
4. Auto-update from this repo's GitHub Releases.

## Build and run

```bash
./build.sh    # on the Mac: dotnet publish → dist/ClipTyper.exe (win-x64, self-contained single file)
```

Public GitHub repo: `glysnes/ClipTyperWin` (separate from the Mac repo, whose updater reads `releases/latest` there). Releases carry `ClipTyper.exe` as the asset: bump `VERSION`, commit, push, build, then `gh release create v$(cat VERSION) dist/ClipTyper.exe`. The exe is not code-signed, so SmartScreen warns on first run.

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
- `ClipboardHistory`: `AddClipboardFormatListener` on a message-only window (no polling). Keeps 20 items and moves duplicates to the top. Skips content carrying `ExcludeClipboardContentFromMonitorProcessing` (other apps' secrets and our own hidden pastes). Content with `CanIncludeInClipboardHistory` is kept but marked concealed (shown as ••••••, never persisted). `HistoryVault` encrypts it with DPAPI (CurrentUser + entropy) to `%APPDATA%\ClipTyper\history.bin`, 3 s after a change and on quit. If decryption fails, history starts empty.
- `Picker`: hold-to-browse. A session starts from the Ctrl+Shift+V hotkey, then installs a `WH_KEYBOARD_LL` hook that swallows every non-modifier key while the session lasts (installed last, so it runs before Remote Desktop's own hook; also stops Ctrl+Shift+Esc from opening Task Manager). It polls Ctrl/Shift every 30 ms and commits when either is released. It pastes by default, but types when an RDP client was in front. Each press of Alt toggles between paste and type (holding it at session start counts as one press; an Alt already down is added to `down` so its auto-repeat doesn't toggle). The overlay's chips and key hints have fixed slots for the whole session: chips that are off are drawn as faint outlines, and each label is as wide as its widest variant, so nothing moves when you toggle. K = code mode, E = Norwegian⇄US for the session, Del = remove, Esc or Q = cancel (Q exists because Ctrl+Shift+Esc never reaches Windows in some VMs, e.g. UTM on a Mac; the Mac app has no Q). `Session` already has the Enter/username/save-as fields for phase 3.
- `Overlay`: a layered, no-activate, click-through, topmost window, excluded from capture (`WDA_EXCLUDEFROMCAPTURE`), drawn with GDI+ and presented with `UpdateLayeredWindow`. It has the same layout and rolling wheel as the Mac app: each row has a float position animated over 0.7 s with cubic-bezier(0.2, 0.8, 0.25, 1), and its line/full-view alpha and y are derived from that position. The band in the middle is fixed (72 px history, 60 px names). Height never shrinks within a session, and the top edge stays fixed. Icons are Segoe Fluent Icons / MDL2 code points written as numbers.
- Delivery (`TrayApp.Deliver`): typing goes through `TypeText` (with code mode, username ⇥, per-session target). Pasting puts text on the clipboard and sends Ctrl+V as virtual keys. Secrets and transient text get the three exclusion formats, and the previous clipboard is restored after 1.5 s if it hasn't changed (`GetClipboardSequenceNumber`).
- `Settings`: JSON in `%APPDATA%\ClipTyper\settings.json`. `Autostart`: `HKCU\...\Run`.

## Security invariants (same as the Mac app)

- Clipboard content, history and passwords must never be logged or written to disk in plaintext. Do not add logging of content. `settings.json` holds options only.
- Error messages for secret text must not reveal characters (the `secret` flag in `TypeText`).
- From phase 2: the overlay window must be excluded from screen capture (`SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)`), and secrets placed on the clipboard must be kept out of Windows clipboard history and cloud sync (`ExcludeClipboardContentFromMonitorProcessing` / `CanIncludeInClipboardHistory=0` formats).
