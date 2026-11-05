# Product

<!-- impeccable:product-schema 1 -->

## Platform

Windows desktop: WinForms on Windows 10/11, targeting .NET Framework 4.7.2 or later.

## Users

Inferred from the user's explicit brief: a Windows player who wants to temporarily free CPU time while doing other work, then return to a compatible local single-player game.

## Product Purpose

Freeze one running game process and let the player continue it later from the system tray. Success means making pause/resume straightforward without implying that game state was saved to disk.

## Positioning

Uses in-memory Windows process suspension rather than a game-specific save or a disk snapshot; compatibility is not universal.

## Operating Context

The player selects a visible desktop process in the compact main window or right-clicks the notification-area icon to choose and suspend one directly. Quick Resume hides the game's main window while it is suspended, then restores its original window placement on resume.

## Capabilities and Constraints

- One process can be suspended at a time; the process must remain in RAM and Quick Resume should remain running.
- The process list is limited to visible desktop windows and excludes common Windows system processes; not every game will appear or be controllable.
- Quick Resume excludes its own process, processes outside the current Windows session, and executables under the Windows directory.
- The game window's original visible/minimized/maximized placement is recorded. Windows that were already hidden are not shown on resume; a closed or replaced window is not restored.
- The UI uses a Per-Monitor V2 DPI-aware manifest with older DPI-awareness fallbacks and WinForms DPI autoscaling.
- Suspension uses undocumented, unsupported Windows NT APIs and may fail because of permissions, game behavior, compatibility, or anti-cheat software.
- This is intended for compatible local single-player games, not online or multiplayer sessions.
- A reboot, power loss, forced termination, or application crash can lose state or prevent recovery.

## Brand Commitments

The working product name is Quick Resume. The interface should not imply equivalence with console-level game snapshots.

## Evidence on Hand

No game-specific integrations, compatibility list, or external test evidence is available.

## Product Principles

- Make the current process state immediately legible.
- Keep resume accessible from the system tray.
- State the RAM-only behavior and limitations honestly.
- Report operating-system failures rather than pretending an action succeeded.
