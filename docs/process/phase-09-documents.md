# Phase 9: Employee documents and compliance

> **Status:** `Draft` (9-0 built on 26 Dec 2026; the rest is a plan, waiting for the owner's answers to O1 to O4)
> **Created:** 2026-12-26 | **Updated:** 2026-12-26
> **Depends on:** Phases 7l, 7o, 7q and 8 (all merged)
> **Requirements:** PRD v1.0 DOC-01 to DOC-05 and DOC-08, with PRV-07, PRV-08, PRV-10 and PRV-11. DOC-06 and DOC-07 move to Phase 10 (decision 12).

---

## Objectives

1. HR keeps each person's contract, IC copy and certificates in the system, private and encrypted, instead of in folders and chats.
2. The company sees at any time which required documents are missing, waiting for a check, expiring or expired.
3. HR and the person are told 60, 30 and 7 days before a document expires, once each.
4. A medical certificate can be handed in with sick leave, and the manager who approves leave never sees it.
5. Nothing is kept longer than its class allows: the system says what is due, and a person confirms the deletion.

---

### The requirements (PRD v1.0, in short; the PRD is a private document)

| ID             | Asks for                                                                            | Step   |
| -------------- | ----------------------------------------------------------------------------------- | ------ |
| DOC-01         | Documents with type, issue and expiry date; never reachable by a public link        | 9b, 9c |
| DOC-02         | Configurable types and a list of required documents                                 | 9a, 9e |
| DOC-03         | Alerts 60, 30 and 7 days before expiry to HR and the person, in the app and by push | 9e     |
| DOC-04         | Access by permission; every view and download audited                               | 9b, 9c |
| DOC-05         | Type and size limits, malware scan                                                  | 9b     |
| DOC-08, PRV-08 | Flagged for deletion when the retention period ends; a deletion log                 | 9g     |
| PRV-07         | Medical data in its own access class; managers never see the reason or the document | 9f     |
| PRV-10, PRV-11 | Hidden from everyone without the permission; encrypted; sensitive reads audited     | all    |

---

## What exists today (read from `master` at `6ab2d5fa`)

| #   | Fact                                                                                                                                                                                                         | Effect on this plan                                                                      |
| --- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | ---------------------------------------------------------------------------------------- |
| F1  | No upload exists. The old upload code and its public `/uploads` folder were removed in 7n; nginx accepts bodies of at most 1 MB                                                                              | Built new, and never as files under a web folder                                         |
| F2  | `Payslip` already stores a PDF in PostgreSQL, encrypted by `IFieldEncryptor`, and answers 404 to anyone who may not have it                                                                                  | Same shape, but as bytes: the payslip's double base64 makes a file about 78% larger      |
| F3  | The daily backup is a dump of the database only; `backup-db.sh` removes a dump after about 8 days                                                                                                            | Files in the database are backed up with their rows; files on a disk volume would not be |
| F4  | `Staff` has no employment type (full time, contract). It has roles and employment start and end dates                                                                                                        | "Required documents per employment type" (DOC-02) becomes per role                       |
| F5  | Deleting a person is a soft delete, so the database never removes their related rows by itself                                                                                                               | The delete command has to deal with documents explicitly                                 |
| F6  | Module switches (7h) were designed but not built                                                                                                                                                             | The module is not switched off by a flag; it is reached by permission                    |
| F7  | The administrator role receives every catalogue permission at each start, and cannot be edited                                                                                                               | An administrator can open medical documents. See O3                                      |
| F8  | The service worker caches `GET` answers by URL patterns that match anywhere in the address. None matches `/api/documents` today                                                                              | A line in `scripts/ngsw-config.test.mjs` keeps it so                                     |
| F9  | **`staff.manage` is enough to reach any permission**: it can grant any key to anyone (also oneself), assign any role, and reset anyone's password. Permission changes and password resets write no audit row | No access rule in this plan (or in payroll) holds until this is fixed: step 9-0 (fixed)  |
| F10 | `leave.approve` can delete any leave record                                                                                                                                                                  | Leave with a certificate needs a rule (decision 14)                                      |

---

## Questions for the owner

Steps 9-0 and 9a can start without these. Each has a default that is used unless the owner says otherwise.

| #   | Question                                                                                                                                                                                                                                                                                 | Needed before | Default                                                                                                    |
| --- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------- | ---------------------------------------------------------------------------------------------------------- |
| O1  | **Virus scanning needs a bigger server.** ClamAV's documentation asks for at least 3 GB of memory and prefers 4 GB for the scanner alone; the rest of the product uses about 0.3 GB. Is that acceptable, or should uploads go live without a scan (only file type and size are checked)? | 9b goes live  | Scan. Without a scanner the server refuses uploads unless a setting explicitly allows it                   |
| O2  | Which documents must everyone have, and which only some roles (for example a food handler certificate for kitchen staff)?                                                                                                                                                                | Go-live       | Contract and IC copy for everyone; certificates for nobody until set on the page                           |
| O3  | May the administrator role open medical certificates? It holds every permission today. The alternative is a key that this role does not receive automatically                                                                                                                            | 9f            | **The key is not given automatically**; someone with `roles.manage` grants it to another person, on record |
| O4  | Should employees upload their own documents, with HR checking them, or does only HR upload?                                                                                                                                                                                              | 9d            | Employees may upload; it counts only after someone else has checked it                                     |

**For counsel (same list as the other legal questions; nothing here is confirmed law):**

- C1: the retention periods in the table below.
- C2: whether the company may keep a copy of the IC at all after the number has been checked.
- C1a: how long rejected and replaced files may stay.
- C3: whether food handler training and vaccination records are required for this venue, and for whom. Vaccination records are health data, so they belong in the medical class.

---

## Decisions made in this plan (change them here if wrong)

1. **Files live in PostgreSQL**, in their own table (`EmployeeDocumentFiles`), so a list never reads a file. One backup holds the row and its file, they are saved and deleted in one transaction, and nothing is ever under a web folder. Cost: a bigger database and backup. For scale, 100 people with 8 documents of 1 MB is about 0.8 GB, and seven daily dumps of that are about 5.6 GB, because encrypted data does not compress. **Look again at a separate store when the table passes 5 GB.**
2. **Encrypted as bytes** (with a version marker) using the existing key (AES-256-GCM), bound to the document's id, so a file moved to another person's row in the database does not open. `IFieldEncryptor` gains a byte version; the text version is unchanged. As with other personal data, losing `PII_ENCRYPTION_KEY` loses the files. `EncryptionKeyCheck` learns to test one document at start.
3. **PDF, JPEG and PNG only, at most 5 MB.** The type is read from the file's first bytes, never from its name or what the browser says. No Word files (macros). iPhone photos in HEIC are refused with a sentence that says what to do.
4. **Handed out as a download, never shown inside the app's pages:** `Content-Disposition: attachment`, `nosniff`, `no-store`. The original file name is not kept (it can hold personal data); the download is named `<staff id>-<type>.<ext>`.
5. **Scanned before it is stored** (`IFileScanner`, ClamAV over the internal Docker network, never a published port: its protocol has no protection of its own). An infected file is refused and not kept. Only an explicit "OK" passes: a scanner that does not answer, or answers anything else, means "try again shortly". **A password-protected PDF is refused**, because neither the scanner nor the person checking it can look inside. The readiness check reports how old the virus signatures are. Only `ALLOW_UNSCANNED_UPLOADS=true` turns the scan off, and the upload form and startup log then say so.
6. **Document types are company data**, like leave types (7q): name, class, whether it expires, who must have it, whether the person can see it. The class decides access and retention, and is locked once a type has documents, with one exception: a type, or a single document, can be moved **towards** `medical`, never away from it (audited). The editor warns when a type whose name suggests health is given another class. No handler compares a type's name.
7. **Four classes:** `employment` (contract, letters), `identity` (IC copy), `certificate`, `medical`. Medical is a separate access class (PRV-07).
8. **State is stored, dates are not.** Stored: `pending`, `valid`, `rejected`, `superseded`. "Expiring" (60 days or less) and "expired" are worked out from the expiry date when read, so no nightly job has to be right for the page to be right.
9. **Nobody checks their own document**, also not someone in HR. A document HR uploads for somebody else is valid at once, because HR has seen it; one uploaded by its owner is pending, and the owner can withdraw it while it is. The person checking confirms or corrects the dates. **One valid document per person and type** (a partial unique index), unless the type says several are allowed; making one valid supersedes the previous one in the same Serializable transaction.
10. **An id, a number or a message tells nothing.** Someone who may not have a document gets the same 404 as for a made-up id. Medical documents are left out silently of lists, counts, the compliance list, the retention list and the daily summary for anyone without the key; limits are counted per class so that an error does not give the number away.
11. **A person with documents cannot be deleted** (409, "deactivate them instead"). The message is the same whatever the documents are. Documents uploaded by mistake are removed first by someone who holds the key for their class.
12. **Letter templates (DOC-06) and policy acknowledgement (DOC-07) move to Phase 10.** Both are P2 and belong to onboarding, which is where offer and confirmation letters and the first acknowledgement happen.
13. **One rule, class to key, used everywhere:** `medical` needs `documents.medical`; every other class needs `documents.view` to read and `documents.manage` to change. List, download, upload, check, reject, remove, history and retention all ask the same function.
14. **Leave that has a certificate is never deleted** (409, "cancel it instead"), so nobody can destroy a medical record they may not see. The message says no more than the "provided" flag the approver already has.
15. **A certificate follows its leave.** The leave must belong to the document's owner, otherwise 404 as for an unknown id. "Provided" means a pending or valid certificate. The retention date is worked out from the leave's current end date. If the leave is rejected, cancelled or becomes a no-show, the certificate stays and its retention still counts from that end date.
16. **Reasons are data too.** A reject reason is stored encrypted; a removal reason is picked from a fixed list. Audit and deletion rows for medical documents say "a document", never the type.

---

## Access

| Who                                         | Own documents                                              | Other people, normal classes       | Other people, medical                                 | Types and required list |
| ------------------------------------------- | ---------------------------------------------------------- | ---------------------------------- | ----------------------------------------------------- | ----------------------- |
| Any signed-in person                        | See, download, upload (types marked visible to the person) | 404                                | 404                                                   | Read the active types   |
| `documents.view`                            | as above                                                   | List and download                  | 404                                                   |                         |
| `documents.manage` (needs `documents.view`) | as above, never check their own                            | Upload, check, reject, remove      | 404                                                   |                         |
| `documents.medical`                         | as above, never check their own                            | 404 unless they hold the key above | List, download, upload, check, reject, remove         |                         |
| `leave.approve` alone                       | as above                                                   | 404                                | 404; sees only "certificate: provided / not provided" |                         |
| `policy.manage`                             |                                                            |                                    |                                                       | Edit                    |

- Every key is checked again in the database, not only from the token (as `PayrollAccess` does).
- **Every download is audited** (who, whose, which type), also by the owner. Opening another person's list is audited once per request. An audit row never holds a file name, a document number or a reason for sick leave.
- Notifications for medical documents say "a document", never the type.

---

## Data

| Table                   | Holds                                                                                                                                                                                                                                                                                |
| ----------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `DocumentTypes`         | Key (never changes), label, class, `HasExpiry`, `AllowSeveral`, `RequiredFor` (nobody, everyone, roles), `VisibleToOwner`, active, sort order, one version for the whole catalogue. Code defaults until an administrator saves, like `LeaveCatalogReader`                            |
| `DocumentTypeRoles`     | The roles a type is required for                                                                                                                                                                                                                                                     |
| `EmployeeDocuments`     | Person, type, class (copied, so retention does not move), state, issue and expiry date, reference number (encrypted), content type, size, SHA-256, uploaded by and when, checked by and when, reject reason (encrypted), `ReplacesId`, `LeaveRequestId`, `xmin` as concurrency token |
| `EmployeeDocumentFiles` | Document id and the encrypted bytes. Removed with its document                                                                                                                                                                                                                       |
| `DocumentAlerts`        | Document id, expiry date and threshold (60, 30, 7, and 0 for the day it expires), unique together: sent once however often the job runs, and again if the date was corrected                                                                                                         |
| `DocumentDeletions`     | The deletion log: whose, which type, class, why (retention, mistake), by whom, when. No file, no reference number                                                                                                                                                                    |

Migrations only add tables and permissions. Limits: 50 documents a person and class, 10 of their own waiting for a check.

**Retention (proposals from the PRD, all unconfirmed, see C1).** Kept as settings per class, not constants.

| Class                | Due for deletion                                                                |
| -------------------- | ------------------------------------------------------------------------------- |
| `employment`         | 6 years after employment ends                                                   |
| `identity`           | 30 days after employment ends                                                   |
| `certificate`        | 6 years after employment ends (treated as an employment record; not in the PRD) |
| `medical`            | 12 months after the leave ends; without a leave, 12 months after the upload     |
| any, rejected        | 30 days after the rejection (not in the PRD)                                    |
| `identity`, replaced | 30 days after it was replaced (not in the PRD)                                  |

"Employment ends" is `Staff.EmploymentEndDate`. Without that date nothing that depends on it is due, so the retention list also names inactive people who have no end date. Deleted files stay in backups for about 8 days, and in any copy of a backup made elsewhere.

---

## API

| Endpoint                                                                        | Who                                                       | Notes                                                                                                       |
| ------------------------------------------------------------------------------- | --------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------- |
| `GET /api/document-types`, `PUT /api/document-types`                            | Everyone / `policy.manage`                                | Whole catalogue, one version, stale save 409                                                                |
| `GET /api/documents/mine`, `POST /api/documents/mine`, `DELETE .../mine/{id}`   | Signed in                                                 | The person comes from the session, never from the request. Withdraws only a pending document                |
| `GET /api/documents?employeeId=`, `POST /api/documents`                         | A key for at least one class                              | Shows only the classes the caller has a key for. Multipart, one file per request                            |
| `GET /api/documents/{id}/file`                                                  | Owner, or a holder of the class's key                     | 404 to everyone else                                                                                        |
| `POST /api/documents/{id}/check`, `/reject`, `/make-medical`, `DELETE .../{id}` | The key of its class (`make-medical`: `documents.manage`) | Carries the version the page read; `check` carries the confirmed dates                                      |
| `GET /api/documents/compliance`                                                 | `documents.view`                                          | Per person: missing, waiting, expiring, expired. Never counts or names medical documents                    |
| `GET /api/documents/retention`, `POST /api/documents/retention`                 | The key of each class                                     | What is due, in the classes the caller may change; deletes exactly the ids shown and refuses if one changed |

Both upload addresses take an optional `leaveRequestId` (from 9f). Every answer is `no-store`. nginx allows 6 MB on the two upload addresses only, and the API sets the same limit itself. That `location` gets no `add_header` of its own (it would drop the security headers). Uploads have their own rate limit per signed-in person, not per address, because a venue shares one.

---

## Screens

- **Staff detail, new "Documents" tab:** what the person must have and its state, all documents, upload, check, reject, replace, history.
- **My Documents** (`/my-documents`, "My work" group): the same for oneself, made for a phone: take a photo or choose a file.
- **Documents** (`/documents`, `documents.view`): the compliance list with filters (missing, waiting, expiring, expired), cards and table like every list, and the retention list.
- **Company Policy:** a "Document types" section next to "Leave types".
- **Leave:** a certificate can be added when applying or afterwards; the approver sees "provided" or "not provided".

---

## Steps

Each step is one PR (at most 1,500 changed lines; split it if it grows), test first.

| Step    | What                                                                                                                                                                                                                                                                                                                                                                                                                                  | Proof that it works                                                                                                                                                                                                                                                                 |
| ------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **9-0** | **Done (26 Dec 2026; the review widened it to taking access away, see the permissions ADR). Close F9, before anything else.** Per-person permission changes need `roles.manage`; nobody changes their own; nobody grants a permission, assigns a role or resets a password that would give more than they hold themselves; every such change is audited. The bootstrap administrator role keeps working                               | An attack test per route (own grant, role assignment one by one and in bulk, role edit, password reset of someone with more access), each refused and each success audited                                                                                                          |
| **9a**  | Document types: entity, defaults, reader, API, the policy page section, the keys `documents.view` and `documents.manage`. The medical key is **not** added yet: the seed would hand it to the administrator role for good                                                                                                                                                                                                             | Catalogue rules, stale save 409, a guard test that no handler compares a type's name                                                                                                                                                                                                |
| **9b**  | Storing a file: byte encryption, type check, scanner, upload, download, delete, limits, audit, nginx, the ClamAV service as an optional compose profile. The medical class is refused everywhere until 9f                                                                                                                                                                                                                             | On real PostgreSQL: no plain bytes in the table, a file swapped between rows does not open, 404 for each wrong caller, the harmless EICAR test file refused, scanner down means refused, 6 MB refused, HTML named `.pdf` refused, encrypted PDF refused                             |
| **9c**  | HR side: Documents tab, check, reject, replace, delete-person guard                                                                                                                                                                                                                                                                                                                                                                   | Two people checking at once: one wins, the other gets 409; own document cannot be checked; replacement supersedes in the same transaction                                                                                                                                           |
| **9d**  | My Documents (O4)                                                                                                                                                                                                                                                                                                                                                                                                                     | A person cannot upload for, list or open anyone else's; phone check at 390 px                                                                                                                                                                                                       |
| **9e**  | Compliance list and alerts: a daily job, in the app and by push                                                                                                                                                                                                                                                                                                                                                                       | Each threshold once; after 40 days of downtime only the nearest one is sent; stops after a valid replacement; the bell opens the right page; no alert to the owner for a type they cannot see; nothing for inactive people; HR gets one summary a day, not one message per document |
| **9f**  | The medical class: `documents.medical` in the catalogue with a "not granted automatically" set that the seed skips (changes `SeedData`, `BootstrapRoleTests`, `PermissionCommandTests`, the message in `SetRolePermissionsCommand` and `adr-permissions-not-roles.md`); it can be granted by a holder of `roles.manage` who does not hold it, only to someone else. Certificates with leave and the reference column that 7q deferred | A leave approver gets 404 for the file and no wording that gives the reason away; a person without the key sees no trace in any list, count, summary or error; another person's leave id is a 404; leave with a certificate cannot be deleted                                       |
| **9g**  | Retention list, confirmed deletion, deletion log                                                                                                                                                                                                                                                                                                                                                                                      | Table test per class and date edge; the file is really gone from both tables; a changed document stops the batch                                                                                                                                                                    |
| **9h**  | Close: E2E for the whole journey, security review by someone who did not write it, attack tests, ADR, CLAUDE.md, the counsel questions file                                                                                                                                                                                                                                                                                           | Weekly E2E and ZAP workflows run by hand once and pass                                                                                                                                                                                                                              |

9c and 9d can swap. 9e and 9g need 9c. 9f needs 9-0, 9b, 9c and 9d.

---

## Out of scope

- Letter templates, policy acknowledgement, electronic signatures (Phase 10).
- Passports and work permits as built-in types: the company employs no foreign workers. A company can add such a type itself; it has an expiry date like any other.
- Reading text out of documents, previews inside the app, Word files, sending documents by email.
- Automatic deletion without a person (PRV-05), data subject export (PRV-03) and the breach register (PRV-09): a privacy phase of their own.
- A tool to re-encrypt everything with a new key.

---

## Risks

| Risk                                                                   | Likelihood | Impact | Mitigation                                                                                                                    |
| ---------------------------------------------------------------------- | ---------- | ------ | ----------------------------------------------------------------------------------------------------------------------------- |
| Someone reads another person's document                                | Med        | High   | One access check used by every endpoint, 404 for all refusals, a test per caller and class, independent security review in 9h |
| A malicious file reaches an HR computer                                | Low        | High   | Three file types by content, scan before storing, download only. A scanner does not catch everything                          |
| Medical details leak through a notification, audit row, count or error | Med        | High   | "A document" everywhere; the compliance list leaves the class out; tests assert on the text itself                            |
| The scanner needs more memory than the server has, and uploads stop    | Med        | Med    | O1 before go-live; uploads fail closed with a clear message; the rest of the product does not depend on it                    |
| Backups grow                                                           | Med        | Low    | 5 MB limit, 5 GB review point                                                                                                 |
| The encryption key is lost                                             | Low        | High   | Already true for staff data; the key belongs in the company's password store before go-live                                   |
| A wrong retention period deletes something the law requires            | Low        | High   | Nothing is deleted without a person confirming; the periods are settings and stay marked unconfirmed until counsel answers    |

---

## Validation criteria

- [ ] Every row of the access table has a test that the allowed caller gets in and the others get 404 or 403
- [ ] A database dump holds no readable file, reference number or original file name
- [ ] An upload never succeeds unscanned unless the setting says so
- [ ] No document address is cached by the service worker (`npm run guard:test`)
- [ ] Pages checked in the running app at 1280 and 390 px
- [ ] Coverage scan finds no gap; all suites pass
- [ ] Multi-perspective review completed (see `REVIEW_CHECKLIST.md`)

## Rollback

Each step is one squash commit and can be reverted on its own. The migrations only add tables; reverting the code leaves them unused. Dropping them deletes documents, so it needs the owner's word and a backup first.

---

## Review notes

**Plan review, 2026-12-26** (independent, read against the code; 12 findings, all taken into the plan):

| Finding                                                                                                                            | Severity  | What changed                                                                            |
| ---------------------------------------------------------------------------------------------------------------------------------- | --------- | --------------------------------------------------------------------------------------- |
| `staff.manage` can reach any permission, with no audit row; confirmed in the code, and it applies to payroll too                   | Blocker   | F9 and step 9-0                                                                         |
| The medical key would have been seeded to the administrator role before O3 was answered, and uploads opened before the key existed | Blocker   | Key moved to 9f with an explicit exception in the seed; the class is refused until then |
| Access table, endpoints and retention disagreed about medical documents                                                            | Blocker   | Decision 13, one rule for all                                                           |
| Counts, limits, reasons and logs could give a medical document away                                                                | Important | Decisions 10, 11 and 16                                                                 |
| Deleting leave would have deleted a certificate the deleter may not see                                                            | Important | Decision 14                                                                             |
| Certificates had no endpoint and no rule for changed leave                                                                         | Important | Decision 15                                                                             |
| A wrong class could not be corrected                                                                                               | Important | Decision 6: towards medical only                                                        |
| Two valid documents of one type, wrong dates, no withdrawal                                                                        | Important | Decision 9, alert key                                                                   |
| Rejected and replaced files were kept for years                                                                                    | Important | Retention rows                                                                          |
| A password-protected PDF passes a scan unread                                                                                      | Important | Decision 5                                                                              |
| The start-up key check ignored documents; small factual errors                                                                     | Minor     | Decision 2, F3, bell, requirements table                                                |

## Sign-off

- [ ] All validation criteria met
- [ ] Review completed (all 7 perspectives from `REVIEW_CHECKLIST.md`)
- [ ] Phase 10 plan updated based on findings
- [ ] CLAUDE.md updated
