# EmptyRecycleBin

Empties the Recycle Bin silently.

The manual preview and Run All confirm individual file entries. Distinct deletions of the same original filename have separate selection IDs. Young files, folders and unverifiable entries appear as skipped in the preview. The script rechecks eligibility when it runs. An empty explicit selection is a no-op. Older saved selections containing only original paths require a fresh preview.

Launching the script without a selection and with `MinAgeDays` set to zero requests a whole-bin clear, including folders. A positive age limit processes eligible files only.

## Usage

```powershell
.\EmptyRecycleBin.ps1
```
