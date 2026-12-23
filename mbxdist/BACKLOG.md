# MBXDist Backlog

Work that is not scheduled. MBXDist does none of this today.

## Use every file in a build

A build folder holds more than the components MBXDist installs. The window lists the rest under **Other files**. They include `mbxutil.exe`, the `pde\*.json` files for MBXGo, schemas, READMEs, licenses and SBOMs.

To make them useful:

- Decide which files are worth installing and where each one belongs. `mbxutil.exe` is the first candidate. The `pde` files may not be needed.
- Describe each installable file in the manifest with a destination and a row, like the current components.
- Decide how to trust files that carry no signature, such as JSON and documentation.
- Consider opening a README or license directly from its row.

## Check for builds online

Let a manifest point to files in another location, including a web address, so MBXDist can check for updates without a build folder or share.

- The window already takes its names and grouping from the loaded manifest. A manifest from another location can use the same rows.
- Decide where the manifest is hosted and how the client verifies it before trusting its hashes.
- Define what the manifest says about versions and dates, so newer files are recognized the same way as in a folder.
- Keep folder and peer updates working offline. Checking online stays optional.
