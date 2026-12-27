# MBXDist Release Playbook

This is an unreleased tool. Start signing and publication manually.

## Publish Hub and TrueDat updates

**Already promoted Hub and signed TrueDat?** Stay in `mbxhub\mbxdist`. Connect the HALRAD LLC token. Run the command for each product that changed. Both read the project outputs directly. You can reuse the current MBXDist installer.

| Product | Command | What it publishes |
| --- | --- | --- |
| Hub, Shell, Cast and Go | `..\..\MBX\restfulbee\deploy\deploywww.cmd` | The promoted Hub bundle, [channels.json](https://mbxhub.com/downloads/channels.json) and **all pending site changes** for mbxhub.com, mbxcast.com and halrad.com/mbxhub. |
| TrueDat and helpers | [`.\deploy-truedat.cmd`](deploy-truedat.cmd) | Changed ZIPs from the sibling `truedat\dist\truedat` build, then the signed [manifest.json](https://halrad.com/truedat/dist/manifest.json). Unchanged helpers stay on the server. |

Use `-Status` on either command to preview changes. Both use the mapped web drive `Z:\`.

- **Hub** — Review pending site changes and deletions first. The site script can upload the channel list before the ZIP. Check that all three printed exit codes are zero, then verify the promoted `bundle.url` in the live channel list.
- **TrueDat** — Approve signing if the file list changed. The destination defaults to `Z:\halrad.com\truedat\dist`.

In MBXDist, click **Check online** and confirm both versions in the **Online** column. The [all-in-one download](#replace-the-all-in-one-download) and [installer update](#deploy-mbxdist-to-mbxhubcom) are separate.

## Installer version and build order

Change [AppInfo.Version](src/MBXDist.App/AppInfo.cs#L7) only for a new installer, for example from `0.2.0` to `0.2.1`. The build stamps this version into `mbxdist.exe`. The installer deploy script uses it for the download folder and `latest.txt`.

### Build and sign the all-in-one EXE

Build the components in any order. Keep the HALRAD LLC token connected, approve signing when prompted and stop on any failure. Package last.

| Working folder | Steps |
| --- | --- |
| `MBX\restfulbee` | Run `_build-all.cmd`, `_casign.cmd` and `_create-bundle.cmd` in order. |
| `truedat` | Run `build-truedat.cmd`, then `dist\sign.cmd`. Run `dist\sign-essentia.cmd` only for a new extractor build. |
| `mbxhub\mbxdist` | Reuse the signed installer, or run `build-mbxdist.cmd` and `sign.cmd` to sign the **inner** `bin\publish\mbxdist.exe`. |

1. Run [publish.cmd](publish.cmd) in `mbxhub\mbxdist`. It stages the signed installer, [README.txt](README.txt), [package.cmd](packaging/package.cmd), [MBXDIST.lst](packaging/MBXDIST.lst) and [MBXDIST.sfx.txt](packaging/MBXDIST.sfx.txt) in `S:\YYMM`. Set `MBXDIST_STAGE_ROOT` to change the parent folder. Run it again when the month changes or you edit the README or packaging templates.
2. Refresh the three folders beside the installer from `MBX\restfulbee\publish`, `truedat\dist\truedat` and `truedat\dist\diffycat`. WinRAR includes everything in those folders.
3. Run **`package.cmd` once in the monthly folder**. It builds the **outer** EXE locally, signs it with SHA-256, gets a Sectigo timestamp and verifies the signature. It checks the staged copy's SHA-256 before giving it the final name. It then builds a ZIP with the same base name. Both archives include `README.txt` beside `mbxdist.exe` and the three folders. Look for `Created` twice and save both printed hashes.

The filename uses the local packaging month and the product version of `publish\mb_MBXHub.dll` before `+`.

| Packaging date | Staged Hub release | Example output |
| --- | --- | --- |
| December 2026 | `0.5.5.5-EV5.1` | `S:\2612\MBXDIST_2612_0.5.5.5-EV5.1.exe` |
| January 2027 | `0.5.5.5-EV6` | `S:\2701\MBXDIST_2701_0.5.5.5-EV6.exe` |

**If packaging stops**, check WinRAR, the Visual Studio 2022 Enterprise signing tools and the token. The script waits up to 15 seconds for file locks. Close the program holding the file before retrying. When only the EXE or only the ZIP exists, `package.cmd` keeps it and builds the other. Move or rename both to build both again.

For an independent check, run these commands from the staging folder in a Developer Command Prompt. Expect HALRAD LLC, a timestamp, zero errors and zero warnings. Compare the hash with the one printed by `package.cmd`.

```cmd
signtool.exe verify /pa /v /tw "MBXDIST_2612_0.5.5.5-EV5.1.exe"
certutil -hashfile "MBXDIST_2612_0.5.5.5-EV5.1.exe" SHA256
```

The [AppInfo.cs](src/MBXDist.App/AppInfo.cs) trust pin uses the HALRAD LLC certificate's **SHA-256** hash. Some tools display a SHA-1 thumbprint instead.

```text
C934BA3E5CF720F591E93591A04FE727A303D64EF2F60E1D21A24114744C266E
```

### Replace the all-in-one download

Upload the signed EXE and the ZIP to `Z:\mbxhub.com\downloads\preview\`. When the name changes, run `.\_promote-build.cmd -AllInOne MBXDIST_2612_0.5.5.5-EV5.1.exe -Apply` in `MBX\restfulbee` with the actual filename. [Deploy the site](#publish-hub-and-truedat-updates) to publish the updated `downloads\.htaccess`, then check the [all-in-one link](https://mbxhub.com/downloads/all-in-one).

### Fix forward in Preview

Leave the published Stable build unchanged. Suppose someone reports a problem on Stable `0.5.5.4-EV9.2`. Repeat their steps on the current Preview, for example `0.5.5.5-EV5`. **Does it work in Preview?**

- **Yes.** Tell them which Preview build works and [how to switch channels](#switch-between-stable-and-preview). No new build is needed for this issue.
- **No.** Describe the steps, what you expected and what happened. Fix the problem in the next Preview build, for example `0.5.5.5-EV6`. Repeat the same steps to verify the fix, then share the working version.

A newer build becomes Stable only when you decide it has proven stable.

## Build the internal client

Install the [build prerequisites](README.md#development-and-verification). From the directory containing `MBXDist.sln`, use Command Prompt or PowerShell. The command file calls `build.ps1` with Windows PowerShell 5.1 and returns its exit code.

| Goal | Command |
| --- | --- |
| Build the internal Windows x64 EXE | `.\build-mbxdist.cmd` |
| Run the Release solution tests first | `.\build-mbxdist.cmd -Test` |
| Test and build from an offline package source | `.\build-mbxdist.cmd -Test -OfflineRestoreSource "C:\Packages"` |

The build produces an unsigned, single-file Windows x64 client at `bin\publish\mbxdist.exe`. It requires the x64 .NET 10 Desktop Runtime. The window can use local folders, a peer, or **Check online**. The optional [embedded catalog](#1-prepare-a-package) has its own preparation steps.

## Deploy MBXDist to mbxhub.com

For a new installer release, [set the installer version](#installer-version-and-build-order) before building. Run the commands from `mbxhub\mbxdist` and stop if any step fails. **If you already built and signed the installer for the all-in-one package, start at `deploy-mbxdist.cmd -Status`** to publish those same signed bytes.

```cmd
.\build-mbxdist.cmd
.\sign.cmd
.\deploy-mbxdist.cmd -Status
.\deploy-mbxdist.cmd
```

The optional `-Status` step checks the signed build and previews changes without writing files. The default destination is `Z:\mbxhub.com\downloads\mbxdist`. To change the drive mapping, set `MBXDIST_DEPLOY_TO` to the full destination folder before running either deploy command.

For version `0.2.0`, [deploy-mbxdist.cmd](deploy-mbxdist.cmd) publishes these files in order.

1. [0.2.0/mbxdist.exe](https://mbxhub.com/downloads/mbxdist/0.2.0/mbxdist.exe) contains the signed installer. The script checks its identity, file version and signing certificate, then verifies the uploaded file's SHA-256 before giving it the final name.
2. [latest.txt](https://mbxhub.com/downloads/mbxdist/latest.txt) contains only `0.2.0`. Both Stable and Preview use this marker. Confirm that both links work without a login after deploying.

**Retry an interrupted deployment** by running `deploy-mbxdist.cmd` again with the same signed file. It skips a matching EXE and can finish the marker update. It refuses to replace different bytes at the same version or move the marker back to an older version. If you rebuild or sign again after publishing, use a higher installer version.

**First rollout.** Include the signed `mbxdist.exe` in the [all-in-one EXE](#build-and-sign-the-all-in-one-exe). Copies built with the old GitHub address still look there. Users of those copies need the new installer once. After that, **Check online** offers a newer installer when available and can continue with the current version.

## Update an installation

1. Put the new build in the source folder, with `truedat` and `diffycat` beside `publish`.
2. Open MBXDist on the receiving PC. It remembers the source and destination and compares every installed component. If the window is already open, click **Refresh**.
3. Check the dates and results. Open **MBXHub** or **TrueDat** to see each file.
4. Click **Update**. If MusicBee is using the files, choose **Restart now**, or choose **Later** and click **Finish update** when you are ready.
5. Expect **Everything is up to date**.

| Result | What to do |
| --- | --- |
| Update available | Click **Update**. |
| Installed version is newer | Check that the source holds the build you want. MBXDist keeps the newer file and updates the others. |
| Cannot confirm a newer build | The files differ, but neither the versions nor the dates show which is newer. Check both builds. |
| A file is not signed, or its signature is not valid | The review shows what each folder file's signature is. Files from your own folder need no signature unless the receiver's manifest sets `strict`, which requires HALRAD's signature on Hub, Shell, Cast, MBXGo and TrueDat. DiffyCat and the four TrueDat helpers are accepted unsigned either way. A signature that is present on Hub, Shell, Cast, MBXGo or TrueDat must be valid. Files from another Hub must be signed by HALRAD. |
| Not in this build | The source has no copy. The installed file stays in place. |

## Switch between Stable and Preview

**You can return to Stable when its published build matches or is newer than both the Hub and Shell installed on this PC.** MBXDist checks the version and, when the version numbers match, the build stamp. The date on the all-in-one package has no effect.

1. Open MBXDist for the MusicBee installation you want to update. If **Finish update** appears, finish that update first.
2. Open **Settings** and find **Online updates**. If no channel is saved yet, use **Check online** to choose your first channel.
3. From Stable, click **Check online to switch to Preview…**. From Preview, click **Check online to switch to Stable…**.
4. Review the builds and destination. To move to Preview, choose **Update to Preview** for a newer build or **Switch to Preview** if the same build is already installed. To return to Stable, use the table below.

| What Stable offers when you are on Preview | What to do |
| --- | --- |
| An older build, or a build MBXDist cannot verify | Stay on Preview and check again later. MBXDist blocks the switch. |
| The exact build already installed | Choose **Switch to Stable**. MBXDist saves the channel without downloading the bundle. |
| A newer build | Choose **Update to Stable**. MBXDist updates Hub and Shell and checks Cast and Go in the bundle. |

Neither direction allows a downgrade. To cancel, choose **Stay on Stable** or **Stay on Preview**. If installation is interrupted, the previous channel stays active until **Finish update** succeeds. Future online checks follow the saved channel. Returning to Stable is always your choice.

For example, if you installed Preview `0.5.5.5-EV5` for a fix, Stable `0.5.5.4-EV9.2` is still too old. Once that exact EV5 build becomes Stable, you can switch back without reinstalling anything. If you have since installed EV6, Stable must catch up to that build instead.

## Try a pull without changing MusicBee

Start with a fresh config and an empty destination. The following PowerShell commands create a separate folder for each trial. Keep the session open for the verification steps.

```powershell
$client = (Resolve-Path -LiteralPath '.\bin\publish\mbxdist.exe').Path
$trial = Join-Path $env:TEMP ("mbxdist-" + [guid]::NewGuid().ToString('N'))
$plugins = Join-Path $trial 'Plugins'
$config = Join-Path $trial 'state.json'
[void][System.IO.Directory]::CreateDirectory($plugins)
$plugins
& $client gui --config $config --no-self-update
```

Use **Choose destination…** to select the printed Plugins folder or the trial folder containing it. Check **Install to (Hub + Shell)** before proceeding, especially if MBXDist suggested a running MusicBee installation. Every **Install to** path in this trial must be under the temporary folder. Keep the source and destination separate. A config belongs to one installation. To repeat with a different destination, create a new trial. To test switching sources or resuming a transfer, reuse the same config and destination.

### A. Pull loose files from a build folder

1. In **Internal (Folder)**, check **Copy from**. With a fresh config, try launching from the build root, `publish` or a sibling folder. MBXDist checks the EXE folder, the working folder and their immediate parents. If needed, click **Choose source…** to switch builds. Try the build root first, for example `\\build-pc\builds\current`. If it has no core files or pending core replacements, MBXDist looks in `publish`. Check the **Copy from** path. You can also choose the directory containing the signed pair directly.
2. Check that `mb_MBXHub.dll` and `MBXHub.exe` have matching versions. Select Cast or Go as desired. For a build with a sibling `truedat` folder, select **TrueDat + 4 helpers** and **DiffyCat**. When both DiffyCat copies are present, check the warning and confirm the standalone build is selected. Unavailable tools can be left unchecked. DiffyCat requires its own .NET 8 x64 runtime.
3. Check **Found on disk** against **Install to**. If the trial has several libraries, verify that the only library with tools is suggested. If ambiguous, choose **Default library** or set a component folder. With **TrueDat + 4 helpers** checked, try **Choose TrueDat folder…** and select a folder inside the trial. Check all five destinations and confirm DiffyCat kept its own path. **Use default** restores the shared Plugins or library location. Close the window and reopen it with the same config to check that it remembers the choices.
4. Scroll the list and confirm the bottom action remains visible. Click **Install…**. Confirm the Hub plugin and Shell share a destination and all four helpers follow TrueDat. Verify the result below. Reopen the same config and expect **Up to date**. If a second copy of a binary exists in a backup folder, click **Refresh**, open the duplicate warning and verify that the intended destination did not change.
5. Offer a newer signed build from the same source. On reopening, expect **Update**. One click should apply the reviewed upgrade without another confirmation. Replacing a local file, adding an optional component, changing sources or offering an older build must require review or block the change.

**If the core pair is rejected**, compare both files' full `ProductVersion` strings. Matching numeric versions alone are insufficient. The Preview 0.5.5.4 EV4 package, for example, passes validation against its channel hashes but has a `-dirty` suffix on the Shell's source stamp only. Use that package through its channel. A sharing Hub must offer a signed pair with identical full stamps. A folder does not need a matching pair, because each file is checked on its own.

### Check an existing TrueDat installation outside the library

Use a fresh trial and config. In the trial folder, put a copy of `truedat.exe` under `AppData\TrueDat` and leave the library empty. Select the trial Plugins folder and **TrueDat + 4 helpers**. With a complete scan and the standard layout, **Install TrueDat to** should show the existing `AppData\TrueDat` folder. Check that all four helper rows agree. Choose another folder, reopen the same config and confirm the change sticks. With a second copy in the trial, check that the duplicate warning lists both paths and that your choice stays put.

### Try a different receiver layout

Use the disposable trial from above. Close the window and run this from the MBXDist directory. This example puts Go in a subfolder and leaves the Hub pair together.

```powershell
$layout = Get-Content -Raw -LiteralPath '.\src\MBXDist.Core\Embedded\mbxhub.manifest.json' | ConvertFrom-Json
$go = $layout.resources | Where-Object role -eq 'go'
$go.target.path = 'Utilities/mbxgo.exe'
$layout | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath "$config.manifest.json" -Encoding utf8
& $client gui --config $config --no-self-update
```

Select the trial Plugins folder and **MBXGo**. Check that **Install to** shows `Plugins\Utilities` for Go. If you previously selected a custom Go folder, choose **Use default** on that row. Review and install. Use **Verify installed files**. Rename the trial override and click **Refresh**. The next review should propose the built-in Go destination, while verification still checks the recorded location. The previous copy stays in place.

The manifest also describes the window. Change `displayName` to rename a row and `partOf` to move it under another one. For example, remove `partOf` from the `go` entry to give MBXGo its own top-level row. **Other files** only appears without a receiver's manifest.

For a build with a different source layout, set `sourceFolder` to its actual child directory. To move the default TrueDat location under the library, change the directory part of `target.path` for TrueDat and all four helpers together. Leave `size`, `sha256` and `version` out of the template. MBXDist fills those fields from the selected build and verifies the files independently.

### B. Pull from a Hub

1. Deploy a signed matching pair to the source with your usual scripts. Start the Hub with LAN discovery and remote REST access enabled. Leave sharing off for the first scan.
2. On the receiver, choose **Peer (Local network)** and clear **Sharing only**. The receiver can scan while MusicBee is closed. Check the running version, address, port and permitted TrueDat summary. A Hub without an offer can still display scan information.
3. On the source, open **MBXHub settings → API Access → Access Profile → Remote Control** in MusicBee and select **Share installed builds with MBXDist**. On the receiver, select **Scan again**, then select the source. Expect **Advertised** to become **Available** after inventory validation. Review duplicate IDs by address and port. If access is required, use an authorized folder source.
4. Compare the running build with the versions offered on disk. Choose the optional components and click **Install…** and confirm the initial install. Verify the result. Disable sharing on the source and rescan. It should stop offering files and refuse further downloads.
5. For a three-machine trial, use a second disposable MusicBee installation as the receiver. Run its newly installed Hub and enable sharing there before selecting it as the source on the third machine. Replication does not enable sharing automatically.

For TrueDat, compare the displayed counts to the Hub's published catalog or store entries. **Current** and **Behind** compare generations on that Hub. An adopted store may have counts without a scan time. A partial list scan, a folder scan or a later export can change what the last recorded time means. See [Read the TrueDat column](README.md#read-the-truedat-column). No analysis files are transferred.

### Verify the result and test recovery

Choose **Verify installed files**, close the window, and run the following commands in the same PowerShell session. Piping the Windows executable's output makes PowerShell wait for the exit code.

```powershell
& $client status --config $config --json | Out-String
& $client verify --config $config --json | Out-String
if ($LASTEXITCODE -ne 0) { throw "Verification failed ($LASTEXITCODE)" }
Get-ChildItem -LiteralPath $plugins -File | Get-FileHash -Algorithm SHA256
```

Expect every selected component to report `verified`. Compare the hashes with the source. Confirm that unrelated files and unselected components stayed unchanged.

| Trial | Expected result |
| --- | --- |
| Offer another build with the same numeric version and a different EV label | Review the full build stamps and replacement before approving. |
| Change the source during transfer | The client must refuse changed bytes. Review the new inventory before retrying. |
| Hold a destination file open during an update | After the client reports pending, disconnect the source, release the file and choose **Finish update**. Verify again offline. |
| Remove an optional file from the next offer | The existing copy stays in place. Review the saved preference when the component returns. |
| Reopen with the same config | Check the saved source, destination and selection. Unqualified CLI `check` and `update` must refuse a silent move to a channel. |
| Return to Stable from Preview | Follow [Switch between Stable and Preview](#switch-between-stable-and-preview). Verify that an older Stable build is blocked, an identical build only changes the channel, and a newer build requires confirmation before installation. |
| Launch on a clean Windows image without the x64 Desktop Runtime | Check the Windows runtime prompt, install the .NET 10 Desktop Runtime, and repeat the launch. |

If a check fails, save the command output and `<config>.work\operations.jsonl` before retrying. Keep the config and work directory together until you finish recovery. The [channel trial](#stablepreview-carrier-and-installer-window) uses the online checks in the installer window.

## 1. Prepare a package

Choose the release and final install layout. Sign resources intended to use Authenticode **before** calculating their manifest hashes. Signing changes bytes. Unsigned third-party resources must be explicitly marked `authenticode: false`.

Run the tooling from PowerShell 7. Example for final signed inputs:

```powershell
.\tools\publish.ps1 -PackageDir core -Version <version> -TargetRoot musicbee-plugins -Files <final-signed-files> -FeedRoot <absolute-staging-root>
```

Use `-NoAuthenticode` only for the intentionally unsigned case. The output is `<FeedRoot>/<PackageDir>/<Version>/` with a JSON **array** in `manifest-fragment.json`, even for one file. Existing version directories are rejected. Stage a fresh version instead of overwriting published bytes.

Copy the resource array into the matching manifest in `src/MBXDist.App/Embedded/releases.json`, confirm target roots and relative paths, and align the channel recommendations and manifest versions. Every resource needs its actual positive size and final SHA-256. Zero/placeholder hashes, unsafe paths, duplicate targets, missing dependencies and inconsistent versions must be corrected before promotion.

For public promotion, each resource URL in `releases.json` must resolve under the selected feed root. A loose build directory can be used directly in Internal mode.

## 2. Prepare the carrier

Update the embedded recommendation deliberately and bump `AppInfo.Version` for a changed recommendation. The build writes `AppInfo.Version` into the EXE's file version, and a running client accepts a download only when that file version is the version in `mbxdist/latest.txt`. Then:

```powershell
.\tools\promote.ps1 -MbxdistVersion <client-version> -FeedRoot <absolute-staging-root>
```

Promotion publishes the framework-dependent Windows x64 single-file Release artifact, checks that the EXE starts with only the installed Desktop Runtime and reports the expected version, and validates embedded metadata and feed bytes before staging a new client version. It rejects an existing client version directory. Do not distribute the launcher from ordinary `bin/Release` build output.

Optional development controls are `-RuntimeFrameworkVersion <version>` and `-OfflineRestoreSource <absolute-package-source>`. Both are unset by default: ordinary promotion uses the SDK's servicing default and configured restore sources. An offline test may select an already cached runtime explicitly; that test choice is not a production runtime pin.

Promotion prepares an **unsigned** client and the local marker. The staging directory must not be a live feed. Sign the staged `mbxdist/<client-version>/mbxdist.exe` on the token before publishing either it or `mbxdist/latest.txt`. Never expose a marker pointing at an unsigned or absent client.

Token signing remains an explicit operator step, for example:

```text
signtool sign /fd sha256 /tr http://timestamp.digicert.com /td sha256 <final-mbxdist.exe>
```

## 3. Verify final signed bytes

Run Release builds/tests and the script tests under `tools/tests`. Provide a real signed fixture when exercising Windows signature acceptance:

```powershell
$env:MBXDIST_SIGNED_FIXTURE = '<absolute-signed-binary-path>'
$env:MBXDIST_SIGNED_THUMBPRINT = '<SHA-256-certificate-hash>'
dotnet test MBXDist.sln -c Release
.\tools\tests\packaging.tests.ps1
```

The fixture test is skipped when those variables are absent. For final release evidence:

1. Copy only the signed EXE into an empty directory and run `version`.
2. Run `validate-feed --feed-root <staging-root> --json` against final feed bytes.
3. Use a scratch `--config`, map a scratch install root, and explicitly install the selected package: `update <id>` → `verify` → `check`.
4. Hold a target open, update, close it, and repeat with the network unavailable. Confirm pending completion and correct state.
5. Exercise real signed client A → B self-update and confirm the original caller receives the final command's exit code and valid JSON.
6. Confirm wrong signatures, wrong hashes and tampered pending content cannot be installed.

Only then review the signed artifacts and marker together for an explicitly authorized commit/push/publication. Keep prior feed versions addressable. The scripts do not push.

## Recommendation reversal and certificate rotation

A newer client may recommend an older package, but already-newer installations are `ahead` and remain untouched. Switching Hub channels also preserves the installed build when the other channel is older. Peer and folder installs require confirmation of the reviewed versions.

For certificate rotation, add the successor **SHA-256** certificate hash alongside the old pin, ship the transition client signed with the old certificate, then move to the new signer after clients have the transition. Remove the old pin only in a subsequent deliberate release.

## Backlog

Installing the other files in a build and checking for builds online are listed in [BACKLOG.md](BACKLOG.md).

## Adding family members

Prepare actual artifacts and installation mechanics before adding a manifest and catalog entry, and include the manifest in the embedded `releases.json` index. The current engine installs files; it does not register MSIX packages or run installers. General `update` acts on installed/interrupted packages; a new advertised member requires explicit selection. MusicBee update sourcing/delivery, Game Bar packaging and third-party hosting remain separate operator decisions.

See README for the command and exit-code contract. Remote telemetry remains disabled; diagnostics are local.


## Stable/Preview carrier and installer window

The app embeds `Embedded/releases.json`, containing channel catalogs and exact version manifests. Promotion's `validate-feed` command verifies **both** channel catalogs and payloads before staging. There is still one client self-update marker, `mbxdist/latest.txt`; package channel selection does not select a different client stream.

The current core payloads are `mb_MBXHub.dll` and `MBXHub.exe`, both placed together in MusicBee's Plugins folder. The local channel records identify Stable 0.5.5.3 and Preview 0.5.5.4. Their resource URLs are `core/<version>/<filename>` relative to the configured feed. These paths are not asserted to exist on the public feed. Stage copies of the exact signed files at these paths and validate before any signing or publication step.

For a disposable GUI test, use `mbxdist.exe gui --config <absolute-test-state.json> --no-self-update`. Select a disposable MusicBee installation and confirm its destination before applying changes. **Check online** reads the live Hub channel list. Install Stable, then follow [Switch between Stable and Preview](#switch-between-stable-and-preview). Try returning to Stable and verify the result against the builds currently offered. Record versions, signatures, hashes, progress, pending behavior, and exit/result evidence. Do not use the operator's real MusicBee installation for this test.
