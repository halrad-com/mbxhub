# MBXDist Backlog

Work that is not scheduled. MBXDist does none of this today.

## Use every file in a build

A build folder holds more than the components MBXDist installs. The window lists the rest under **Other files**. They include `mbxutil.exe`, the `pde\*.json` files for MBXGo, schemas, READMEs, licenses and SBOMs.

To make them useful:

- Decide which files are worth installing and where each one belongs. `mbxutil.exe` is the first candidate. The `pde` files may not be needed.
- Describe each installable file in the manifest with a destination and a row, like the current components.
- Decide how to trust files that carry no signature, such as JSON and documentation.

## Show what is new

Before an update, show what changed between the installed version and the one offered.

- Add a **What's new** link to each row that has an update. It opens in the window that already shows the other files.
- Show only the entries newer than the installed version.
- Take the text from the changelog published with the build. MBXGo already ships one in the build folder. The Hub's is exported as `changelog.html`, so publishing needs to put a readable copy beside the build.
- Let the manifest name the changelog for each row. A row without one shows no link.
- MBXDist needs a changelog of its own, so people can see what changed in the updater.

## Give each row a type and a source

Treat the manifest as a table with one row per file. The group is already a field that only orders and nests the rows. Two more fields would extend it:

- **Type** says what the file is, such as a plugin, program, tool, data file or document. It could decide how the file is checked and whether it is installed or only listed.
- **Source** says where that file comes from, such as the build folder, another folder, a sharing Hub or a web address. Rows in one list could then come from different places.

A row without these fields keeps working as it does today.

## Check for builds online

Let a manifest point to files in another location, including a web address, so MBXDist can check for updates without a build folder or share.

- The window already takes its names and grouping from the loaded manifest. A manifest from another location can use the same rows.
- The publishing process owns the manifest. Each publish adds or updates the rows for the files it built, with their version, date, size and hash, then signs the manifest. Nobody edits it by hand.
- MBXDist is downstream. It checks the manifest's signature, compares the published rows with the installed files and never writes to the manifest.
- Keep the manifest separate from the client, so a new build does not need a new MBXDist.
- The manifest can hold several versions of a file. What it holds decides what MBXDist can offer:
  - **Current** is the recommended build, from `mbxhub.com/downloads/rc/`.
  - **Preview** is always the latest build, for people who choose it, from `mbxhub.com/downloads/preview/`.
  - **Previous** lists the last four versions before Current from [`publish`](../publish), newest first, with one build for each. It uses the latest build in the folder, which is the one with the highest build number in its name. Labels such as DV, EV and RC are shown as they are and never used to sort or compare.
- Adding a build to `publish` also writes its manifest rows, in the same step. The rows list the files in that bundle, so a build with fewer files simply has fewer rows.
- Builds already in `publish` have no manifest rows. Add them for the four listed versions by reading their bundles. Older builds stay in `publish` for manual download.
- Publishing a new build updates the Preview rows. Promoting a build to Current updates the Current rows. Each happens in the same step as the file copy.
- The channel downloads keep the same file name while their contents change. Prefer rows that point to the bundle with the build number in its name, so a row's hash always matches its file.
- Choosing a Previous build is a deliberate step back. A normal update keeps a newer installed file, so this choice has to allow older files for that one install.
- Current replaces today's Stable channel name.
- The published builds are zip bundles, so a row needs the bundle's address and the name of the file inside it. MBXDist downloads the bundle once, checks it and takes out the files it needs.
- Decide where the manifest is hosted.
- Keep folder and peer updates working offline. Checking online stays optional.
