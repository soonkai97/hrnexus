# ADR: Access is decided by permissions, never by a role's name

> **Status:** Accepted
> **Date:** 2026-11-14
> **Phase:** 7o, `docs/process/phase-07o-retire-role-names.md`

---

## Context

- Every endpoint and page was already gated by a permission (`perm:<key>` policies, `permissionGuard`), resolved from role defaults and per-user overrides. The two seeded role names, `SUPERADMIN` and `MANAGER`, survived as leftovers: a token claim nothing read, a frontend tier (`admin | manager | employee`) used by no route, dead controller branches, and the recipient lists for notifications.
- The recipient lists caused a real defect: pending-leave, withdrawn-leave and password-reset notices went to people **named** manager or administrator. A custom role holding `leave.approve` never heard about leave waiting for it, and a role merely named MANAGER was told about things it could not act on.
- The names also gave a false sense of protection. The only check that stopped an administrator account from being deleted compared a role name, while the real lock-out risk (the last person able to manage roles and permissions) was guarded for deactivate but not for delete.

## Decision

No code compares a role's name to a constant. The names `SUPERADMIN` and `MANAGER` no longer exist.

- **Notifications follow permissions:** holders of `leave.approve` (pending and withdrawn leave) and `staff.manage` (password-reset requests), by the same rule as the permission resolver (role grants, plus per-user grants, minus per-user revokes, active accounts only). The person a notice is about is never told.
- **Lock-out protection is by permission:** the last active holder of `roles.manage` cannot be deactivated or deleted.
- **The first administrator role** is the one role flagged `IsSystem`, found by the flag. On a fresh install it is created as `ADMINISTRATOR`. It always holds every permission (granted at each start, and its permissions cannot be edited), cannot be deleted, and can be renamed.
- **The first-run account** (`HRADMIN`) is created only in an empty database, with the password the installer sets in `FIRST_ADMIN_PASSWORD` (no default since 26 Dec 2026), so deleting or renaming it never brings it back.
- **Nobody gives or takes away access they do not hold, and nobody changes their own** (added 26 Dec 2026, Phase 9 step 9-0). Before that, `staff.manage` could reach any permission: by a per-person grant, by assigning the administrator role, or by resetting an administrator's password. Per-person permissions now need `roles.manage`. An account with more access than yours cannot be reset, renamed, switched on or off, or deleted by you. Taking away is held to the same rule because a permission nobody holds could never be given back, and because a person stripped of their access could then have their password reset. Each change is audited.
- The access token carries no role claim; the frontend has no role tier.
- A migration renames `SUPERADMIN` to `ADMINISTRATOR` (or folds it into an existing `ADMINISTRATOR`, so nobody loses access) and makes `MANAGER` an ordinary role.

## Consequences

- A person's access is explained by one thing: the permissions their roles and overrides grant. A new company can name its roles anything.
- On an existing install, `MANAGER` is an ordinary role: it keeps its members and permissions but no longer receives every new catalog permission automatically; a new permission must be granted to it on the roles page. Only the first administrator role is granted new permissions automatically.
- **Keep two people in the administrator role.** One administrator who forgets their password cannot be helped by anyone with less access, and the app has no other way back in.
- HR without a permission cannot switch off or reset someone who has it (for example a manager who approves leave): give HR that permission or ask an administrator.
- Whoever sets a password knows it, so it only serves to choose an own one: the server refuses everything else until then (added 26 Dec 2026). The one who set it can still sign in before the person does and choose a password themselves. That works until the person first tries to sign in and cannot, so give access to a new account only once the person has signed in. Closing it fully needs a separate channel to the person, such as a code by email or phone. Accounts from before this change were signed out and asked once (`AskEveryoneForOwnPassword`), the first administrator included.
- Known gap: a browser that was already receiving notifications for someone (an open page, or phone notifications) keeps receiving them after their password changes.
- Known gap: someone with `staff.manage` and `payroll.signoff` can make a second account they control somebody's manager.
- An installation with one administrator cannot adjust that person's own extra permissions; it needs a second person with `roles.manage`. Someone who holds every permission can still open a second account with every permission: the rule stops people gaining access, not an administrator misusing it. The audit log shows it.
- Deleting the seeded administrator is possible once another active person holds `roles.manage`; deleting the last one is refused.
- Notices can reach more people than before (everyone holding the key) and fewer (nobody named MANAGER without the key).

## How to reverse

1. Run the migration's `Down` **before** reverting the code (the old seed would otherwise create a second `SUPERADMIN`).
2. Revert the sub-phase PRs in reverse order.
