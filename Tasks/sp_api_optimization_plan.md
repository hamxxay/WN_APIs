# Stored procedures and API: performance and security plan

**Scope:** every `WN_` stored procedure in the database (642 on SAC400), the SQL text inside the C# code, and the API around them.
**Goal:** faster, safer under load, harder to attack. **Business logic stays exactly the same:** the same inputs give the same rows, totals, numbers, messages and responses.
**Out of scope for now:** new indexes on tables. The plan never needs one. Where an index would help further, it is noted as "later", not done.
**Status:** plan only. Nothing has been changed. Written 16 December 2026 from SAC400 and the code on `main`.
**Working files:**
- `Tasks/sp_performance_audit_2026-12-16.csv`: every procedure, its grade and the patterns found in it.
- `Tasks/inline_sql_inventory_2026-12-16.csv`: every SQL statement written inside the C# code.

---

## 1. Where we start (facts, measured on SAC400)

### Database

| Area | Finding | Why it matters |
|---|---|---|
| Measurement | Query Store is **off**, and the API's login cannot read the server's run-time statistics. | Today nobody can say which procedure is slow on live. Everything below is from reading the code. |
| Procedures | 642 `WN_` procedures. Static grade: A 313, B 92, C 85, D 103, E 49. 46 of the 49 worst are called by the API. | The grade is about how they will behave when data grows. SAC400's data is small: the largest business table has 737 rows. |
| Compatibility level | 130 (SQL 2016) on a SQL 2019 server. | No table-variable row estimates, no scalar-function inlining, no batch mode. That affects 204 table variables in 83 procedures and 14 procedures that call scalar functions. |
| Isolation | Read Committed Snapshot is **off**. There are 2,150 `NOLOCK` hints in procedures and about 614 in the C# SQL. | `NOLOCK` on money tables can read uncommitted, doubled or missing rows. Without it, readers and writers block each other. |
| Patterns | Catch-all filters `(@p IS NULL OR col = @p)`: 182 procedures. Functions around columns in `WHERE`/`JOIN`: 157. Searches starting with `'%'`: 59. Correlated sub-queries in `SELECT` lists: 51. Loops: 15. | These stop SQL Server from using a good plan or the existing indexes. |
| Money path | `Vouchers_Insert` holds a **global exclusive lock** until the caller commits. `CustomerLedger_Insert` scans its whole table on every call. The callers then scan it again with a redundant `UPDATE ... WHERE ShortGUID`. Fee receipts re-run the same table functions up to 4 times. | Every invoice and receipt in the company queues behind the one being posted. |
| Triggers | 88 audit triggers on `WN_` tables, writing to `WN_AuditLog` (270k rows). | They add to the cost of every write. Their cost has never been measured. |

### Security

| Area | Finding | Severity |
|---|---|---|
| Database login | The API's login is **db_owner**. The database has **TRUSTWORTHY ON**, and the database's owner is a **sysadmin**. | **Critical.** With these three together, anyone who gets SQL into this login (a bug, a stolen connection string) can make themselves sysadmin of the whole server. |
| Network | The SQL Server listens on a public IP address and port. The connection uses `TrustServerCertificate=True`, so the server's certificate is never checked. | High: the server is open to the internet, and a man-in-the-middle can't be detected. |
| Tokens | The API accepts the sign-in token from the query string (`?token=`, `?access_token=`) on **every** endpoint. | Medium: tokens in URLs end up in browser history, proxy logs and referrers. |
| API surface | Swagger is served on the live server. | Medium: it publishes a map of every endpoint. |
| CORS | Live allows any `*.vercel.app` origin, `http://` origins and `localhost`, with credentials. | Medium: anyone can host a page on vercel.app that is allowed to call the API. |
| Webhook | The WhatsApp webhook checks Meta's signature only when `WhatsApp:AppSecret` is set. | Medium if the secret is missing on live. |
| SQL text | 465 SQL statements in the C# code (59 files), 100 of them built with string interpolation. The values are integers or column names from code, not user text, so no injection was found. | Low today, but it's the pattern injection bugs grow from. |
| Dynamic SQL in procedures | 17 procedures use `sp_executesql`. All pass user text as parameters. | No issue found; keep it that way. |
| Already good | Per-user and per-IP rate limiting, query strings kept out of logs, SQL error text hidden from responses, JWT validation (issuer, audience, lifetime, revocation check), a weak-key check on the live JWT key, upload size limits. | Keep. |

### API

| Area | Finding |
|---|---|
| SQL inside the code | 465 statements in 355 methods. 162 are in `DbRepository.cs` (119 methods). 128 statements **write** data, across 21 files. 23 sit in controllers and API services, outside the repository layer. 53 are "is the script installed yet" catalog checks. |
| Parameters | `AddWithValue` is used 1,753 times. It guesses the type, so text goes as `nvarchar` of the value's exact length. That means implicit conversions, and one cached plan per length for inline SQL. |
| Results | Most reads return `IDictionary<string, object?>` rows. That's flexible, but every value is boxed and serialized by reflection. |
| Transport | No response compression. Big lists and dashboards go uncompressed. |
| Connections | Some methods open several connections for one request: up to 14 opens in `TransferRepository`. |
| Background work | 20+ hosted services poll the database on timers. |

---

## 2. Principles

1. **Measure first.** No procedure is changed before its baseline is recorded (duration, CPU, reads, rows) and an equivalence test exists for it.
2. **Equivalent, not "similar".** A change is accepted only if, for the same inputs, the old and new versions return the same result sets (same columns, rows, order where ordered) and write the same rows. The equivalence harness (phase 0.3) is the judge, not code review.
3. **Small batches.** One procedure, or one small family of them, per change. Each change has an undo copy and is safe to run again.
4. **SAC400 first, live only with the owner's permission.** This follows the combined-invoice rules: branch, commit each step, no merge without the owner's word.
5. **Security before speed.** Phase 1 runs first because it closes real risk at almost no cost to behaviour.
6. **No new indexes.** Every step must stand without one. Where an index would add more, it goes on the "later" list (section 9).

### Changes allowed without approval (they keep the logic the same)

- Read the same value once instead of many times; load a table function's result once into a temp table.
- Merge several single-row lookups on the same key into one `SELECT`.
- Move work that doesn't need locks out of a transaction, or earlier than a global lock, when the order doesn't change the result.
- Add `OPTION (RECOMPILE)` to catch-all queries.
- Rewrite `CAST(col AS DATE) = @d` as `col >= @d AND col < DATEADD(DAY, 1, @d)`. The same holds for `YEAR()` and `MONTH()`.
- Drop `LOWER()` and `RTRIM()` in comparisons. The collation is case-insensitive and `=` ignores trailing spaces. Drop `LTRIM()` only after checking the data has no leading spaces.
- Replace a correlated sub-query in the `SELECT` list with one grouped join that returns the same values.
- Turn a table variable into a temp table.
- Turn a loop into a set-based statement when the result is provably identical.
- Delete a statement whose effect is already done. Example: `UPDATE CustomerLedger SET Status = 1` after inserting with `@Status = 1`.
- Remove `NOLOCK` once Read Committed Snapshot is on.

### Changes that need a named decision (they *can* change results)

- `NOT IN (subquery)` → `NOT EXISTS`: different when the column can be NULL.
- Removing `DISTINCT` or `UNION` (as opposed to `UNION ALL`).
- Changing the `ORDER BY` of a `TOP` or paged query: ties can come back in a different order.
- Any change to rounding, money types or date arithmetic.
- Adding a transaction where there was none: better consistency, but different behaviour on failure.
- Caching: data shown can be a few seconds old.
- Anything inside the shared accounting procedures (`Vouchers_Insert`, `CustomerLedger_Insert`, `Ledgers_Insert`), which other modules also use.

---

## 3. Phase 0: Baseline and safety net (about 1 week)

### 0.1 Turn measurement on
- SAC400: turn **Query Store** on (read-write, capture mode Auto, 1 GB). This is a database setting, not data, but it still goes through the normal script and permission route.
- Live: the same, with the owner's permission. Give a monitoring login `VIEW SERVER STATE`, or let the DBA run the baseline queries.
- Record a baseline for every `WN_` procedure: executions, average and maximum duration, CPU and logical reads, over at least one full working week on live, including a month-end billing run.
- **Done when:** a baseline table exists for the top 100 procedures by total duration on live. It replaces the static grade as the priority list.

### 0.2 Measure the API
- Add timing per endpoint (p50/p95/p99, count) and per database call (procedure name, duration, rows) to the logs. Use Serilog with one wrapper around the existing `SP(...)` / `Proc(...)` / `Cmd(...)` helpers.
- **Done when:** a weekly report lists the slowest 20 endpoints and the procedures behind each.

### 0.3 Equivalence harness
Reuse the pattern of the combined-invoice checks (`Database/CombinedInvoice/CMB_*_check`):
- For a procedure under change, keep the old text as `<name>_OLD` on SAC400 only.
- Run both with the same set of real inputs inside a transaction that is rolled back. The inputs are recent invoices, receipts, bookings and edge cases: WHT, combined, multi-month, part-paid, cancelled.
- Compare every result set and every row written. Rows are compared as hashes, so no personal data is ever printed.
- **Done when:** the harness runs for `WN_FeeReceipts_Insert` and `WN_Invoices_Insert`, and adding a procedure takes one config line.

### 0.4 Maps
- Endpoint → service → repository method → procedures and inline SQL. It's built from the code and checked against the phase 0.2 logs.
- **Done when:** for any procedure we can name the screens that use it.

### 0.5 Load replay
- A small load script, for example k6 or a .NET console app. It replays the top 20 endpoints with realistic concurrency against SAC400, including **2–5 cashiers posting receipts at the same moment** and the recurring billing job running alongside.
- **Done when:** the baseline for p95 and blocked time under load is recorded.

---

## 4. Phase 1: Critical security (about 1–2 weeks; no business change)

| Step | What | Done when |
|---|---|---|
| 1.1 Least-privilege login | Create role `wn_app`. Grant `EXECUTE` on schema `dbo`. Until phase 4 removes the inline SQL, also grant `SELECT, INSERT, UPDATE, DELETE` on the tables the C# SQL touches; the inventory CSV gives the list. Add `VIEW DEFINITION` for the "is the script installed" probes. Move the API to a new login in that role. Deploy scripts use a **separate** deploy login. Remove the API login from `db_owner`. | The API runs a full regression on SAC400 under the new login; the old login is disabled. |
| 1.2 TRUSTWORTHY OFF | First check that nothing needs it (CLR assemblies, cross-database `EXECUTE AS`, Service Broker). Then `ALTER DATABASE ... SET TRUSTWORTHY OFF`. Consider giving database ownership to a non-sysadmin login. | Checked on SAC400 and live; the off switch runs on SAC400 and then on live. |
| 1.3 Network and encryption | Firewall the SQL port to the API server(s) and the admins' VPN only. Install a proper certificate and connect with `Encrypt=True; TrustServerCertificate=False`. | No connection succeeds from an outside IP; the API connects with certificate checking. |
| 1.4 Rotate secrets | Rotate the database password, which is in many developers' local files, the JWT key, the encryption key and the mail app password. Keep them in server environment variables or the IIS app pool settings, never in files on shared drives. | Old secrets no longer work. |
| 1.5 Token in URL | Accept `?token=` / `?access_token=` only on the few endpoints that really need it (direct file and PDF download links), by route. Better still, replace those with short-lived single-use download links. | Any other endpoint ignores a token in the query string. |
| 1.6 Swagger | Off on live, or behind sign-in plus a super-admin role. | `/swagger` gives 404 on live. |
| 1.7 CORS | Live: an exact list of origins (CMS, website, app), `https` only. Remove `*.vercel.app`, `http://` and `localhost`. Preview builds get their own non-live API. | Only the listed origins get CORS headers. |
| 1.8 Webhook | Make `WhatsApp:AppSecret` required on live: refuse to start, or refuse every POST, without it. | An unsigned POST gets 401. |
| 1.9 Access to records | For every endpoint that takes an id or public id, confirm it checks the caller's location or ownership (`RecordScope`, `LocationScopeGuard`). Customer endpoints must only ever return the caller's own records. | A checklist of endpoints, each marked "scoped" or "fixed". |
| 1.10 Headers and limits | Add `X-Content-Type-Options: nosniff`, `Referrer-Policy`, `frame-ancestors 'none'` for API responses. Set a default request size limit globally, with the existing larger limits kept per upload endpoint. | Headers present; oversized requests refused. |
| 1.11 SQL rules | A written rule (section 8): no SQL built from strings in C#; dynamic SQL in procedures only through `sp_executesql` with parameters, and `QUOTENAME` for any object name. | The rule is in the PR checklist. |

---

## 5. Phase 2: Database-wide settings (about 1 week of testing; a few minutes to apply)

| Step | What | Risk and how it is controlled |
|---|---|---|
| 2.1 Read Committed Snapshot ON | Readers see the last committed data instead of waiting or reading dirty rows. Explicit `UPDLOCK` / `HOLDLOCK` hints keep working, so the number-allocation and money paths are unchanged. | Code that *relies* on a reader blocking needs explicit locks. Search for any reads used as "check, then write" without `UPDLOCK`, and add the hint first. tempdb usage grows a little. Load replay (0.5) before and after. |
| 2.2 Compatibility level 130 → 150 | Free gains: table-variable estimates, scalar-function inlining, adaptive joins, batch mode. | Plans change. Query Store (0.1) shows each regressed query, and the old plan can be forced. Run the whole harness and the load replay on SAC400 first. |
| 2.3 Remove `NOLOCK` | After 2.1, `NOLOCK` only adds risk. Remove it per procedure as each one is touched in phase 3, money procedures first, not as one big sweep. | Equivalence harness. |

---

## 6. Phase 3: Stored procedures, in waves (about 6–10 weeks)

The order comes from the live baseline (0.1). Without it, use the waves below. Each wave ends with harness, then load replay, then the owner's approval, then live.

### Wave A: the money path (highest value, highest care)
`WN_FeeReceipts_Insert`, `WN_FeeReceipts_PostVoucher`, `WN_Invoices_Insert`, `WN_Invoice_CreateRecurring`, `WN_Invoice_PostCombinedVoucher`, `WN_CustomInvoice_Insert`, `WN_SDA_Request_Decide`, `WN_BookingRoom_Transfer`, `WN_Booking_TransferSpace`, `WN_BookingCustomerChange_Run`, `WN_FeeReceipts_CreateDueMonthly`.

Agreed fixes, all of which keep the logic the same:
1. **Shorten the global voucher lock.**
   - Delete the redundant `UPDATE dbo.CustomerLedger ... WHERE ShortGUID` (`WN_Invoices_Insert` line 1170, `WN_FeeReceipts_PostVoucher` line 428).
   - Call `CustomerLedger_Insert` *before* `Vouchers_Insert`; it doesn't take the voucher id.
   - Build every description and account title before `Vouchers_Insert`.
2. **Post ledger lines in one statement.** `Ledgers_Insert` is a plain one-row insert, so one `INSERT ... SELECT FROM (VALUES ...)` writes the same rows.
3. **Fee receipts:**
   - Load `WN_FeeReceipt_InvoiceHeads` and `WN_FeeReceipt_MonthPlan` once into temp tables (today up to 4 calls each).
   - Read the 5 `OrderStatus` ids in one statement.
   - Write `ChargeTypeId` / `OtherDescription` in the `INSERT`, not in a second `UPDATE`.
   - Pass the customer, location, company and branch already resolved to `PostVoucher`, instead of resolving them a second time.
4. **Invoices:**
   - Read `WN_Bookings` once at the top (today about 11 reads of the same row).
   - Resolve the customer code once (today twice, plus a third time in `WN_CustomersVendors_SyncOnInvoice`).
5. **Email comparisons:**
   - Plain `=` instead of `LOWER(LTRIM(RTRIM(...)))` in `WN_FeeReceipts_Insert` (lines 259, 269) and `WN_CustomersVendors_SyncOnInvoice` (line 98). The existing Email indexes then get used.
   - In the sync procedure this also stops a range lock on the **whole** `CustomersVendors` table for the length of the invoice transaction.
   - Check live for leading spaces first.
6. **Cash/bank fallback.** Resolve the default cash/bank account per company once (a settings row, or passed by the API) instead of scanning `AccountsCOA` with `LIKE '%Cash%'` on every day-pass cash receipt. *Decision: the result must be the same account the current rule picks; prove it per company.*
7. Repeat the same review for the other procedures in the wave: one read per row, lookups before the lock, set-based instead of loops, functions out of predicates.

### Wave B: lists and searches
`WN_GetInvoicesListFiltered`, `WN_GetInvoicesList`, `WN_FeeReceipts_GetList`, `WN_FeeReceipts_GetUnpaidInvoices`, `WN_Customers_GetKycList`, `WN_Customers_GetListFiltered`, `WN_Payments_GetListFiltered`, `WN_Agreements_GetList`, `WN_CustomInvoice_GetList`, `WN_AuditLog_GetPaged`.
- `OPTION (RECOMPILE)` on catch-all queries.
- Count once: a separate count query only when the API asks for the total, instead of `COUNT(*) OVER ()` on every page. *Decision if the screen needs the total on every page.*
- Date filters rewritten as ranges.
- `WN_AuditLog_GetPaged`: one count per filter set, not per page, and the page query stays on the clustered key.
- Searches with a leading `'%'` stay; they need a full-text index or a search column, which is on the "later" list.

### Wave C: dashboards
`WN_Ceo_*`, `WN_SalesMgr_*`, `WN_Dash_*`, `WN_RoleDashboard_*`, `WN_Dashboard_GetCustomerBalances`, `WN_Customers_GetOverview`.
- Replace the ~30 sub-queries per procedure with one grouped pass per table, joined once.
- Table variables become temp tables.
- Pair this with API caching (phase 5.3), so a dashboard is computed once per scope every 30–60 seconds, not once per click.

### Wave D: the rest
The remaining D and E grade procedures, then C grade when someone touches them for other work.

### Shared and special objects
- **Audit triggers (88).** Measure the cost of one insert or update with and without the trigger on SAC400. Optimise the trigger bodies so they write the same audit rows (one set-based insert per statement, no per-row work). Never remove a trigger.
- **Shared accounting procedures** (`Vouchers_Insert`, `CustomerLedger_Insert`). The code-number logic scans with `YEAR()` / `MONTH()` and serialises everything through a global lock. Changing it is the biggest remaining gain, but other modules use these procedures. *Owner and accountant decision.* Until then, only the call sites change (Wave A, fix 1).
- **Unused procedures.** 112 `WN_` procedures are not referenced by the API. Some are called by other procedures or jobs. List them, confirm with the database's own dependency data and the live baseline (zero executions over a month), then move them to an `archive` schema. Don't drop them.

---

## 7. Phase 4: Move the SQL out of the C# code into procedures (about 4–6 weeks; can run alongside phase 3)

Today 465 SQL statements live in the C# code: 162 in `DbRepository.cs`, plus 58 other files, including controllers and API services. This phase moves them into stored procedures, called through the repositories.

### Rules
1. **One procedure per operation**, named `WN_<Entity>_<Action>`, for example `WN_Quotations_UpdateRevision`. Its script lives under `Database/<Area>/` with the usual undo note.
2. **Move first, improve later.** The first version of each procedure holds the same SQL text, so it behaves identically. Improvements follow as a separate step under phase 3's rules.
3. **Same transaction behaviour.**
   - If the C# runs several statements inside a `SqlTransaction`, the procedure runs them inside one transaction.
   - If the C# runs them with no transaction, the procedure keeps that too. Adding atomicity is a decision (section 2).
4. **Typed parameters.** Every parameter declared with its `SqlDbType` and size. No `AddWithValue`, so no implicit conversions.
5. **Lists of ids** that are interpolated into `IN (...)` today become a table-valued parameter (`dbo.IntList`) or a comma string split with `STRING_SPLIT` inside the procedure.
6. **Dynamic column names** (for example `UPDATE ... SET {col}`) become fixed procedures, or one procedure with an allow-list and `QUOTENAME`.
7. **SQL in controllers and API services** (23 statements: `InvoiceController`, `CombinedInvoicing`, `RentScheduleInvoicing`, `RecurringBillingRun` and others) moves into a repository first, then into a procedure. Controllers never touch `SqlConnection`.
8. **"Is the script installed" probes** (53 statements: `COL_LENGTH`, `OBJECT_ID`) are **not** turned into procedures. Once every script is on live, delete the probes and their fallbacks. *Owner decision: which scripts are confirmed on live.* Until then, cache each probe's answer per process instead of asking the database on every call.

### Order
1. **Reads in `DbRepository.cs`** (98 `SELECT`s): lowest risk, biggest file.
2. **Writes** (128 statements in 21 files). One method per pull request; equivalence harness on the rows written.
3. **The other repositories,** largest first: `DayPassRepository` 29, `BookingRoomEndRepository` 28, `BookingEndRepository` 23, `RentScheduleBookingRepository` 19, `InvoiceContentRepository` 13, `QuotationApprovalRepository` 12, `BookingEmployeeRepository` 11, `TransferRepository` 11, then the rest.
4. **Controllers and API services.**

### Done when
- No SQL text outside `Database/`: a check in the build fails on `SELECT`/`UPDATE`/`INSERT`/`DELETE` in `.cs` files.
- The API login holds only `EXECUTE` (phase 1.1's temporary table grants removed).
- Optional, in its own step: `DbRepository.cs` (8,970 lines) is split by entity into smaller repositories behind the same interface.

---

## 8. Phase 5: API performance (about 2–3 weeks)

| Step | What | Keeps behaviour? |
|---|---|---|
| 5.1 Typed parameters | One helper for procedure calls with typed parameters and one default timeout. Replaces `AddWithValue` as each method is touched in phase 4. | Yes |
| 5.2 One connection per operation | Methods that open several connections in turn (up to 14 in `TransferRepository`) use one. | Yes |
| 5.3 Caching | Reference data (locations, statuses, charge types, account lists, settings) goes in `IMemoryCache` for 1–10 minutes, cleared when the CMS changes it. Dashboards are cached per role, location and filter for 30–60 seconds. | *Decision:* dashboards can be up to a minute old. |
| 5.4 Compression | Brotli/Gzip response compression for JSON. Not for PDFs, which are already compressed. | Yes |
| 5.5 Paging caps | Every list endpoint has a server-side maximum page size (for example 200). | Yes; today's screens ask for less. |
| 5.6 Hot endpoints | For the 10 busiest endpoints, read rows into typed classes instead of dictionaries, producing the **same JSON** (checked by comparing responses). | Yes, by test. |
| 5.7 Background services | Review all 20+ hosted services: the interval, no overlap with itself, and one instance only if the API ever runs on two servers (a lock row or `sp_getapplock`). | Yes |
| 5.8 PDF rendering | A limit on how many headless-browser PDF renders run at once, so a burst can't exhaust memory. | Yes |

---

## 9. Later (needs indexes or design work, not in this plan)

- Missing indexes on join columns found in the audit: `WN_Spaces(LocationId)`, `WN_Bookings(IdGUID)`, `WN_BookingDetails(IdGUID, SpaceId)`, `WN_Quotations(BookingId / SpaceId / CustomerId)`, `CustomerLedger(ShortGUID)`.
- Full-text search, or a computed search column, for the `'%text%'` searches.
- Code-number generation in the accounting procedures (a counter table or a `SEQUENCE`).
- Invoice number `MAX(Id) + 1` in `WN_Invoices_Insert`: two invoices created at the same moment can get the same number. This is a correctness fix; schedule it as soon as the owner agrees.

---

## 10. Rollout for every change

1. Branch from `main`, one branch per wave, following the combined-invoice branch rules.
2. Save the procedure's current text from SAC400 (`OBJECT_DEFINITION`) as the undo copy.
3. Make the change on SAC400 and run the equivalence harness until it shows zero differences.
4. Run the load replay; it must be no slower at p95 and show no new blocking.
5. Owner approval, then run on live in a quiet window, with the undo script ready.
6. Watch Query Store and the API p95 for 48 hours. On any regression, undo first and investigate after.

---

## 11. Standards for new work (so the problem doesn't come back)

Every new or changed procedure:
- starts with `SET NOCOUNT ON; SET XACT_ABORT ON;` and uses `TRY/CATCH` with a rollback;
- has no `NOLOCK` (once RCSI is on) and no functions around columns in `WHERE`/`JOIN`;
- uses `OPTION (RECOMPILE)` on catch-all filters;
- reads each row once and keeps lookups out of transactions where the order allows;
- uses no loops where a set-based statement does the same;
- builds dynamic SQL only with `sp_executesql` and parameters.

Every API change:
- calls procedures with typed parameters, and puts no SQL in C#;
- checks location or ownership for every id it accepts;
- uses no token in URLs.

The PR checklist gets these lines, and `/code-review` is pointed at them.

---

## 12. Risks

| Risk | Mitigation |
|---|---|
| A "pure performance" change alters a total or a number. | The equivalence harness on real inputs, rows compared as hashes; no change goes live without zero differences. |
| Compatibility level 150 slows some queries. | Query Store baseline first; force the old plan per query; can be switched back in seconds. |
| RCSI changes a check-then-write path. | Search for those paths and add explicit `UPDLOCK` first; load replay. |
| Removing db_owner breaks a feature that writes to a table directly. | Phase 1.1 grants table rights from the inventory, then a full regression on SAC400 before live. |
| SAC400 data is too small to show real problems. | Phase 0.1 baseline on live; load replay at realistic concurrency; a copy of live data on a test server, if the owner allows it. |
| Other modules depend on the shared accounting procedures. | They aren't changed without the owner and accountant. |

---

## 13. Decisions needed from the owner

1. Permission to turn on Query Store on live and give a monitoring login `VIEW SERVER STATE` (phase 0.1).
2. Approval of the security phase (1.1–1.4) and a quiet window for it, since the login change and secret rotation sign everyone out once.
3. Read Committed Snapshot and compatibility level 150 (phase 2), after the SAC400 results.
4. Whether dashboards may be up to 60 seconds old (5.3).
5. Whether moved SQL may be wrapped in a transaction where the C# had none (phase 4, rule 3).
6. Which feature scripts are confirmed on live, so their "is it installed" probes can be deleted (phase 4, rule 8).
7. Whether the shared accounting procedures may be changed (Wave A and section 9).
8. The invoice-number duplicate fix (section 9).

---

## 14. Rough timeline (one developer, full time)

| Phase | Effort | Can overlap with |
|---|---|---|
| 0 Baseline and harness | 1 week | — |
| 1 Security | 1–2 weeks | 0 |
| 2 Database settings | 1 week (mostly testing) | 3 |
| 3 Procedures, waves A–D | 6–10 weeks | 4 |
| 4 SQL out of C# | 4–6 weeks | 3 |
| 5 API performance | 2–3 weeks | 4 |

Total: about **3–4 months** to finish everything. The security phase and Wave A deliver most of the value in the **first 5–6 weeks**.
