Nook
====

A floating dock that shelves windows and keeps them one hover away.
Requires 64-bit Windows 10 (1809) or later. No separate .NET install is needed.

Start (portable zip)
  1. Extract the whole zip into a folder you can write to.
  2. Run Nook.exe. Windows SmartScreen may warn because this build is not code-signed.
  Nook lives in the notification area (tray). The dock appears once you shelve a window.

Shortcuts
  Ctrl+Alt+S         Shelve the focused window
  Ctrl+Alt+H         Hide or show the dock
  Ctrl+Alt+Shift+R   Restore all windows
  Ctrl+Alt+,         Settings

Start with Windows (Settings, General)
  This registers the folder Nook is running from. If you move or delete a portable folder, Windows
  silently stops starting it: run Nook from the new place and turn the setting on again.
  It is refused from temporary folders (running straight out of the zip) and network or removable drives.

Remove (portable zip)
  1. Turn off Start with Windows if you turned it on.
  2. Right-click the tray icon and choose Exit Nook (shelved windows are restored).
  3. Delete the folder you extracted.
  4. Optional: delete %LOCALAPPDATA%\LiveShelf to remove settings and logs.
     If you connected Claude Code or Codex tracking, their hooks run a program in that folder:
     remove those hooks first.
  The installed version uses the same settings folder, so keep it if you also have Nook installed.

Only one copy of Nook runs at a time, installed or portable.
