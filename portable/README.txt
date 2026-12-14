Silica Mod Inspector
====================

Shows which installed Silica mods may need attention after a game update.
It only reads your game and mod folders. It never changes them.

The checks are static. A clean result does not prove that a mod works in game.


Start
-----
1. Extract the whole ZIP to a folder you can write to, for example Documents
   or D:\Tools. Do not run it from inside the ZIP. Avoid Program Files.
2. Double-click Si.ModInspector.Desktop.exe. The first scan starts by itself.

Windows may show "Windows protected your PC" because the program is not
code-signed. Only continue (More info, then Run anyway) if you trust where you
got the ZIP.

You do not need to install .NET or Git.


What you need
-------------
- 64-bit Windows 10 or 11.
- The Silica game, the Silica dedicated server, or both.
- Client API checks need the files MelonLoader generates, so start the game
  with MelonLoader at least once. Client results are marked "Provisional".


Reading the results
-------------------
- The cards show the client and server builds and what changed since the last
  scan. Builds are compared from the second scan onwards.
- Double-click a mod for its files, findings and recommended action.
- "Source unavailable" or "Release DLL unavailable" is normal unless you build
  mods yourself.
- Run Rescan after a game or mod update.


Configure paths
---------------
Silica is normally found through Steam and you need to set nothing. Use
"Configure paths" when something is not found:

- Silica client folder / Dedicated server folder: the folder that contains
  Silica.exe. A folder you enter here replaces the automatic one. Use this for
  a SteamCMD server.
- Steam libraries and other Silica locations: searched in addition to the
  automatic ones.
- Mod source folders and compiled output folders: only for mod developers.

"Save and rescan" applies the changes at once. "Use automatic discovery"
removes all your paths after you save.

Without a Steam app manifest for a folder, its build ID is unknown. The mods
are still inspected, but results are provisional and builds are not compared.


Your data
---------
Everything is kept next to the program:

  scan.local.json   your configured paths (created when you save them)
  Archive\          one folder per scan: results.txt, scan.log, comparison.json

To update the program, replace its files and keep those two. To remove it,
delete the folder. Reports contain folder paths from your computer, so check
them before sharing.

If you move the program, move those two with it to keep your history.


If something looks wrong
------------------------
- "No Silica installation was found": set the client or server folder under
  Configure paths.
- "Archive unavailable": the folder is not writable. Move the program.
- A path warning: open Configure paths. The status beside each path explains it.

Git is optional. If you build mods and have Git installed, the report also shows
each source folder's revision and whether it has uncommitted changes.
