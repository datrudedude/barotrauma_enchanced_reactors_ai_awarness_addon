# Maintainer guide

**For repository maintainers only.** Local development and pull requests do not require this setup. Contributors can use the [README](../README.md) and [test guide](TEST.md).

## GitHub setup

1. Create a GitHub Actions environment named `workshop`. Allow deployments only from the `main` branch and leave deployment tags disallowed.
2. Set `STEAM_USERNAME` and `STEAM_CONFIG_VDF` as environment secrets. Use the Workshop owner's Steam account with access to Barotrauma. After signing in to SteamCMD and completing Steam Guard, set `STEAM_CONFIG_VDF` to the Base64-encoded contents of SteamCMD's `config/config.vdf`. Move any repository-wide copies of these secrets into the environment.
3. Set the environment variable `STEAM_WORKSHOP_ID` to the existing addon's Workshop ID, `3850605209`.
4. Once a pull request has run both checks, protect `main` by requiring pull requests and the `lint-workflow` and `server-checks` status checks.

Pushes to `feature/*` and `fix/*` in this repository trigger workflow linting and a server DLL build with C# analyzers. These branch builds and the pull request checks use anonymous Steam downloads and have no deployment environment.

## Build and verify a release

[Workshop CI](../.github/workflows/workshop.yml) runs the full Windows build after pushes to `main` and on manual runs from `main`. SteamCMD signs in to download Barotrauma and Enhanced Reactors. The workflow checks the game version against the manifest and uses [Prepare-Workshop.ps1](../Prepare-Workshop.ps1) to build both DLLs, run the server scenarios, check the DLL versions against the mod manifest, and stage the package. A successful run uploads the package as the `EnhancedReactorAIMod` artifact.

To verify the environment or inspect a release candidate, open **Actions → Workshop CI → Run workflow**, select `main`, and leave `publish` disabled. This is the default. Check that the full run succeeds and that the artifact contains both DLLs and the mod manifest.

## Update Steam Workshop

Start **Workshop CI** manually from `main` with `publish` enabled. This runs the same checks and builds the package before updating the existing item. The workflow verifies that the package's Workshop ID matches the configured ID and that the tested commit is still the remote tip of `main`. If `main` has advanced, start a new run from `main` after reviewing its changes.

Check the workflow's SteamCMD result and confirm the update on the [addon's Workshop page](https://steamcommunity.com/sharedfiles/filedetails/?id=3850605209).
