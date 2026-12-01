# Client lists: duplicate, merge, undo — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax.

**Goal:** Duplicate, merge and undo for client lists.
**Architecture:** A tenant-owned `ClientListVersion` row holds a list's people (JSON) just before each change; `ListHistory`
(Api/Clients) keeps one and trims to 10 per list; undo restores the newest and deletes it.
**Tech Stack:** .NET 9, EF Core (SQL Server), Blazor WASM.
**Spec:** docs/superpowers/specs/2026-12-01-list-duplicate-merge-undo-design.md

## Global Constraints
- Keep 10 versions per list; deleted lists restorable for 30 days.
- Merge never removes the source list. Roles: `CanEdit` as for the other list routes.
- Migration `ClientListVersions` on PaddocksideDbContext; David runs the database update before deploying.

## Review Focus
- Undo after a client was deleted: they are skipped, not an error.
- Restoring a deleted list whose name is now taken: " (restored)" appended.
- A change that changes nothing (adding people already on it) keeps no version.
- Merging a list into itself: refused.
- Undo with no versions: 400 "Nothing to undo".

### Task 1: Domain + storage
- `ClientListVersion(Guid tenantId, Guid listId, string listName, string change, DateTimeOffset at, bool deleted, IEnumerable<(Guid PartyId, DateTimeOffset AddedAt)> members)`; `Members` parsed from JSON.
- `ClientList`: `Snapshot()`, `Restore(members)` (adds missing, removes extra), static `Recreate(Guid id, Guid tenantId, string name, DateTimeOffset at, members)`.
- EF config + migration.

### Task 2: API
- `ListHistory.KeepAsync(db, list, before, change, now, deleted=false)` — trims to 10 per list and drops deleted-list versions older than 30 days.
- Called from add/remove, delete, merge, client create/make-client (list ticks), Relenta import (once per existing list).
- Routes: `POST {id}/duplicate {name}`, `GET {id}/merge?from=`, `POST {id}/merge {fromId}`, `POST {id}/undo`, `GET deleted`, `POST deleted/{versionId}/restore`.
- `ListView` gains `LastChange` ("Added 23 from Prospects, 5 minutes ago") or null.
- Test `Lists_can_be_duplicated_merged_and_put_back` covering the Review Focus lines.

### Task 3: Clients page
- Beside Rename / Delete: Duplicate (name box), Add another list (chooser + preview + confirm), Undo: <last change>.
- "Deleted lists" link under the chooser listing restorable lists.
- Browser check with stubs, desktop and phone.
