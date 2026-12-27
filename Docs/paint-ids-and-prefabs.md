# Paint IDs, worlds and prefabs

Part of the guide to [custom block-paint textures](paint-textures.md).

The framework supports block-paint IDs from 1 through 1023; ID 0 remains
reserved for unpainted faces. Named custom paint IDs are persisted per world
and synchronized with joining clients, so keep each name stable.

Prefab exports also contain a `.paints.nim` sidecar that maps numeric paint IDs
to those stable names; loading the prefab re-maps custom paints to the
destination world or prefab-editor mapping. Always ship and copy this file
together with the prefab. Without it, for example for prefabs saved by older
versions, the numeric IDs are used as they are, so verify them or repaint
affected faces. The prefab editor and prefab playtesting share their own
persistent mapping in `Saves/Empty/PrefabEditor/paintmappings.nim`.

Removed paints keep their ID
reserved and render with a generated red prohibition symbol rather than having
that ID silently reassigned. High IDs also work with `ImposterExchange` texture
overrides in prefab and runtime imposter generation. Existing world paint data
retains its original encoding until changed.

If a world or editor has no `paintmappings.nim` mapping file, current paint
definitions seed it; assignments that were already lost before migration cannot
be reconstructed. Local mapping files are replaced atomically; managed save
storage uses a staged copy because it does not expose atomic replacement. An
interrupted mapping save may leave `paintmappings.nim.tmp`; preserve it and any
`.bak` file during recovery, then remove the `.tmp` file before retrying. Back
up the world before changing old paint definitions. If a save reports missing
extended-paint data, restore the affected chunk from a backup.

## Problems with prefab paints

Two problems can affect the custom paints of a prefab; the log names the prefab:

- **No free ID:** if all 1023 IDs are in use or reserved, the remaining paints of
  the prefab are left unpainted and listed in the log. Such a prefab can't be
  saved, so its file keeps the paints.
- **Damaged `.paints.nim`:** the prefab editor refuses to load the prefab.
  Restore the file from a backup, or delete it to use the stored IDs as they are.
  In a normal world the prefab is still placed, but its paints may be wrong.

## Recover an interrupted prefab save

Prefab-editor saves and browser property saves are staged before replacing
files. Recovery directories named `.ocb-prefab-save-*` are excluded from prefab
searches. An unfinished transaction blocks loading or saving its prefab; the
log identifies the directory. Preserve that directory and the prefab files
before recovery.

If `.ocb-status` contains `committed`, the new files were installed; if it
contains `rolled-back`, the originals were restored. Without either status, a
complete `.ocb-manifest` (or `manifest.xml` in older journals) lists each
destination and whether it `existed` before the save. A journal manifest has a
`prefab-save` root and a `target` matching the prefab name; do not mistake the
prefab's own XML for a manifest. Restore each existing file from its matching
`.ocb-backup`, and remove each listed destination that did not previously
exist; then move the recovery directory out of the prefab tree before retrying.
If the manifest is missing or incomplete, promotion had not started for
journaled saves; verify the originals before moving the directory. Older
recovery directories without an `.ocb-intent` marker have no reliable
transaction state and require manual inspection. Keep separate backups:
recovery files do not guarantee protection against storage failure or power
loss.

## Unsaved prefab edits

Commands that replace or clear the current prefab refuse to discard unsaved
edits; save them first or use the editor's save/discard prompt. Imposter
generation requires the current prefab to be saved or its edits discarded
first; selecting “Don't Save” in the imposter prompt does not discard them.
Interrupted generation and console conversion or simplification may leave
simplified blocks in the editor; these are marked unsaved and should be
reviewed before saving. Reloading discards unsaved edits. External XML changes
to the loaded prefab are not applied while it has unsaved edits; save or
discard those edits before changing its XML externally.
