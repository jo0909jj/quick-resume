# Quick Resume (Windows MVP)

Quick Resume can freeze one currently running, visible desktop process and continue it later from the notification area (system tray). It is intended only as an experiment for compatible local single-player games.

## Build and run

Requirements: Windows 10/11, .NET Framework 4.7.2 or later, and the built-in .NET Framework C# compiler (`csc.exe`). The .NET SDK and third-party packages are not required.

```powershell
.\build.ps1
.\run.bat
```

If `QuickResume.exe` is currently open, build and test a separate output without replacing it:

```powershell
.\build.ps1 -OutputPath .\QuickResume.Test.exe
```

The original multi-size Windows icon is `QuickResume.ico` (16, 20, 24, 32, 48, 64, and 256 px). `build.ps1` verifies the icon asset and embeds it into the executable; the main window and system-tray icon load that embedded resource, so the app does not depend on its working directory. The manifest declares Windows 10 compatibility and Common Controls v6, while Per-Monitor V2 DPI awareness is configured in the app config. The script runs smoke tests using disposable child processes and fake startup settings, including startup-command quoting/state, hidden background-window behavior, icon extraction, process suspend/resume, DPI layout, window hide/restore, and direct tray-menu pause/resume. Smoke tests do not write to the real current-user Run key. To build without running those tests, use `.\build.ps1 -SkipSmokeTest`.

The app lists visible desktop windows (not a guarantee that each is a game). Select one and use the single main action to pause it. The game window is hidden from the taskbar when Quick Resume pauses it; after a successful resume, its original normal, minimized, or maximized placement is restored. If the game window was already hidden, Quick Resume leaves it hidden. The list excludes Quick Resume, NVIDIA Overlay (by exact process name or overlay window title), processes from other user sessions, and executables under the Windows directory. Other NVIDIA processes are not excluded. Full-screen, protected, elevated, or windowless games may not appear or may not be controllable. Use the small **重新整理** action to update the list.

Right-click the system-tray icon to see current eligible windows and pause one directly without opening the main window. When a game is paused, the tray menu offers a direct resume action; left-clicking the icon also resumes it. The menu retains **開啟 Quick Resume** and **安全結束**. The main window contains only the process list, one state-dependent pause/resume action, a status line, and the essential limitation note. It hides to the tray when closed.

On the first normal launch, Quick Resume enables per-user login startup in `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`; Windows starts it with `--background`, which keeps the main window hidden while leaving the tray icon available. The tray menu checkbox **登入 Windows 後在背景啟動** can disable or re-enable this setting. A preference marker under `HKCU\Software\QuickResume` remembers an explicit opt-out so later manual launches do not turn startup back on. This requires no administrator privileges.

The app configuration enables **Per-Monitor V2** DPI awareness and opts out of framework auto-resizing; the manifest keeps Windows 10 compatibility and Common Controls v6 activation without duplicating DPI settings. Quick Resume uses one manual 96-DPI logical layout scale, keeps point-sized text at its intended physical size, and recalculates row height and list columns after a monitor DPI change.

## Important limitations

- This is process suspension in RAM, **not** a game save or a disk snapshot. The game's memory remains allocated. A reboot or power loss loses the process state.
- The app uses the undocumented, unsupported Windows `NtSuspendProcess` and `NtResumeProcess` APIs. They may change, fail due to permissions or Windows/game behavior, or cause a game to hang or misbehave.
- Compatibility with any particular game, graphics driver, anti-cheat, or launcher is not guaranteed. Do not use for online or multiplayer games: freezing a process can disconnect the session or violate game rules and anti-cheat policies.
- Only one process can be suspended at a time. Quick Resume must remain running to resume it. On normal app exit it attempts to resume the process and restore the window; a crash, forced termination, shutdown, or power loss can prevent that recovery.
- Hidden or invalidated game windows are not made visible unexpectedly. If Windows refuses to restore a still-valid hidden window, Quick Resume keeps a retry action available and stays running.
- Automated testing opens the same WinForms tray menu and invokes its process and resume items. It does not synthesize a physical mouse right-click on the Windows notification-area icon, so the shell-specific right-click gesture remains to be verified interactively.
