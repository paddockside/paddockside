# Client lists: duplicate, merge, undo — design

David, 1 Dec 2026. Approved in chat ("keep A, keep 10"; "yes, go ahead and build it").

## Why
Laurel Oak's lists came from Relenta and are being reshaped for the trial. Staff want to copy a list, fold one list into
another, and be able to put a list back if a change was a mistake.

## What
- **Duplicate** a list to a new name: everyone on it, copied.
- **Merge** ("Add another list to this one…"): everyone on list A goes onto list B, nobody twice. **A stays as it is.**
  Before merging, staff see how many are new and how many are already on B.
- **Undo**: just before any change to a list's people (ticked on/off, merge, Relenta import, a client added with lists
  ticked, deleting the list), Paddockside keeps a copy of who was on it. **The last 10 copies per list are kept.**
  "Undo: <what changed>, <when>" puts the list back to the copy before that change; again goes back another step. No redo.
- **Deleted lists** can be brought back with their people for 30 days (a name now taken gets " (restored)").
- People since removed from Clients are skipped when a list is put back. Renames aren't counted.
- Same roles as changing lists today (not Read only). Every action goes in the audit log.

## Approaches
1. **Copy of the whole list before each change (chosen).** Simple, exact, covers every source of change, tiny storage.
2. A log of each add/remove, replayed backwards. Smaller rows but fiddly to undo merges and imports exactly.
3. Undo through the audit log. The audit log holds sentences, not membership; would need it reworked.

## Left to the builder
Table shape, endpoint routes, where the controls sit on the Clients page (beside Rename / Delete the list).
