# Debugging and manual testing

After implementing a feature or fixing a bug, close Barotrauma and build and install the Debug package into `LocalMods`. Run the command for your OS from the repository root.

| OS | Command |
| --- | --- |
| Windows (PowerShell) | `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build-Mod.ps1 -Configuration Debug -Install` |
| Linux (Bash) | `bash scripts/build-mod.sh --configuration Debug --install` |

For the in-game commands and scenarios, see the [manual test guide](TEST.md#manual-tests-in-barotrauma).

Use the Debug package for Barotrauma `1.15.38.1`. In a `rod-floor` scene aboard a submarine, stay in the compartment and verify that NPCs report the rod but leave it on the floor. Step into the next compartment to allow cleanup. Return before pickup to interrupt it, then leave again. Returning after pickup should allow delivery to continue.

To test order priority, issue **Wait** once the responder has the rod in hand or in tongs. Verify they release the rod and follow the order. Leave the dropped rod's compartment so another informed crew member can take over if a suitable destination is available.

To check route exposure, use `geiger character` to create a patient and let a worker hear the alert. Place a charged sprayer nearby. Repeat with a reported source in a room on the way and compare where the worker goes. Record the rooms the worker actually enters, the worker's gear, and which reports they heard. A short crossing can still fit the task's exposure limit. For cleanup, make the current destination unavailable while the worker is carrying the rod and watch for a new delivery destination.
