# Maintainer guide

**For repository maintainers only.** Local development and pull requests do not require this setup. Contributors can use the [README](../README.md) and [test guide](TEST.md).

## GitHub setup

1. Create a GitHub Actions environment named `workshop`. Allow deployments only from the `main` branch and leave deployment tags disallowed.
2. Set `STEAM_USERNAME` and `STEAM_CONFIG_VDF` as environment secrets. Use a Steam account with access to Barotrauma and permission to update the Workshop item. After signing in to SteamCMD and completing Steam Guard, set `STEAM_CONFIG_VDF` to the Base64-encoded contents of SteamCMD's `config/config.vdf`. Move any repository-wide copies of these secrets into the environment.
3. Set the environment variable `STEAM_WORKSHOP_ID` to the existing addon's Workshop ID, `3850605209`.
4. Create a `workshop-version-only` environment restricted to `main`. Add the maintainer under **Required reviewers**, leave **Prevent self-review** disabled, and keep Steam secrets in `workshop`.
5. Once a pull request has run both checks, protect `main` by requiring pull requests and the `lint-workflow` and `server-checks` status checks.

Pushes to `feature/*` and `fix/*` in this repository trigger workflow linting and server DLL builds with C# analyzers on Windows and Linux. Pull requests to `main` also run all server scenarios on both platforms, and GitHub runs those checks again after a merge updates `main`. The required `server-checks` status aggregates both platforms. The `Protect main` ruleset requires a pull request. These jobs use anonymous Steam downloads and have no deployment environment.

GitHub Actions caches Barotrauma Dedicated Server by its public Steam build ID and Enhanced Reactors by its Workshop content revision. Successful post-merge runs on `main` populate the caches, and branch, pull request, and release runs can restore the dependencies they use. A missing cache or unavailable revision lookup falls back to an anonymous download. The paid game and the SteamCMD directory, including its session configuration, stay outside the cache paths.

## Build and verify a release

[Workshop CI](../.github/workflows/workshop.yml) runs the native server scenarios on both platforms before preparing a release from `main`. The release build runs on Windows. It restores Enhanced Reactors from cache or downloads it anonymously, then signs in to SteamCMD to download the paid game for Windows and Linux into separate directories. The workflow checks the game versions against the manifest and uses [Prepare-Workshop.ps1](../scripts/Prepare-Workshop.ps1) to build all four DLLs, run the full-game Windows server scenarios, check the DLL versions against the mod manifest, and stage one package. A local run of this script also needs both native game directories (`-GameDir` and `-LinuxGameDir`).

Before uploading the `EnhancedReactorAIMod` artifact or giving it to SteamCMD, [WorkshopRelease.ps1](../scripts/WorkshopRelease.ps1) requires exactly the addon manifest, plugin metadata, the radiation order and its icon, two translation files, and one client and server DLL under each of `Windows/` and `Linux/`. It also checks that the plugin metadata registers all four DLLs. Use the staged artifact for manual client smoke tests on either OS before publishing changes to client behavior.

To verify the environment or inspect a release candidate, open **Actions → Workshop CI → Run workflow**, select `main`, and leave both `publish` and `attach_release_asset` disabled. Supply `release_tag` to also check a published GitHub Release and compare its package with Workshop. Leave the tag blank for a regular full build and scenario run. Both modes skip the approval and publication jobs.

## Attach the GitHub Release download

Create a published stable GitHub Release tagged at the `main` commit being built, with its numeric version matching the mod manifest. Run **Workshop CI** from `main` with the exact `release_tag` and enable `attach_release_asset`. Leave `publish` disabled for a GitHub-only upload, including when that version is already live on Steam.

The workflow attaches `EnhancedReactorAIMod-<version>-Windows-Linux.zip` under **Assets**. It contains one ready-to-install mod folder with all four DLLs. A rerun leaves a byte-identical asset in place, and reports a conflict instead of replacing a different file with the same name. If a failed upload leaves an empty, incomplete asset, remove that incomplete asset before retrying. GitHub's automatic source archives remain available separately.

[Attach-GitHubRelease.ps1](../scripts/Attach-GitHubRelease.ps1) verifies the staged package digest and release tag, then creates the ZIP with a stable file order and timestamps. The attachment job has repository contents write access but does not receive Steam credentials.

## Update Steam Workshop

1. Merge the mod with a three-part version, for example `0.4.0`. Create a published stable GitHub Release whose tag points to that exact commit. Use the version by itself or a tag such as `v0.4.0` or `release-0.4.0`.
2. Start **Workshop CI** manually from `main` with `publish` enabled and set `release_tag` to the exact GitHub tag. The tag's numeric version must match the manifest and all four DLLs and be newer than the live Workshop version. The workflow attaches the built ZIP to GitHub before uploading the same package to Steam.
3. If the warning says only the version changed, open **Review deployments → Approve and deploy** for `workshop-version-only` to continue with the already built artifact. The comparison uses a fingerprint of the addon's sources and build inputs excluding the version. The staged manifest stores one fingerprint in an XML comment. A package with no known fingerprint still goes through the version and byte checks.

The workflow converts the GitHub release body to plain text for the Workshop change note. It keeps heading text, paragraphs, nested lists and code, removes Markdown styling, and writes links as `label (URL)`. If no text remains, it uses `Version <number>`. The GitHub release keeps its original Markdown.

Before calling SteamCMD, the workflow checks the downloaded artifact against its recorded digest and rechecks the release tag, `main` tip, and live Workshop revision. After submission it checks the live version and file hashes. If Steam confirmation times out, check the [addon's Workshop page](https://steamcommunity.com/sharedfiles/filedetails/?id=3850605209) before retrying. A run whose release version is already live will be rejected, including after an earlier run lost confirmation.

## Diagnostic files

Build distribution packages from the repository. A running single-player installation can contain reports under `Logs`. Exclude temporary recordings, reports and local settings from release and Workshop staging. Release includes the recorder at Basic level and excludes the visual overlay.
