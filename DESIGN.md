# Quick Resume UI

## Mode

Operate: a Windows desktop utility for selecting a running game process and suspending or resuming it.

## Visual direction

A restrained dark Windows utility: near-black canvas, flat process list, and a single mint primary action. Segoe UI uses a 96-DPI design baseline and Per-Monitor scaling. The surface avoids sidebars, duplicate status cards, decorative containers, warning banners, and modal confirmations.

## Layout

- A compact header and optional refresh action sit above a readable list of visible desktop windows.
- One primary button pauses the selected process or resumes the active session.
- A single status line reports progress and recoverable errors; one essential note reads “RAM 暫停非存檔；多人／反作弊不保證”.
- A right-click on the notification-area icon lists available processes and starts suspension without opening the main window.

## Component states

- Primary action: mint fill with dark text; it switches between pause, resume, and window-restore retry.
- The secondary refresh action uses a dark surface with a fine border.
- Process rows: full-row selection with a muted teal surface and a mint selection marker.
- Errors: inline coral text with the actionable system error; if a tray operation fails, the main window is shown for recovery.

## Interaction

The process window placement is captured before hiding it. A failed suspension restores it; a successful resume restores the original normal/minimized/maximized placement. A process that was already hidden is not shown unexpectedly. The main window hides to the notification area; left-click resumes an active session, and right-click opens the refreshed process menu. Safe exit attempts recovery and stays open if recovery fails.
