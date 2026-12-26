# MBXDist backlog

The standalone installer already compares installed, packaged and online files. Online checks are optional. Folder and peer installs work offline. See the [README](README.md) for current behavior and the [playbook](PLAYBOOK.md) for publishing.

## Verify independent Cast and MBXGo updates

The [comparison code](src/MBXDist.App/OnlineReview.cs) postdates the `0.2.0+02614f0` installer used for the end-to-end trial.

- With Hub and Shell already current, offer a newer Cast or MBXGo independently. Download the bundle once, update only the selected files and leave Hub and Shell in place.
- Check a bundle that omits one component and an older channel list without component metadata. A repeat check should skip files already installed.

## Show what changed

Share one set of release notes per group and version between MBXDist and the [download page](https://mbxhub.com/download.html). Keep the notes with the version when it moves from Preview to Stable. Include Cast and MBXGo under MBXHub.

| Where | Optional fields | What to show |
| --- | --- | --- |
| Group row | `name`, `version`, `build`, `date`, `tagline` | A one-line headline. Display the build label as written. |
| Expanded row | `summary` | Short headings and highlights drawn from the changelog. Revise the summary for the whole version as builds change. |
| Summary link | `detail` | The full changelog with individual build history. |

Use plain text for headlines and summaries. Omit missing fields. A group without notes keeps its normal row. Start with new releases and leave earlier notes intact.

- Decide how the manifest carries these fields and how loose build folders supply the same data.
- **MBXHub** — After MusicBee restarts, match the selected Plugins folder to its entry in `%LOCALAPPDATA%\MBXHub\instances.json`. Poll that Hub's `/system/version` for up to two minutes. Show its `/changelog` link only when the installed version is running locally. A missing link must never delay or fail the update. Include `CHANGELOG-mbxgo.md` from the build folder.
- **TrueDat** — Write the headline and summary. Publish `CHANGELOG.md` beside `truedat.exe` and open it in the file viewer.
- **DiffyCat** — Write the headline and summary. Add a detail link if a changelog becomes available.
- **MBXDist** — Write and embed its own changelog and link to it from the installer header.

The [file viewer](src/MBXDist.App/FileViewer.cs) already supports headings, bullets, bold, code and a plain-text switch. Finish Markdown tables and links without adding a browser control or dependency.

## Decide which extra files to install

**Other files** already lists build contents outside the [ten supported roles](src/MBXDist.Core/Embedded/mbxhub.manifest.json).

- Evaluate `mbxutil.exe` first. Check whether MBXGo needs `pde\*.json` and which schemas, documentation, licenses and SBOMs should stay available for viewing only.
- For each addition, define its manifest row, destination and verification rules, including how to authenticate unsigned data and documents.
- Decide whether to add optional **type** (plug-in, program, tool, data or document) and **source** (folder, sharing Hub or web address) fields per row. Existing rows must keep working. The receiving PC controls allowed files and destinations.

## Publishing and recovery

- **MBXDist self-update** — One-time follow-up after the next signed installer is published. Run a copy of 0.2.0 against the normal feed and choose **Check online**. Accept the installer update and confirm the new version relaunches, keeps the selected channel and destination, and resumes the Hub and TrueDat checks. This can wait until after release and requires no PPE setup.
- Resolve large ZIP upload failures on the mapped drive. Verify both FFmpeg and FFprobe. The [TrueDat publisher](tools/publish-truedat.ps1) can skip matching ZIPs on retry and publishes the signed list last. Repeat the interrupted transfer and confirm it finishes without the manual uploads needed during the first rollout.
- Decide whether the [separate Hub, TrueDat and installer feeds](src/MBXDist.App/Embedded/updates.json) need a shared signed catalog. TrueDat signs its file list. Hub promotion publishes an unsigned channel list with versioned ZIP links and hashes. MBXDist verifies the Hub ZIP hash and binary signatures. If a shared catalog is needed, generate and sign its rows during publishing and keep the client read-only.

## Deferred ideas and channel policy

- **Previous releases** — If historical downloads are needed in the installer, index the four versions before Stable in [the archive](../publish), newest first. Backfill existing bundles, then generate rows as builds are added. Pick the highest build number per version and treat DV, EV and RC as display labels.
- **Channel changes** — Keep [Stable and Preview](README.md#switch-between-stable-and-preview). Returning to Stable requires it to catch up with both installed Hub and Shell. Browsing older releases would not authorize downgrades. A rollback option would require a separate decision.
