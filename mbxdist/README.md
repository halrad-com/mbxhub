# MBXDist

Local distribution and update client for the MBXHub family (`halrad.mbxhub.*`).

Status: WIP. This is unreleased code; there is no deployed-client compatibility or migration contract. The embedded core channels currently reference Stable 0.5.5.3 and Preview 0.5.5.4 from the local release artifacts. Their payload paths must be staged and validated before distribution. A real release requires final package artifacts, valid embedded hashes, signing, and explicit publication.

MBXDist runs on Windows x64 and requires the **.NET 10 Desktop Runtime (x64)** on the receiving PC. The Windows app host prompts for the runtime if it is missing.

## Get the internal client

Install the [build prerequisites](#development-and-verification), then run this command from the MBXDist directory in Command Prompt or PowerShell.

```bat
.\build-mbxdist.cmd
```

The file to take to the receiving PC is **`bin\publish\mbxdist.exe`**. The script builds the internal client in Release and checks its version. It leaves your Hub installations, shared builds and public feed alone. The EXE is unsigned. It installs files from your own folder whether they are signed or not. Files from another Hub must be signed.

## Choose a source

Open `mbxdist.exe` for the MusicBee installation you want to update. Choose **Use local files** to stay offline or **Check online** to compare the package and installed files with published builds. For a first trial, use the [playbook's disposable Plugins folder](PLAYBOOK.md#try-a-pull-without-changing-musicbee).

| I want to… | Choose | Where the versions come from |
| --- | --- | --- |
| Copy a build already installed on another machine | **Settings** → **Source** → **Peer (Local network)** | Select a sharing Hub to see the files it offers. |
| Use the output of a build or an existing share | **Settings** → **Source** → **Internal (Folder)** | Check the detected build or choose a local or UNC folder. |
| Follow Stable or Preview | **Check online** | MBXDist checks the current Hub and TrueDat releases and checks separately for a newer installer. |

The internal client supports **Check online** without an embedded catalog. Reviewing sources leaves installed files alone. MBXDist remembers your local source, destination and component choices. A pending installation takes precedence over a saved selection.

**For repeat updates**, open MBXDist. It compares the saved source with every installed component automatically. Identical files are up to date. A higher version or build number is newer. When versions cannot decide, the newer file date does. Installed files keep the date of the build. Every file is compared, installed and verified on its own, so one file never holds back another. Click **Update** once to install everything that is newer. **Up to date** means there is nothing to install. Click **Refresh** to check again while the window is open.

If MusicBee or its Shell is using the files, MBXDist asks before closing them. **Restart now** closes MusicBee and its Shell, finishes the update and opens MusicBee again. **Later** keeps the verified files ready. Click **Finish update** when you want to continue.

### Cast and MBXGo online checks

**Check online** compares Cast and MBXGo separately against the selected channel. Hover over an Online or Installed version to see the full product version and SHA-256 hash. Matching files show **Up to date**. A missing or older file can be installed on its own even when Hub and Shell are current. MBXDist downloads and verifies the shared ZIP once for that update and writes only the selected files.

**Not in channel** means the publisher omitted that file from this release. Older channel lists without component information show **With Hub** until the ZIP is checked during an update. **Hash mismatch** means the installed file carries the published product version but different bytes. Check the file's origin before replacing it. The installer keeps that copy when the date is the only indication that the published file might be newer.

The publisher generates `channels.<channel>.components` from each versioned ZIP. The optional `cast` and `go` entries contain `version`, `productVersion`, `size`, `sha256` and `modifiedUtc`. File names and destination rules remain local. A ZIP with missing, extra or mismatched companion files fails verification against this list.

### Switch between Stable and Preview

The first time you choose **Check online**, pick **Stable** or **Preview**. Future online checks follow the channel you install.

To change channels later, select the MusicBee installation you want to update. If you see **Finish update**, finish that update first.

1. Open **Settings** and find **Online updates**.
2. Click **Check online to switch to Preview…** or **Check online to switch to Stable…**.
3. Review the destination and build. If the build is newer, choose **Update to Preview** or **Update to Stable**. If it’s already installed, choose **Switch to Preview** or **Switch to Stable** to save the channel without downloading the bundle again.

**You can return to Stable when its published build matches or is newer than both your installed Hub and Shell.** When versions match, MBXDist compares build stamps. If Stable is older or MBXDist can’t verify the comparison, you stay on Preview.

If an update is interrupted, the previous channel stays active until **Finish update** succeeds. See the [playbook for an example](PLAYBOOK.md#switch-between-stable-and-preview).

### Read the results

Each row shows the version and date in the source, the version and date installed here, and the result. A Hub source supplies versions without dates. Click **MBXHub**, **TrueDat** or **Other files** to open or close the rows under it.

| Row | What it holds |
| --- | --- |
| MBXHub | Hub, Shell, Cast and MBXGo. It is up to date only when all of the listed parts are. |
| TrueDat | Essentia, FFmpeg, FFprobe and fpcalc. The helpers show dates only. |
| DiffyCat | A single file. |
| Other files | The remaining files in the `publish`, `truedat` and `diffycat` folders. MBXDist lists them and does not install them. Click a file to read it and browse the rest. |

MBXHub and TrueDat open by themselves when a part needs attention. The window sizes itself to its rows and follows the Windows light or dark app theme when it starts.

**Settings** holds the source, destination and component choices. **Back to updates** returns to the results.

### Pull from a Hub

1. On the source machine, deploy a matching signed MBXHub plugin and Shell with the existing deployment process. In MusicBee, open **MBXHub settings → API Access → Access Profile → Remote Control** and enable **Share installed builds with MBXDist**. Sharing defaults off. LAN discovery and remote REST access must also be enabled.
2. On the receiver, select **Peer (Local network)**. MusicBee can be closed. Select **Scan again** to refresh or **Sharing only** to hide Hubs without a build offer.
3. Select a Hub by name, address and port. **Advertised** becomes **Available** after MBXDist reads a valid inventory. Compare **Running** with the versions offered on disk. After an update they can differ. The offered files are the ones you will receive.
4. Follow [Review and replicate](#review-and-replicate). To let this receiver serve another PC later, enable sharing separately on this Hub.

Discovery searches for SSDP advertisements for three seconds and checks up to 32 local IPv4 endpoints. A Hub can show its build and TrueDat information while sharing is off. If the source is offline, restricted or has a duplicate Hub ID, check the address, rescan or use a folder.

#### Read the TrueDat column

Select a Hub for the source, counts and scan time. **Scanned** counts published entries with scan features. The total counts entries in the Hub's published data. Neither number measures the size of the entire MusicBee library.

**Current** means the published generation matches the latest store generation that Hub observed. **Behind** means it has seen a newer one. These labels cannot compare two Hubs or tell you whether every track used the latest analyzer. A list scan is partial. A scan time can be unknown for an adopted store, a catalog without a matching scan record, or a later export. A displayed date alone cannot establish a full-library scan. MBXDist never copies music, analysis results or the TrueDat store.

### Pull from a folder

With no saved folder, MBXDist checks the folder containing `mbxdist.exe`, the working folder and then the immediate parent of each. It uses the first build with both Hub files, including builds in a `publish` subfolder. For example, running `S:\2612\mbxdist\mbxdist.exe` can find `S:\2612\publish` automatically. Check **Copy from** before installing. A saved path takes priority, even when its share is offline.

To switch builds, click **Choose source…**. Select the folder you want to **copy from**, either the build root (for example `\\build-pc\builds\current`) or its `publish` subfolder. MBXDist looks for `mb_MBXHub.dll` and `MBXHub.exe` together. It checks the selected directory first and only looks one level down in `publish` if neither core file or its pending replacement is present. The window shows the resolved source. A local directory works too. You do not need a running Hub, a mapped drive, a release feed or a manifest in the build folder. If one is missing, the other can still be updated.

Folder builds can also offer **TrueDat + 4 helpers** and **DiffyCat**. MBXDist checks `truedat` beside `publish` for TrueDat, Essentia, FFmpeg, FFprobe, fpcalc and DiffyCat. It can also find `diffycat\diffycat.exe` beside `publish`. If both copies exist, MBXDist warns you and prefers the standalone `diffycat` output. Peer sources only offer the Hub plugin, Shell, Cast and Go.

### Review and replicate

1. Check **Install to (Hub + Shell)**. MBXDist remembers your destination. With no saved choice it suggests a single running MusicBee installation. Choose from the list if several are running. **Choose destination…** accepts the MusicBee folder or its existing `Plugins` folder. Use a different config for another installation.
2. Compare **Found on disk** with **Install to**. An existing copy may be in a different folder from the selected destination. Click a duplicate warning to see all matching paths. **Refresh** rescans running installations and files. This scan looks up to three folders deep and also checks custom destinations. Backup copies do not redirect updates.
3. Select any optional components you want to add. Installed components are always included. Click an **Install to** path for **Change folder…** or **Use default**. MBXDist remembers each choice. Changing a path leaves the previous copy in place.

| Component | Default destination |
| --- | --- |
| MBXHub plugin and Shell | `Plugins` together, so the plugin can launch the Shell |
| MBXCast and MBXGo | `Plugins`, with a separate override for each |
| TrueDat and its four helpers | An existing, unambiguous `AppData\TrueDat` under MusicBee or `<library>\truedat` together |
| DiffyCat | `<library>\truedat`, with its own override |

Select **TrueDat + 4 helpers** to see **Install TrueDat to**. Pick a detected copy or click **Choose TrueDat folder…** to browse anywhere. The folder you choose holds `truedat.exe` and all four helpers directly. MBXDist remembers it independently of DiffyCat. On a new setup with the standard layout, a single copy in `<MusicBee>\AppData\TrueDat` is suggested after a complete scan. Multiple copies trigger a warning. Check the destination before proceeding.

**Default library** appears when several libraries are available and a selected tool still uses the library default. MBXDist suggests the only library already containing tools if there is a single match. Without a detected library the fallback is `Library\truedat` under MusicBee. Choosing a folder leaves MusicBee's active library and Hub settings alone.

For the first installation, click **Install…** at the bottom of the window, check the source and destination paths and choose **Yes**. The button and status stay visible while you scroll. Source, folder and component changes require review. Keep the source separate from every destination. MBXDist checks file sizes and hashes and the product identity of Hub, Shell, Cast, MBXGo and TrueDat. What it asks of a signature depends on the source. From another Hub, those five must carry the expected signer. From a folder of your own they may be unsigned, and a signature that is present must be the expected one. DiffyCat and the four TrueDat helpers can be unsigned from either. MBXDist takes folder files as they are, so use a source that only trusted people can write to. The review names the signature of each folder file: **Signed by HALRAD**, **Not signed**, **Signed by another publisher** or **Signature not valid**. Pointing at a file's build in the window shows the same. An unsigned file is refused only when `strict` is set in the [receiver’s manifest](#configure-the-receivers-manifest), and only if it is one of the five. A file from another Hub is read after it arrives, so that review states the rule and does not name each signature.

Choose **Verify installed files**. If an application holds a file open, close it and choose **Finish update**. Verified staging in `<config>.work` can finish offline. CLI `repair` can restore the recorded build from the cache or a source still offering those exact bytes. Run with administrator rights, `repair` does not finish a pending update that comes from a folder: review it in the window and click **Finish update**, or run `repair` without administrator rights.

If **Finish update** cannot finish, for example because the installed files changed after the update was saved, the saved update is kept and the window says so. Click **Refresh** to compare the files that are there now, then **Update** to replace the saved update with that comparison. Copies the saved update staged are retired. A pending file it did not stage is left where it is.

A file that an earlier update installed stays recorded when a later update leaves it out, and **Verify installed files** and `verify` still check it. `repair` restores only the files of the recorded update; a file from an earlier one is restored by updating from a build that includes it. A file that has been removed from its folder is dropped from the record at the next update.

### Configure the receiver’s manifest

Most installations need no extra files. Use the window for one-off folder choices. To reuse a different build layout, copy [mbxhub.manifest.json](src/MBXDist.Core/Embedded/mbxhub.manifest.json) to `<config>.manifest.json` on the receiver. The default location is `%LOCALAPPDATA%\MBXDist\mbxdist-state.json.manifest.json`. For `--config C:\Trial\state.json`, use `C:\Trial\state.json.manifest.json`. Click **Refresh** to review the result.

Without this file, the window reads the source folder and also lists its remaining files under **Other files**. MBXDist does not install those. With this file, its `displayName` and `partOf` values define the rows and their grouping.

| Field | What you can change |
| --- | --- |
| `sourceFolder` | The child folder containing the Hub build, normally `publish`. Selecting that child directly also works. |
| `strict` | Set to `true` to refuse Hub, Shell, Cast, MBXGo and TrueDat from a folder unless HALRAD signed them. DiffyCat and the four TrueDat helpers do not carry that signature. They are still accepted, and the review shows what their signature is. Off by default. |
| `resources[].url` | Relative file location under the resolved Hub folder for Cast and Go, or under the build root for tools. The two Hub files stay together. |
| `resources[].fallbackUrl` | Optional second location for DiffyCat, relative to the build root. |
| `resources[].target.path` | Default relative path below the selected Plugins folder or MusicBee library. Keep the filename and place all members of each group together. Explicit folder choices in the window take priority. |
| `resources[].displayName` | The name of the component's row. Without it, the row keeps its built-in name and place. |
| `resources[].partOf` | The row that holds this one: the manifest's `id` or the role of a top-level component. Leave it out for a top-level row. |

Keep the complete list of roles and the original filenames, groups, root names and verification settings. Relative paths cannot leave their root. A local override cannot authorize another executable, relax signature checks or add peer roles. See [the trial example](PLAYBOOK.md#try-a-different-receiver-layout).

**Check online** reads the live channel list and checks the selected Hub bundle. Internal and Peer take the available versions, sizes and hashes from the chosen source and fill in the receiver’s manifest. The receiver records the reviewed layout for verification, pending files and offline repair. Editing the override only affects a fresh review.

### Published channels and automation

Use `gui --config <test-state-file> --feed <http-or-https-url> --no-self-update` to open a window with isolated state and a test feed for the embedded catalog. `--feed` does not redirect the live Hub channel list. With a saved local source, `status`, `verify` and `repair` work without a public catalog. An unqualified `check` or `update` refuses to switch that installation to a public channel.

For a live channel change, follow [Switch between Stable and Preview](#switch-between-stable-and-preview). For command-line automation, use a [client with the embedded catalog](PLAYBOOK.md#2-prepare-the-carrier) and the same config. For example, `update halrad.mbxhub.core --channel stable --switch-channel` requests the catalog’s Stable build. At the same version, each installed Hub and Shell file must match its catalog hash.

| Command | Behavior |
|---|---|
| `list` | Show the embedded recommendations. |
| `init <root> <absolute-path>` | Map an install root; `init` alone shows mappings. |
| `check` | Inspect installed packages against the recommendations and report pending or damaged installations. Catalog members not installed are informational. |
| `update [id...]` | Install explicitly selected packages and their dependencies. Without IDs, update only installed packages or interrupted installations. |
| `verify [id...]` | Check installed files using trusted embedded hashes, sizes and signature policy. Without IDs, inspect recorded packages and any package whose install or update did not finish. An unfinished package fails the check. |
| `repair [id...]` | Restore damaged files when this client carries trusted metadata for the installed version. Otherwise report the unavailable metadata. |
| `status` | Show recorded packages, interrupted operations and target mappings. |
| `version` / `help` | Show client version or usage. |
| `validate-feed --feed-root <absolute-path>` | Validate embedded metadata and the local feed's actual bytes before release staging. |

Options: `--channel stable|preview`, `--switch-channel` (update with an explicit channel only), `--destination <absolute-folder>` (update only), `--config <state-file>`, `--feed <http-or-https-url>`, `--json`, `--yes`, `--no-self-update`. Options may precede the verb. Unknown verbs, flags and package IDs are errors.

`--dry-run` works with `check`, `update`, and `repair`. It does not self-update, download, apply files, create state, take a file lock, or write diagnostics. It can read installed files to plan the work. `--json` produces machine-readable output; self-update progress goes to stderr and the caller receives the replacement process's exit code.

For an initial installation, choose a package deliberately:

```powershell
.\mbxdist.exe list
.\mbxdist.exe init musicbee-plugins 'C:\Path\To\MusicBee\Plugins'
.\mbxdist.exe update halrad.mbxhub.core --dry-run
.\mbxdist.exe update halrad.mbxhub.core
.\mbxdist.exe verify
```

Use `validate-feed` to verify both channels against the staged payloads. Hashes and sizes were derived from local release ZIP contents; no remote payload publication is implied.

## Trust and recovery

Package files are checked for size and SHA-256 before installation. Resources marked `authenticode: true` also require valid Authenticode plus a pinned **SHA-256 certificate hash**. Unsigned third-party files use `authenticode: false`; their authenticity comes from the hash embedded in the signed client. The pin itself is never supplied by a runtime flag or editable state file.

An apply operation prepares and verifies all resources of a package before changing its targets. Dependencies precede their dependents; a failed or pending dependency blocks the dependent. Targets may not overlap. Replacement files are staged beside their destination so the final replacement stays on one volume.

In public channel installs, locked targets produce `<target>.pending`. Close the application holding the file and repeat `update`. Pending bytes are verified again and can finish offline. A partial installation records intent before any target changes; retries reconcile already-correct targets and pending files against embedded metadata. A package is recorded as installed only after all resources apply. This is recoverable application, not an all-or-nothing transaction across packages.

State defaults to `%LOCALAPPDATA%\MBXDist\mbxdist-state.json`. Each config has its own `.lock`, `.bak`, and `.work` paths. The window saves local choices in `<config>.work\selection.json` separately from installed files and recovery records. Concurrent operations using the same config are refused. Saves use atomic replacement; an unreadable primary can be recovered from its backup. Bounded structured diagnostics stay under `<config>.work\operations.jsonl`. Remote telemetry is not enabled.

A published client checks for a newer signed client before public `check` or `update` operations and when applying a public channel in the window. The downloaded client must carry the expected signature, name itself as MBXDist, and state the version it was published as, or it is discarded. An unreachable feed leaves it using its current embedded recommendation. Use `--no-self-update` when deliberately working offline. Ordinary development builds do not replace themselves.

An installed version newer than the catalog recommendation is `ahead`. Neither `--switch-channel` nor `--yes` permits a downgrade. Finish any pending update before [switching channels](#switch-between-stable-and-preview).

Verification and repair use trusted metadata for the installed version independently of the selected recommendation. Missing metadata is a verification failure. A config cannot silently move an existing installation to another folder: use a separate config for a second installation.

Operations also lock destination paths across configurations for the same Windows user and recheck file health after acquiring those locks. The lock directory is `%LOCALAPPDATA%\MBXDist\target-locks`. Cross-user concurrency is not covered by this coordination.

## Exit codes

`0`: success/no actionable installed-package changes. `10`: installed packages need updating, repair, or pending completion. `20`: resource staged pending. `30`: verification failure or trusted metadata unavailable. `1`: argument, dependency, I/O, or other failure. If a pending dependency blocks a requested parent, the invocation reports the blocked dependency as an error rather than claiming that the parent was installed.

## Development and verification

Install the .NET 10 SDK and x64 .NET 10 Desktop Runtime on Windows. The command file uses Windows PowerShell 5.1 to run `build.ps1`. The separate release packaging tools use PowerShell 7. For Visual Studio, the solution's `.vsconfig` declares the **.NET desktop development** workload. Core uses the sibling `fireants/src/SsdpCore/SsdpCore.csproj` when present. Override `SsdpCoreProject` for another source location. Without that checkout, provide the first-party `Halrad.SsdpCore` 0.5.0.2 package in a configured feed.

Run `.\build-mbxdist.cmd -Test` to test the Release solution before publishing the internal client. A test failure stops publication. To restore from a local directory, add `-OfflineRestoreSource <absolute-package-source>`. The script checks the EXE's `version --json` response against `AppInfo.Version` before replacing `bin\publish\mbxdist.exe`. It does not sign or deploy anything.

The solution tests cover the engine, window presentation, command parsing, executable invocation, handoff, and update, verification and repair. Set `MBXDIST_SIGNED_FIXTURE` and `MBXDIST_SIGNED_THUMBPRINT` (SHA-256) to exercise real signature acceptance. Otherwise that test is skipped. Run `.\tools\tests\packaging.tests.ps1` separately for the packaging scripts.

See [PLAYBOOK.md](PLAYBOOK.md) for a disposable trial, recovery checks, channel validation, signing and release staging. See [BACKLOG.md](BACKLOG.md) for unscheduled work.
