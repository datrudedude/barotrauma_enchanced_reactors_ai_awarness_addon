# Debugging and manual testing

After implementing a feature or fixing a bug, close Barotrauma and build and install the Debug package into `LocalMods`. Run the command for your OS from the repository root.

| OS | Command |
| --- | --- |
| Windows (PowerShell) | `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build-Mod.ps1 -Configuration Debug -Install` |
| Linux (Bash) | `bash scripts/build-mod.sh --configuration Debug --install` |

For the in-game commands and scenarios, see the [manual test guide](TEST.md#manual-tests-in-barotrauma).
