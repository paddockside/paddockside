# Staff page Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Rename Members to Staff, give staff names, plain role names, confirm role changes, list first with "Add staff".

**Architecture:** Name stored per tenant on `Membership.Name` and carried on `StaffInvitation.Name` (identity context, one migration). API `/api/members` keeps its routes; adds `name` on invite and `POST /api/members/{id}/name`. Labels change in `MemberRoles.Label` only; stored role values unchanged.

**Tech Stack:** .NET 9, EF Core (identity context), Blazor WASM, xUnit isolation tests.

**Spec:** docs/superpowers/specs/2026-11-30-staff-page-design.md

## Global Constraints
- Role labels: TenantAdmin → "Admin", Manager, Coordinator, Viewer → "Read only". Stored values unchanged.
- Name: max 100 characters, trimmed; required on invite; optional (null) for people already on staff.
- Page at `/staff`; `/members` still opens it. Menu label "Staff".
- User-visible "tenant admin" wording becomes "admin".
- No hex colours; only existing Tailwind tokens.

## Review Focus
- Inviting someone already invited (re-send) keeps the newest name.
- A client accepting a staff invitation gets the invited name on the new membership.
- Re-inviting a suspended staff member: accept updates name only if the membership has none.
- Blank or 101-character name on invite or rename → 400 with a plain message.
- Renaming someone in another tenant → 404.

---

### Task 1: Names stored and served
**Files:** `Infrastructure/Identity/Person.cs` (Membership.Name), `StaffInvitation.cs` (Name), `PaddocksideIdentityDbContext.cs` (HasMaxLength(100)), `StaffInvitations.SendAsync(..., CancellationToken, string? name = null)`, identity migration `StaffNames`, `Api/Members/MemberEndpoints.cs`.
- [ ] Test `Staff_have_names_given_when_invited_and_editable` in MemberTests: invite with name "Sam Example" → invitation view Name; accept → member view Name "Sam Example"; rename to "Samantha Example" → 204 and shown; blank/101 chars → 400; other tenant's id → 404.
- [ ] Implement: `InviteRequest(Email, Role, string? Name)`, `NameRequest(string Name)`, `MemberView.Name`, `InvitationView.Name`; Accept copies invitation name onto a new membership, or onto an existing one with no name.
- [ ] Run isolation tests; commit with Task 2.

### Task 2: Plain role names
**Files:** `Domain/MemberRole.cs`, `Web/Components/StaffNav.cs` RoleLabel, user-visible "tenant admin" strings, `SupportAndAuditTests.cs:152` expected ("Read only", "Coordinator").
- [ ] Update labels and strings; run tests.

### Task 3: Staff page
**Files:** rename `Web/Pages/Members.razor` → `Staff.razor` (`@page "/staff"`, `@page "/members"`), `StaffNav.cs` link, `PaddocksideApi.cs` (InviteAsync name, RenameMemberAsync), Web DTOs.
- [ ] List first; "Add staff" toggles the form (name, email, role); role change via select then Confirm/Keep; rename inline; invitations below; support section last.
- [ ] Verify in the browser with stubbed API; hex check; commit and push.
