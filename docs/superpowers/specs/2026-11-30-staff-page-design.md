# Staff page (short design)

Approved by David, 30 Nov 2026.

## Intent
The staff page (today "Members") isn't clear. David wants to add Laurel Oak's staff and give them roles, plainly.
Some staff are also clients; that's coincidence, and the two stay separate (a client can already accept a staff
invitation with the same email and keeps their owner access).

## Approaches
- **Tidy the existing page (chosen).** Invite, role change, suspend and phones already work and are tested; the
  problem is naming and layout.
- Pick staff from Clients: rejected, staff needn't be clients.
- A new staff section with per-person pages: more than the job needs.

## Design
- Called **Staff** in the menu, the page title and the address (`/staff`); `/members` still opens it.
- The list comes first. **Add staff** at the top opens the form: name, email, role.
- Each person shows a **name** and their email. The name is given when adding them, can be edited later, and is
  stored on the staff person (one identity database update). People without a name show their email as today.
- Roles get plain names: **Admin**, Manager, Coordinator, **Read only**, each with its one-line description. The
  role values stored don't change, only the labels.
- Changing a role asks to confirm before it's saved. Suspend, reactivate and phone sign-out stay as they are.
- Waiting invitations show under the list; Paddockside support access in its own section lower down.

## Builder's calls
- The name is optional for people already on staff; required when adding someone new.
- Wherever a staff member's email shows as the author or actor (audit, invitations "by"), the name is used when
  there is one only on this page for now.
