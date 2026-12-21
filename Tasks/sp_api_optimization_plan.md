# Stored procedures and API: performance and security plan

**Scope:** every `WN_` stored procedure in the database (642 on SAC400), the SQL text inside the C# code, and the API around them.
**Goal:** faster, safer under load, harder to attack. **Business logic stays exactly the same:** the same inputs give the same rows, totals, numbers, messages and responses.
**Out of scope for now:** new indexes on tables. The plan never needs one. Where an index would help further, it is noted as "later", not done.
**Status:** phase 0.3 done on 18 December 2026: the equivalence harness `Database/Optimization/OPT_00_equivalence_harness` passes its self-test on SAC400 (14 met, 0 not met, 1 skipped as designed), on branch `feature/sp-api-optimization`, not committed. Phase 4 batches 1–30 (quotations and the session context; users, ownership and access checks; customers, attendants and agreements; bookings, billing, contacts and tax; door devices, mobile access and UniFi; people on other bookings, access cards and nav badge reads; door-device, mobile-access and UniFi writes; user, person and role writes; agreement, booking, space-config, contact and sidebar writes; the small repositories; the API project's invoice statements; day passes; end booking and end room; rent tables and their change requests; invoice wording and quotation approval history; Grandstream, multi-room quotations and bookings, opening-balance reads, two customer lists and the shared audit identity; space transfer requests, the transfer credit link, multi-room invoice rows and the combine switch; the DbRepository fallbacks, then the door-device reads and the challans of a booked space, then the admin dashboard and the sidebar badges, then a booking's rent table, then End booking and End room, then employee history and quotation approval, then multi-room facts, combined-invoice inputs and the Access page employees, then multi-room invoice lines and the front desk, then the 1Bill switch, offer snapshots and a quotation's rent table, then the space-free check, transfer credit and the transfer history, then the last statements, then the day-pass booking row, moved and fixed) done on SAC400: 364 procedures, harness 512 met (batch 18 was the sweep of the files no batch had covered; from batch 19 on, the rule 8 fallbacks go, by the owner's decision of 21 December 2026: live gets every feature script first), 0 not met; `DbRepository.cs` calls them (not on live). Progress is tracked in section 7. Written 16 December 2026 from SAC400 and the code on `main`; order revised 18 December 2026 (section 0).
**Working files:**
- `Tasks/sp_performance_audit_2026-12-16.csv`: every procedure, its grade and the patterns found in it.
- `Tasks/inline_sql_inventory_2026-12-16.csv`: every SQL statement written inside the C# code.

---

## 0. Order of work (revised 18 December 2026)

The SQL move (phase 4) comes first, because it is what makes the main security fix possible: an API login that can only run procedures.

| Step | When | What |
|---|---|---|
| 1 | Days 1–3 | Equivalence harness (0.3). Query Store on for live, with the owner's permission (0.1): it only collects. |
| 2 | Weeks 1–3 | Phase 4, SQL out of C#: `DbRepository.cs` reads, then writes, then the other repositories, then controllers and API services. |
| 3 | Week 4 | Phase 1: switch the API to an execute-only login and remove it from db_owner. Then the access review. |
| 4 | Weeks 4–8 | Phase 2 (database settings), then the phase 3 waves, Wave A first, using the live data collected meanwhile. Phase 5 alongside. |

**Intentional, out of scope** (the user's decision, 18 December 2026; not findings and not plan steps):
- TRUSTWORTHY ON with a sysadmin database owner
- SQL Server on a public IP with `TrustServerCertificate=True`
- secrets on developers' machines
- the sign-in token accepted in the URL
- Swagger on live
- CORS for `*.vercel.app`, `http://` and `localhost`
- the optional WhatsApp webhook signature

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
| Database login | The API's login is **db_owner**. TRUSTWORTHY ON and a sysadmin database owner stay as they are (intentional, section 0). | **Critical.** As db_owner, anyone who gets SQL into this login (a bug, a stolen connection string) can read or change any table, and with TRUSTWORTHY ON can make themselves sysadmin. Because the database settings stay, an execute-only login (phase 1.1) is the protection. |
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
5. **The SQL move before the login change.** Phase 4 runs first, so the login can then be cut down to execute-only without breaking anything (section 0).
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
Tool: `Database/Optimization/OPT_00_equivalence_harness`. It follows the pattern of the combined-invoice checks (`Database/CombinedInvoice/CMB_*_check`) and runs on SAC400 only.
- **Old side:** for the SQL move (phase 4), the inline SQL exactly as the C# sends it. For a procedure change (phase 3), the old text kept as `<name>_OLD` on SAC400 only.
- **New side:** the new procedure.
- **Inputs:** both sides run with the same parameter sets, taken from real rows (recent invoices, receipts, bookings) and edge cases (WHT, combined, multi-month, part-paid, cancelled).
- **Writes:** each side runs inside its own transaction, which is always rolled back. The rows each side wrote are read back inside that transaction and compared.
- **Comparison:** every result set (columns, types, rows, order where ordered), rows affected, and rows written. Columns that differ by nature (identity values, `SYSDATETIME()` stamps) are named per case and left out. Rows are compared as hashes, so no personal data is ever printed.
- **Cases:** each moved statement or changed procedure is one entry in a JSON case file.
- **Done when:** the harness passes its self-test (equal reads pass, a changed read is caught, an equal write passes, a changed write is caught, nothing is left behind), and adding a case takes one JSON entry.

### 0.4 Maps
- Endpoint → service → repository method → procedures and inline SQL. It's built from the code and checked against the phase 0.2 logs.
- **Done when:** for any procedure we can name the screens that use it.

### 0.5 Load replay
- A small load script, for example k6 or a .NET console app. It replays the top 20 endpoints with realistic concurrency against SAC400, including **2–5 cashiers posting receipts at the same moment** and the recurring billing job running alongside.
- **Done when:** the baseline for p95 and blocked time under load is recorded.

---

## 4. Phase 1: Security (about 1 week, after phase 4; no business change)

The items marked intentional in section 0 are not part of this phase.

| Step | What | Done when |
|---|---|---|
| 1.1 Execute-only login | Runs **after phase 4**, once no SQL text is left in the C# code. Create role `wn_app` with `EXECUTE` on schema `dbo` and nothing else. Move the API to a new login in that role. Deploy scripts use a **separate** deploy login. Remove the API login from `db_owner`. Because TRUSTWORTHY ON and the sysadmin owner stay (section 0), this is what stops a leaked API login from reaching the rest of the server. | The API passes a full regression on SAC400 under the new login; the old login is disabled. Then live, with the owner's permission. |
| 1.2 Access to records | For every endpoint that takes an id or public id, confirm it checks the caller's location or ownership (`RecordScope`, `LocationScopeGuard`). Customer endpoints must only ever return the caller's own records. | A checklist of endpoints, each marked scoped or fixed. |
| 1.3 Headers and limits | Add `X-Content-Type-Options: nosniff`, `Referrer-Policy` and `frame-ancestors 'none'` for API responses. Set a default request size limit globally, with the existing larger limits kept per upload endpoint. | Headers present; oversized requests refused. |
| 1.4 SQL rules | A written rule (section 11): no SQL built from strings in C#; dynamic SQL in procedures only through `sp_executesql` with parameters, and `QUOTENAME` for any object name. | The rule is in the PR checklist. |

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
4. **Typed parameters.** Every parameter declared with its `SqlDbType` and size where that sends exactly what the C# sends today (ints, bits, id lists, search text).
   - **Exception, decimals:** keep `AddWithValue` for decimals. SqlClient *truncates* a decimal to a parameter's declared scale, while the server *rounds* it into the column, so declaring `Decimal(18,2)` in C# would change stored amounts.
   - **Text and dates:** the procedure parameter matches what `AddWithValue` sends today: `NVARCHAR(MAX)` for text (an over-long value still fails at the INSERT, as now), `DATETIME` for `DateTime`.
5. **Lists of ids** that are interpolated into `IN (...)` today become a table-valued parameter (`dbo.IntList`) or a comma string split with `STRING_SPLIT` inside the procedure.
6. **Dynamic column names** (for example `UPDATE ... SET {col}`) become fixed procedures, or one procedure with an allow-list and `QUOTENAME`.
7. **SQL in controllers and API services** (23 statements: `InvoiceController`, `CombinedInvoicing`, `RentScheduleInvoicing`, `RecurringBillingRun` and others) moves into a repository first, then into a procedure. Controllers never touch `SqlConnection`.
8. **"Is the script installed" probes** (53 statements: `COL_LENGTH`, `OBJECT_ID`) are **not** turned into procedures. Once every script is on live, delete the probes and their fallbacks. *Owner decision: which scripts are confirmed on live.* Until then, cache each probe's answer per process instead of asking the database on every call.

### Keeping the number of procedures down (from batch 2, 18 December 2026)
Behaviour stays identical: every procedure, new or reused, gets harness cases with zero differences before the C# calls it. Applied in this order for each method:

1. **Dead code first.** Before moving a method's SQL, check whether anything still calls it (controllers, services, interfaces, tests). If nothing does, list it for deletion instead of making a procedure. Nothing is deleted yet: the list is shown per batch for a decision.
2. **Reuse existing procedures.** If an existing `WN_` procedure on SAC400 already returns the same rows and columns as the inline SQL, call it and create nothing; a harness case proves it. If the columns, order or types differ, make a new procedure; the C# is never changed to fit.
3. **One list procedure per query family.** Where the C# builds several variants of one query (optional filters, search, locations, paging), make one procedure with optional parameters (`NULL` = filter not used) and `OPTION (RECOMPILE)` on the main query. Each variant gets its own harness case. Not for single-row lookups that run on nearly every request: those stay separate, without RECOMPILE.
4. **Share identical statements.** If two or more methods run the same SQL, differing only in a constant (such as `'Accepted'` or `'Declined'`), make one procedure with that constant as a parameter.
5. **Upsert only where one method already does "check, then update or insert".** Use `UPDATE ... WITH (UPDLOCK, HOLDLOCK)`, then `IF @@ROWCOUNT = 0 INSERT ...`; never `MERGE`. Two harness cases each: the row exists, and the row is new. A separate insert method and a separate update method are never merged: a duplicate insert must still fail as it does today.

**Never:**
- `@Action`-style multi-purpose procedures
- generic procedures that build SQL from table or column names
- SQL left inline to save a procedure

**Reported after each batch:**
- procedures created
- procedures avoided, by rule (1–5)
- methods listed as unused
- harness result

### Progress against the estimate
Estimate: about **300 new procedures** for the **412 statements** that move (465 in the inventory, minus the 53 probes of rule 8).

| Batch | Script | Statements moved | Procedures created | Avoided (rule: count) | Unused methods listed | Harness |
|---|---|---|---|---|---|---|
| 1. Quotations, session context | `Database/Optimization/SQLMOVE_01_quotations.sql` | 13 | 10 | 3 (rule 3: 1, rule 4: 2) | 0 | 22 met, 0 not met |
| 2. Users, ownership and access checks | `Database/Optimization/SQLMOVE_02_users_access.sql` | 20 | 20 | 1 (rule 1: 1) | 1 | 21 met, 0 not met |
| 3. Customers, attendants, agreements | `Database/Optimization/SQLMOVE_03_customers_agreements.sql` | 14 | 14 | 2 (rule 1: 2) | 2 | 14 met, 0 not met |
| 4. Bookings, billing, contacts, tax | `Database/Optimization/SQLMOVE_04_bookings_billing.sql` | 8 | 8 | 0 | 0 | 8 met, 0 not met |
| 5. Door devices (HIK), mobile access, UniFi | `Database/Optimization/SQLMOVE_05_hik_unifi.sql` | 14 | 14 | 2 (rule 3: 2) | 0 | 16 met, 0 not met |
| 6. People on other bookings, access cards by location, nav badge reads | `Database/Optimization/SQLMOVE_06_access_cards_people.sql` | 3 | 3 | 1 (rule 2: 1) | 0 | 6 met, 0 not met |
| 7. Door-device, mobile-access and UniFi writes | `Database/Optimization/SQLMOVE_07_hik_unifi_writes.sql` | 10 | 10 | 0 | 0 | 15 met, 0 not met |
| 8. User, person and role writes | `Database/Optimization/SQLMOVE_08_users_people_roles.sql` | 12 | 5 | 2 (rule 4: 2) | 0 | 9 met, 0 not met |
| 9. Agreement, booking, space-config, contact and sidebar writes | `Database/Optimization/SQLMOVE_09_agreements_bookings_writes.sql` | 16 | 13 | 0 | 0 | 16 met, 0 not met |
| 10. Small repositories (reception, employees, custom invoice, e-mail senders, attendance, dashboards, billing settings, audit identity) | `Database/Optimization/SQLMOVE_10_small_repositories.sql` | 26 | 21 | 5 (rule 2: 4, rule 3: 1) | 0 | 29 met, 0 not met |
| 11. API project: InvoiceController, RentScheduleInvoicing, CombinedInvoicing | `Database/Optimization/SQLMOVE_11_invoice_api.sql` | 12 | 10 | 2 (rule 4: 2) | 0 | 10 met, 0 not met |
| 12. Day passes (`DayPassRepository`) | `Database/Optimization/SQLMOVE_12_day_pass.sql` | 27 | 27 | 3 (rule 2: 2, rule 3: 1) | 0 | 43 met, 0 not met |
| 13. End booking and end room (`BookingEndRepository`, `BookingRoomEndRepository`) | `Database/Optimization/SQLMOVE_13_booking_ends.sql` | 31 | 31 | 3 (rule 3: 3) | 0 | 34 met, 0 not met |
| 14. Rent tables and their change requests (`RentScheduleRepository`, `RentScheduleBookingRepository`) | `Database/Optimization/SQLMOVE_14_rent_schedule.sql` | 13 | 12 | 1 (rule 1: 1) | 1 | 17 met, 0 not met |
| 15. Invoice wording per location, quotation approval history and discount (`InvoiceContentRepository`, `QuotationApprovalRepository`) | `Database/Optimization/SQLMOVE_15_invoice_content_quotation_approval.sql` | 14 | 14 | 0 | 0 | 17 met, 0 not met |
| 16. Grandstream, multi-room quotation and booking rooms, opening-balance reads, customer lists, discount-cap locations, the audit identity of three repositories (`GwnRepository`, `QuotationRoomsRepository`, `BookingRoomsRepository`, `CustomerOpeningBalanceRepository`, `ListFilterRepository`, `DiscountCapsRepository`, `OffersRepository`, `ServiceSwitchRepository`) | `Database/Optimization/SQLMOVE_16_rooms_gwn_small.sql` | 27 | 24 | 3 (rule 2: 3) | 0 | 29 met, 0 not met |
| 17. Space transfer requests, meeting rooms, deposit months, the transfer credit link, multi-room invoice rows, the combine switch (`TransferRepository`, `TransferCreditStore`, `MultiRoomInvoiceRepository`, `CombinedInvoiceRepository`) | `Database/Optimization/SQLMOVE_17_transfers_invoices.sql` | 13 | 11 | 2 (rule 1: 2) | 2 | 22 met, 0 not met |
| 18. Final sweep of the files no batch had covered (`OnlinePaymentAlertService`, `SecurityDepositReportService`, `AccessOfficerRepository.Employees`, `DayPassSql`, `InvoiceCoverageSql`, the scanner's leftovers) | no script | 0 | 0 | 0 | 0 | no cases (nothing moved) |
| 19. Rule 8 lifted: `DbRepository.cs` (quotation and booking breakdowns, quotation-to-booking sync, paid amounts, WHT, follow-ups, customer spaces and invoices, revert state) | `Database/Optimization/SQLMOVE_19_dbrepository_fallbacks.sql` | 21 (18 moved, 3 not-installed texts deleted) | 18 | 0 | 0 | 27 met, 0 not met |
| 20. Rule 8 lifted: `DbRepository.cs` door devices (machine list and location, attendant contexts, access overview, stats, events, expiring members, analytics, one person's analytics) and the challans of a booked space | `Database/Optimization/SQLMOVE_20_hik_fallbacks.sql` | 10 | 10 | 0 | 0 | 19 met, 0 not met |
| 21. Rule 8 lifted: `DbRepository.cs` admin dashboard (overview, occupied spaces, security collected) and sidebar badges; `DashboardRoomsSql.cs` deleted, `BranchSql` / `DeviceLocationSql` text helpers removed | `Database/Optimization/SQLMOVE_21_dashboard_fallbacks.sql` | 6 (4 moved, 2 probe texts deleted) | 4 | 0 | 1 | 10 met, 0 not met |
| 22. Rule 8 lifted: a booking's rent table (`RentScheduleBookingRepository`: invoiced periods, rows, save, offer removal, copy from the quotation, booking list) and `RentScheduleInvoicing.FindInvoiceForPeriodAsync` | `Database/Optimization/SQLMOVE_22_rent_schedule_fallbacks.sql` | 9 | 8 | 1 (rule 4: 1) | 0 | 15 met, 0 not met |
| 23. Rule 8 lifted: End booking and End room (`BookingEndRepository`, `BookingRoomEndRepository`: targets, invoices, schedule cuts / deletes / restores, the combined row, the room status, the people of the room) | `Database/Optimization/SQLMOVE_23_booking_end_fallbacks.sql` | 18 (17 moved, 1 probe text deleted) | 15 | 1 (rule 4: 1) | 0 | 17 met, 0 not met |
| 24. Employee history of a booking (`BookingEmployeeRepository.GetHistoryAsync`, 8 sources) and quotation discount approval (`QuotationApprovalRepository`) | `Database/Optimization/SQLMOVE_24_employee_history_quotation_approval.sql` | 17 (16 moved, 1 set-up check kept) | 10 | 0 | 0 | 16 met, 0 not met |
| 25. Rule 8 lifted: multi-room facts (`BookingRoomsRepository`), combined-invoice inputs (`CombinedInvoiceRepository`), the Access page employees (`AccessOfficerRepository.Employees`) | `Database/Optimization/SQLMOVE_25_rooms_combined_employees.sql` | 11 (9 moved, 2 probe texts deleted; plus 2 set-up checks kept and 2 already listed as unused in batch 17) | 8 | 0 | 0 (`GetSharesAsync`, `IsCombinedAsync` already listed) | 9 met, 0 not met |
| 26. Rule 8 lifted: multi-room invoice lines (`MultiRoomInvoiceRepository`) and the front desk (`ReceptionRepository`, ROLE_01_receptionist columns) | `Database/Optimization/SQLMOVE_26_multiroom_invoice_reception.sql` | 10 (7 moved, 3 probe texts deleted; plus 2 set-up checks kept) | 7 | 1 (rule 2: 1) | 0 | 8 met, 0 not met |
| 27. Rule 8 lifted: the 1Bill switch and invoice content stamp (`InvoiceContentRepository`), the offer snapshot columns (`OfferSnapshotStore`), a quotation's rent table (`RentScheduleRepository`) | `Database/Optimization/SQLMOVE_27_onebill_offer_snapshot_quotation_schedule.sql` | 12 (12 moved; plus 3 checks kept) | 16 | 0 | 0 | 16 met, 0 not met |
| 28. Rule 8 lifted: the space-free check (`SpaceHoldCheck`), transfer credit (`TransferCreditStore`), the transfer history (`TransferRepository.ListTransferHistoryAsync`) | `Database/Optimization/SQLMOVE_28_space_hold_transfer_credit_history.sql` | 13 (10 moved, 3 probe texts deleted; plus 3 checks kept) | 8 | 0 | 0 | 17 met, 0 not met |
| 29. Rule 8 lifted, the last statements: one-time discounts and ledger heads of a combined invoice (`CombinedInvoicing`), the payment alert, the issued notice of recurring billing, who added a booking room's people, the day-pass check, discount caps, the quotation discount mode, the one-time discount booking facts, a room's transfer rows | `Database/Optimization/SQLMOVE_29_remaining_statements.sql` | 17 (13 moved, 4 probe and fallback texts deleted) | 12 | 2 (rule 2: 2) | 1 | 15 met, 0 not met |
| 30. The day-pass booking row (`DayPassRepository`), moved and fixed (owner's decision, 21 December 2026) | `Database/Optimization/SQLMOVE_30_day_pass_booking_insert.sql` | 1 | 1 | 0 | 0 | 1 met, 0 not met |
| **Running total** | | **417 (all of the 412; the inventory counted a few multi-statement texts as one)** | **364 of ~300** | **35** | **8** | all cases: 512 met, 0 not met |

On 19 December 2026 the cases of batches 1–9 passed in one full run (141 met); batches 10 and 11 were run on their own (29 and 10 met). After the C# of batches 10 and 11, every case file was run again on a slow link (about 1 second per round trip; the connection dropped once, so the rest ran one file at a time): 180 met, 0 not met. Batches 12 to 17 passed on their own on 21 December 2026 (43, 34, 17, 17, 29 and 22 met).

After batch 10 the scanner finds 266 of the original 412 statements still inline (it counts a few multi-statement texts differently from the table). `DbRepository.cs` has nothing movable left: its 51 remaining statements are the rule 8 list, the three unused methods and `GetChallansWithDetailsAsync` (kept under rule 2).

Deploy scripts are also copied as `.txt` to `C:\Users\hamxx\OneDrive\Desktop\SP_Optimization_Scripts` (run order = SQLMOVE number). That folder holds the deploy scripts only.

**Unused methods listed under rule 1: deleted on 21 December 2026 (owner's decision).** The interface members went with them; `BranchSql.cs` is deleted (its other members served only `Complaints`). The one-off check programs `Database/CombinedInvoice/CMB_35_repository_check` and `CMB_47_builder_check` (not in any solution) called `GetSharesAsync` / `IsCombinedAsync` and no longer compile.

| Batch | Method | Where | Why it is listed |
|---|---|---|---|
| 2 | `CheckBookingOwnershipAsync(bookingId, customerId, userId)` | `IDbRepository.cs`, `DbRepository.cs` | No caller in controllers, services or tests; the ownership checks in use are `IsBookingOwnedByDbAsync` and `IsCustomerOfBookingAsync`. |
| 3 | `GetCustomerQuotationsAsync(customerId, page, limit, status)` | `IDbRepository.cs`, `DbRepository.cs` | No caller (2 statements: count and page). |
| 3 | `GetCustomerAttendantsPaginatedDbAsync(customerId, page, limit)` | `IDbRepository.cs`, `DbRepository.cs` | No caller (2 statements: count and page); `GetCustomerAttendantsDbAsync` is the one in use. |
| 14 | `HasRowsAsync(bookingId)` | `IRentScheduleBookingRepository.cs`, `RentScheduleBookingRepository.cs` | No caller in controllers, services or tests (1 statement). |
| 17 | `GetSharesAsync(invoiceId)` | `ICombinedInvoiceRepository.cs`, `CombinedInvoiceRepository.cs` | No caller in the API, services or tests; only the one-off check programs `Database/CombinedInvoice/CMB_35_repository_check` and `CMB_47_builder_check` use it (1 statement). The PDFs read the shares through `WN_InvoiceBookings_GetByInvoice`. |
| 17 | `IsCombinedAsync(invoiceId)` | `ICombinedInvoiceRepository.cs`, `CombinedInvoiceRepository.cs` | Same: only `CMB_35_repository_check` calls it (1 statement). |
| 21 | `BranchSql.Complaints(branchColumn, locationIds)` | `BranchSql.cs` | No caller anywhere (a WHERE-text helper for complaints by branch; no statement of its own). |
| 29 | `DayPassSql.ExcludeAsync(c, alias)` (with `HasColumnAsync`, which only it uses now) | `DayPassSql.cs` | No caller anywhere (a WHERE-text helper; its probe is the only statement). |

**Waiting on rule 8 (their SQL depends on an "is the script installed" check), not moved yet:**
- `GetCustomerActiveSpacesDbAsync`: the room column check (`BookingRoomsRepository.HasRoomColumnsAsync`).
- `GetCustomerInvoicesDbAsync`: the `WN_InvoiceBookings` check (`InvoiceCoverageSql.HasViewAsync`).
- `GetPendingBookingsWithPaidFirstInvoiceDbAsync`: the combined-invoice view (`InvoiceCoverageSql.SourceAsync`). (Batch 4.)
- `GetBookingCancelCheckDbAsync`, `GetBookingPaidAmountsDbAsync`: `BookingPaidApplyAsync`. (Batch 4.)
- `GetBookingWhtAsync`: `WhtIdColumnAsync`. (Batch 4.)
- `GetBookingDetailSummaryDbAsync`: the room column check. (Batch 4.)
- `GetDueContactFollowUpsAsync`: the branch and category column checks (`BranchSql`). (Batch 4.)
- `GetQuotationSendWhtInvoiceAsync` (catches 207) and `GetInvoiceRevertStateDbAsync` (catches 207 / 208 / 2812). (Batch 4.) These catch "column missing", so `CREATE PROCEDURE` would fail on a database without the column. A missing *table* is fine, because a procedure still raises 208 when it runs.

- `GetHikDevicesAsync`: the machine location column check (`DeviceLocationSql.HasColumnAsync`). (Batch 5.)
- `GetHikAttendantContextsDbAsync`: the room column check (`HasRoomColumnsAsync`). (Batch 5.)

- `GetHikAccessOverviewDbAsync`, `GetHikAccessStatsDbAsync`, `GetHikAccessEventsDbAsync`, `GetHikExpiringDbAsync`, `GetHikAccessAnalyticsDbAsync`, `GetHikUserAnalyticsDbAsync`: the machine location column check (`DeviceLocationSql.HasColumnAsync`). (Batch 6.)
- `GetBookingChallansByBookingDetailDbAsync`: the combined-invoice view (`InvoiceCoverageSql.SourceAsync`). (Batch 6.)
- `GetDashboardOverviewDbAsync`, `GetDashboardOccupiedSpacesDbAsync` (`HasRoomLinesAsync`, `DashboardRoomsSql`), `GetDashboardSecurityCollectedDbAsync` (`InvoicesHaveLocationColumnAsync`), `GetNavBadgeItemsDbAsync` (`BranchSql`, machine location). (Batch 6.)

- `SetHikDeviceLocationDbAsync`: the machine location column check (`DeviceLocationSql.HasColumnAsync`). (Batch 7.)

- `InsertQuotationAsync` (its WHT update), `ConvertQuotationToBookingAsync` (`ConvertSyncSql` and the deposit step), `InsertBookingAsync` (its main update and the offer-cut total), `MarkAgreementEmailHeldDbAsync`, `SetBookingWhtAsync`: `WhtIdColumnAsync` / `COL_LENGTH`. (Batch 9.)
- `GenerateBookingMeetingRoomEntitlementsIfPrivateAsync`: its SQL names `SpaceTypeIdInt`, `DisplayName` and `CategoryCode`, which SAC400 does not have, so the procedure cannot be created there. (Batch 9.) **Finding:** the C# call in `QuotationService.cs` sits in `try { } catch { }`, so on SAC400 this step fails every time without a trace and no meeting-room entitlements are generated when a quotation converts. Live needs the same check; the fix is a decision for the owner, not part of this phase.

- `ReceptionRepository`: tours, meeting bookings, check-in / check-out and tour extras (its `COL_LENGTH` checks); `OfferSnapshotStore` (catches 207; the table name is chosen in C#); `BookingEmployeeRepository.GetHistoryAsync` and `AttendantAddedInfoRepository.GetAsync` (each source catches 207); `OneTimeDiscountRepository.GetBookingSummaryDbAsync` (`InvoiceCoverageSql.SourceAsync`). (Batch 10.)

With batch 6, every read of `DbRepository.cs` that needs no such check has moved. The rest of the file is writes (batch 7 on) and the rule 8 list above.

A procedure cannot name a column that may not exist on live. These move once the owner confirms which scripts are on live; then the fallback branch is deleted and the remaining SQL becomes one procedure.

- `RentScheduleInvoicing.FindInvoiceForPeriodAsync` (`InvoiceCoverageSql.SourceAsync`); `CombinedInvoicing`: `DatabaseProblemAsync` and the claim step (they check that CMB_67's procedure is installed), `ResolveHeadsAsync` (CMB_40's function, read only after `ScriptsReadyAsync` says it is there) and `ScriptsReadyAsync`. (Batch 11.)
- `DayPassRepository`: `IsInstalledAsync` (the DP_01 check) and the `WN_Bookings` insert in `CreateAsync`, which names `BookingKind`, a column DP_01 adds. (Batch 12.)
- `BookingEndRepository`: `GetTargetAsync`, `CustomerHasOtherActiveBookingAsync` and `GetBookingKindsAsync` (`BookingKind`, DP_01); `GetInvoicesAsync` (`InvoiceCoverageSql.SourceAsync`); the schedule deletes and the cut / undo row writes (the optional `TransferSettled`, `Paid*` and `OfferDiscount` columns, `HasTransferColumnsAsync` / `HasOfferColumnAsync`). `BookingRoomEndRepository`: `IsSetUpAsync`; `GetTargetAsync` (`BookingKind`); `GetInvoicesAsync`; `AdjustCombinedRowAsync` (`OfferDiscount`); the `RoomStatus` / `RoomEndDate` writes and `OtherLiveRoomSql` (MRQ_03 columns); the deposit request read by `BookingRoomEndId` (MRQ_52); `EndRoomAssignmentsAsync` (its `RemovedOn` check). (Batch 13.)
- `RentScheduleRepository`: `IsSetUpAsync`, `HasOfferColumnAsync`; `GetQuotationRowsAsync`, the row inserts of `ReplaceQuotationRowsAsync` and `CopyQuotationRowsAsync` (`OfferDiscount`, OFFER_02). `RentScheduleBookingRepository`: `TablesExistAsync`, `HasTransferColumnsAsync`; `GetRowsAsync`, `SaveRowsAsync`, `QuotationHasOfferRowsAsync`, the update of `RemoveOfferFromBookingRowsAsync` and `CopyQuotationScheduleToBookingAsync` (`OfferDiscount`, and `PaidRent` / `PaidServiceCharge` / `PaidTax` / `TransferCredit` / `TransferSettled` of TRF_02); `GetInvoicedPeriodsAsync` (`InvoiceCoverageSql.HasViewAsync`) and `FindLiveInvoiceForPeriodAsync` (`InvoiceCoverageSql.SourceAsync`); `ListBookingsAsync` (`BookingKind`, DP_01). (Batch 14.)
- `InvoiceContentRepository`: `GetInvoiceRefAsync` and `StampInvoiceAsync` (they name `WN_Invoices.InvoiceContentVersionId`, which INVC_01 adds; the C# turns 207 into "not set up"), `GetOneBillSwitchAsync` / `SetOneBillEnabledAsync` and `LocationColumnsAsync` (the optional `OneBill*` columns of `WN_Locations`). `QuotationApprovalRepository`: `IsSetUpAsync` and every statement naming the eight columns QAPR_01 adds to `WN_Quotations` (`GetInfoAsync`, `SetDiscountReasonAsync`, `MarkNotSubmittedAsync`, `SubmitAsync`, `DecideAsync`, `ListAsync`, `GetDueRemindersAsync`, `MarkRemindedAsync`, `CopyReasonToNewVersionAsync`). (Batch 15.)
- `QuotationRoomsRepository`: `IsSetUpAsync`, the `DiscountMode` update of `SaveAsync`, `GetDiscountModeAsync` (`WN_Quotations.DiscountMode`, MRQ_01). `BookingRoomsRepository`: `IsSetUpAsync`, `HasRoomColumnsAsync`, `IsMultiRoomAsync`, `IsMultiRoomDetailAsync`, `RoomsOfBookingsSql`, `IsMultiRoomQuotationAsync` (`WN_Bookings.DiscountMode`, `WN_BookingDetails.RoomStatus` / `RoomEndDate`, `WN_Quotations.DiscountMode`). `SpaceHoldCheck` (all three checks build their SQL for "`WN_BookingRooms` installed or not" and name `RoomEndDate`). `DiscountCapsRepository`: the reads and the update (optional `UpdatedBy` / `UpdatedAt`). `ListFilterRepository`: the two `OBJECT_DEFINITION` checks. `CustomerOpeningBalanceRepository.IsInstalledAsync`. `BookingEmployeeRepository.GetHistoryAsync` stays as listed in batch 10. (Batch 16.)
- `TransferRepository`: `IsPerSeatPricingReadyAsync`, `IsRedesignReadyAsync`, `RequestTableExistsAsync` (catalog checks); `ListTransferHistoryAsync` (built for "`WN_SpaceTransferRequests` installed or not"; names `WN_Bookings.TransferCreditBalance`, TR_01). `TransferCreditStore`: `IsAvailableAsync`; `GetBalanceAsync`, `ConsumeAsync`, `ReleaseAsync` (`TransferCreditBalance`); `SetRowCreditsAsync` (`WN_BookingSchedule.TransferCredit`, TRF_02). `MultiRoomInvoiceRepository`: `IsSetUpAsync`, `HasLineColumnAsync`, the table check of `GetRoomRowsAsync`; `IsMultiRoomAsync` (`WN_Bookings.DiscountMode`); `GetInvoiceRoomLinesAsync` (`WN_InvoiceLines.BookingDetailId`, MRQ_41). `CombinedInvoiceRepository`: `CatalogAsync`; `GetSettingsAsync`, `GetCandidatesAsync`, `GetPreviewRowsAsync` (built from the catalog: `KeepInvoicesSeparate`, the view, the room schedule, the resolver; `BookingKind`). `RoomTransferRepository`: `SetUpSql`; `RoomRowsSql` (`WN_BookingSchedule.TransferSettled`). (Batch 17.)
- `OnlinePaymentAlertService.LoadAsync` (names `WN_Invoices.LocationId`, which `Database/Invoicing/Add_LocationId_To_WN_Invoices.sql` adds; `DbRepository.InvoicesHaveLocationColumnAsync` guards the same column elsewhere). `SecurityDepositReportService.GetCustomerLookupAsync`: the fallback text it runs only when SEC_LOC_02's `WN_SecurityDeposit_CustomerLookupScoped` is missing (2812); it goes away with the fallback, it does not move. `AccessOfficerRepository.EmployeesAsync` (two texts, chosen by `BookingRoomsRepository.HasRoomColumnsAsync`). `DayPassSql`: `HasColumnAsync` (probe) and `IsDayPassAsync` (`BookingKind`, DP_01). `InvoiceCoverageSql.HasViewAsync` (probe). (Batch 18.)

Batch 30 (the day-pass booking row, moved and fixed):
- **Behaviour change, approved by the owner on 21 December 2026.** `DayPassRepository` step 3 ran `INSERT INTO dbo.WN_Bookings ... OUTPUT inserted.Id, inserted.IdGUID` without `INTO`. `WN_Bookings` has the enabled trigger `TR_WN_Bookings_Audit`, so SQL Server refused it (Msg 334) and every day-pass sale failed on SAC400. `WN_Bookings_InsertDayPass` writes the same row with `OUTPUT ... INTO` a table variable and returns the same two columns.
- The harness case compares the procedure with the C# text plus `INTO` (the C# text itself cannot run); the new ids are not compared, the snapshot compares the rows written. A rolled-back check confirmed one row is written, both ids come back and the audit trigger adds one audit row.
- Live: if live has the same trigger, day passes fail there too until SQLMOVE_30 and the new API are deployed.

Batch 29 (rule 8 lifted: the last statements):
- 12 procedures from 13 statements: `CombinedInvoicing` (the one-time discount count and the ledger heads), `OnlinePaymentAlertService.LoadAsync`, the issued notice in `RecurringBillingRun`, `AttendantAddedInfoRepository` (2 sources; the per-source 208 / 207 / 2812 catch stays), `DayPassSql.IsDayPassAsync`, `DiscountCapsRepository` (read and update), `QuotationRoomsRepository.SaveAsync` (discount mode), `OneTimeDiscountRepository` (booking facts through the CMB_02 view), `RoomTransferRepository.GetRoomScheduleRowsAsync`.
- Deleted (they only chose SQL text): the CMB_67 branches in `DatabaseProblemAsync` (the -1 "one waiting, no CMB_67" answer is gone) and the CMB_67 check before the claim loop in `BillAsync` (with the `ScalarAsync` helper, now unused); `DiscountCapsRepository.HasAuditColumnsAsync` and `SelectSql`; `InvoiceCoverageSql.cs` (its only caller now reads the view in the procedure); the column check in `IsDayPassAsync`; the security-deposit customer lookup's fallback text (a missing SEC_LOC_02 procedure now answers `LocationScopeUpdateMissingException`); `RoomTransferRepository.RoomRowsSql` and `LiveInvoice`.
- Rule 1: `DayPassSql.ExcludeAsync` has no caller: listed. Rule 2: `GetDiscountModeAsync` calls `WN_Quotations_GetDiscountMode` (SQLMOVE_25); the security-deposit lookup's text equals `WN_SecurityDeposit_CustomerLookupScoped` without locations; one case each. Rule 3: the discount caps (all, or one by id) are one procedure with an optional `@Id` and `OPTION (RECOMPILE)`, a case per variant. `WN_BookingRoomSchedule_GetRoomRows` (batch 13) has other columns, so the transfer rows got their own procedure.
- Not moved in this batch: the day-pass booking INSERT (`DayPassRepository`). It uses `OUTPUT` without `INTO` on `WN_Bookings`, which has the enabled trigger `TR_WN_Bookings_Audit`, so it fails with error 334 on SAC400 (checked with a 0-row insert). Moved and fixed in batch 30. The meeting-room entitlement batch stays deferred (its columns are missing on SAC400, so no procedure can be created from it).
- Left inline on purpose: the set-up checks that turn a feature on (22), the unused methods listed above, and the two commands that send several `EXEC` of an existing procedure in one round trip (`GetChallansWithDetailsAsync`, `GetBillingTermsAsync`).
- SAC400 has no one-time discounts, issued notices, day passes or room rent rows: the cases seed them (rolled back); a rolled-back check confirmed the seeds give real hits (counts only).

Batch 28 (rule 8 lifted: space-free check, transfer credit, transfer history):
- `SpaceHoldCheck` built one query from three "my periods" texts, and added a lock step when it ran inside a transaction. Three procedures (end, room end, extension); the first two take `@TakeLock` (1 inside a transaction: the same `UPDLOCK, HOLDLOCK` range is taken in the caller's transaction). Cases: both lock settings. `HasRoomsAsync` (the `WN_BookingRooms` check) is gone.
- `TransferCreditStore`: balance, consume, release and the row credit are procedures; `IsAvailableAsync` stays (billing applies transfer credit only after TRF_02). `RentScheduleBookingRepository.HasTransferColumnsAsync` had one caller left (`SetRowCreditsAsync`); it is deleted with its two fields.
- Consume returns the new movement's id; the two sides get different ids by nature, so that column is not compared; the snapshot shows the balance and the movement written (or not).
- Rule 3: `ListTransferHistoryAsync` built a WHERE from locations, from, to and a search, and ran a count and a page; `WN_BookingTransfers_GetHistory` returns the count, then the page, with optional parameters and `OPTION (RECOMPILE)` (as `WN_QuotationResponses_GetList`). 8 cases, one per variant. `RequestTableExistsAsync` is gone (the request columns are always read); `IsPerSeatPricingReadyAsync` / `IsRedesignReadyAsync` stay.
- Seeds (rolled back) schedule ends and room ends and put another booking on the space; a check run with the same seeds confirmed the procedures answer "taken" for them (names not printed).

Batch 27 (rule 8 lifted: 1Bill switch, offer snapshots, quotation rent table):
- `OfferSnapshotStore` built its SQL from the table name (`TableOf`). The rule bans procedures that build SQL from names, so each table it is called for has its own procedure: read and write for quotations, bookings and invoices (6), the two copies, and clear for bookings (the only table `ClearAsync` is called for; another table now throws `ArgumentOutOfRangeException`). 9 procedures from 5 statements. Its 207 / 208 / 2812 catch ("no offer", write skipped) stays as it was.
- `InvoiceContentRepository.GetOneBillSwitchAsync` read the OB_08 columns only when they existed; now always (`Available` is true; before OB_08 it answered from the biller setup). `SetOneBillEnabledAsync` keeps its column check: it answers `OneBillSwitchUnavailableException` ("Run OB_08 to switch 1Bill per location.").
- `RentScheduleRepository`: `OfferDiscount` (OFFER_02) is always read, inserted and copied. `HasOfferColumnAsync` stays: `QuotationService` applies offers to table quotations only after OFFER_02. `IsSetUpAsync` stays. The `Cols` const is gone.
- `WN_QuotationSchedule_InsertRow` takes money as DECIMAL(38, 20), rounded where it is stored, as batch 22.
- **Live:** OFFER_01 and `Database/OneBill/OB_08_onebill_switch.txt` (with the OB scripts before it) join the feature scripts that must run before the SQLMOVE scripts.
- SAC400 has no offer snapshots: the cases seed them (rolled back).

Batch 26 (rule 8 lifted: multi-room invoice lines, front desk):
- Rule 2: `MultiRoomInvoiceRepository.IsMultiRoomAsync` ran the same statement as `BookingRoomsRepository.IsMultiRoomAsync`; it calls `WN_Bookings_IsMultiRoom` (SQLMOVE_25), in the caller's transaction. Case: same rows over 5 bookings.
- Deleted (they only chose SQL text): the `WN_BookingRoomSchedule` table check in `GetRoomRowsAsync`, the `DiscountMode` column check in `IsMultiRoomAsync`, `HasLineColumnAsync` (and its two fields), `ReceptionRepository.BookingSelectAsync` and `InLocations`, and the tour-column choice in `GetToursForDayAsync` (before ROLE_01 it listed the inquiries created that day; now always the preferred date).
- Kept (they turn a feature on): `MultiRoomInvoiceRepository.IsSetUpAsync`, and `ReceptionRepository.HasCheckInColumnsAsync` / `HasTourColumnsAsync` (check-in answers 503 with `ReceptionNotSetUpException.UserMessage`; tour extras are not saved).
- **Live:** `Database/Users/ROLE_01_receptionist.txt` joins the feature scripts that must run before the SQLMOVE scripts (the front desk reads now name its columns).
- `SetCheckInAsync`, `SetCheckOutAsync` and `SaveTourExtrasAsync` read the rows changed: NOCOUNT OFF, and their cases compare the count.
- SAC400 has no tour dates, check-ins or room invoice lines: the cases seed them (rolled back).

Batch 25 (rule 8 lifted: multi-room facts, combined-invoice inputs, Access page employees):
- Installed forms: `WN_vw_InvoiceBookings` (CMB_02), `WN_BookingRoomSchedule` (MRQ stage 3), `WN_Invoice_ResolveAccounts` (CMB_40), `WN_Customers.KeepInvoicesSeparate`, `WN_BookingDetails.SpaceId` (MRQ_03), `WN_Quotations.DiscountMode`, `OfferDiscount` (OFFER_02). Deleted: `BookingRoomsRepository.HasRoomColumnsAsync` (its one caller, the Access page employees, now calls a procedure), the `DiscountMode` column check in `IsMultiRoomQuotationAsync`, `RoomsOfBookingsSql`, the `HasOfferColumnAsync` early return in `RemoveOfferFromRoomRowsAsync`, `AccessOfficerRepository.EmployeesSelect` and its two texts, and `CombinedInvoiceRepository`'s catalog record, `SwitchSql`, `RunningSql` and `CandidatesSql`.
- `CombinedInvoiceRepository.IsSetUpAsync` (gates combined invoicing) keeps a set-up check: the four objects its old catalog called "set up" (share table, view, line booking, keep separate); a yes is kept, a no is re-checked every minute, as `BookingRoomsRepository.IsSetUpAsync`. The catalog's other two entries (room schedule, resolver) only chose SQL text.
- `GetCandidatesAsync` and `GetPreviewRowsAsync` shared one C# template with different columns, joins and filters: two procedures (each a single query, no variants inside, so no RECOMPILE). The procedure texts and the cases' old SQL are both generated from the C# strings (`gen25.js`), so the comparison checks the move itself.
- `GetSettingsAsync`: the C# left out the customer check for a blank code; the procedure does the same with `NULLIF(@Code, N'')` (cases: code, unknown code, NULL, '').
- SAC400 has no multi-room bookings, room rent rows or "keep separate" customers: the cases seed them (rolled back).
- `GetSharesAsync` / `IsCombinedAsync` (unused, batch 17) keep their inline SQL until the deletion decision; their "share table installed" check is gone.

Batch 24 (employee history, quotation approval):
- `GetHistoryAsync` sent 8 statements, one per source (people, machine ids, requests, 4 kinds of audit rows, cards). One procedure, `WN_BookingEmployees_GetHistory`, returns them as 8 result sets in the same order; the C# reads them in turn. The `PeopleOfBooking` / `DetailsOfBooking` consts are written out in each statement, as the C# did. A missing source (SQL error 208 / 207) was skipped on its own; now it and the sources after it are skipped (every source is on SAC400 and live). A missing procedure (2812) is an error, as in every batch.
- Rule 3: `ListAsync` built its WHERE from the manager, "pending only" and the caller's locations; `WN_Quotations_ListApprovals` takes `@M`, `@PendingOnly` and `@Locs` (NULL = every location, '-1' = none) with `OPTION (RECOMPILE)`; 7 cases, one per variant. `GetDueRemindersAsync` shares the column list but not the filter or order: its own procedure. `GetInfoAsync` (one row) has no RECOMPILE.
- `MarkNotSubmittedAsync`, `SubmitAsync` and `DecideAsync` read the rows changed: those procedures keep NOCOUNT OFF and their cases compare the count. `DecideAsync` already took the decision ('Approved' / 'SentBack') as a parameter: one procedure.
- `QuotationApprovalRepository.IsSetUpAsync` (the QAPR_01 check that turns the feature on) stays.

Batch 23 (rule 8 lifted, End booking and End room):
- Both repositories now always use the installed forms: `BookingKind` (DP_01), `WN_vw_InvoiceBookings` (CMB_02), the TRF_02 transfer columns, `OfferDiscount` (OFFER_02) and `WN_BookingAttendants.RemovedOn`. Their `HasTransferColumnsAsync` / `HasOfferColumnAsync` / `InvoiceCoverageSql` calls, the `LiveInvoice` const, the `RemovedOn` column check (one inline probe text) and its two fields are gone; the `ofr` flag no longer runs through the room-row helpers. `BookingRoomEndRepository.IsSetUpAsync` (the feature's set-up check) stays.
- Rule 4: the DELETE of un-invoiced rows in `ApplyStopAsync` and `DeleteScheduleRowsAsync` is one procedure, `WN_BookingSchedule_DeleteUninvoicedRows`; it returns the count, which `ApplyStopAsync` does not read (its case compares with that count added to the old text).
- Rule 5: `WN_BookingSchedule_RestoreRow` (undo of End booking) and `WN_BookingSchedule_AdjustCombinedRow` (the combined row of a multi-room booking) already did "update, then insert"; both take `UPDLOCK, HOLDLOCK`. Cases: row exists (open, invoiced, transfer-settled; add and take off) and row is new.
- Rule 2: End booking's and End room's invoice lists differ by two columns, so each has its own procedure.
- `BookingRoomEndRepository.OtherLiveRoomSql` (a public const) became `WN_BookingDetails_HasOtherLiveRoom`.
- The procedure count passes the ~300 estimate here (302); about 75 statements are left.

Batch 22 (rule 8 lifted, a booking's rent table):
- `RentScheduleBookingRepository` reads the TRF_02 transfer columns and OFFER_02's `OfferDiscount` always, invoices through `WN_vw_InvoiceBookings` (CMB_02), and leaves day passes out of the rent-table list (DP_01). Its calls to `HasTransferColumnsAsync`, `RentScheduleRepository.HasOfferColumnAsync`, `InvoiceCoverageSql` and `DayPassSql.HasColumnAsync` are gone; the probes stay for the files that still use them (`BookingEndRepository`, `BookingRoomEndRepository`, `BookingRoomsRepository`, `TransferCreditStore`, `RentScheduleRepository`). `TablesExistAsync` (the CQ_01 set-up check behind `IsSetUpAsync`) stays.
- Rule 4: `RentScheduleInvoicing.FindInvoiceForPeriodAsync` ran the same statement as `FindLiveInvoiceForPeriodAsync`; both call `dbo.WN_Invoices_FindLiveForPeriod`.
- Rule 5: `SaveRowsAsync` already did "update, then insert when the row is not there"; `dbo.WN_BookingSchedule_SaveRow` takes `UPDLOCK, HOLDLOCK` on the UPDATE. Cases: rows that exist (open, invoiced, transfer-settled; the last two stay untouched) and rows that are new.
- Money parameters are `DECIMAL(38, 20)` (`MonthFraction` is `DECIMAL(9, 6)` and the C# sends it unrounded), so values are rounded only where they are stored, as before.
- The `LiveInvoice` const is gone; its rule (`ISNULL(StatusId, 0) NOT IN (5, 40, 86)`) is written into the procedures.
- Not moved: `GetBillingTermsAsync` (several `EXEC dbo.WN_GetBookingInvoiceDetails` in one command, already a procedure), `HasRowsAsync` (unused, batch 14).

Batch 21 (rule 8 lifted, `DbRepository.cs` part 3, dashboard and sidebar badges):
- The four procedures are written by a script from the C# text itself (installed branch of `DashboardRoomsSql`, `BranchSql` and `DeviceLocationSql`), so no statement was retyped; the harness cuts its old side from the same files.
- Id lists the C# wrote into the text (locations, tour-inquiry branches, paid / void / open status ids) are comma `VARCHAR(MAX)` parameters read into table variables; NULL `@Locs` / `@BranchLocs` = every location, "-1" = none, as before.
- `OPTION (RECOMPILE)` on the overview's space and invoice loads, the occupied-spaces list and the security-collected list (location variants). None on the sidebar badges: every open admin tab polls them every 60 seconds.
- Gone from the C#: `HasRoomLinesAsync` and `InvoicesHaveLocationColumnAsync` (two inline probe texts), the `DashboardLiveBookingStatuses` / `DashboardClosedBookingStatuses` consts (their rule is a comment and lives in the procedures), `DashboardRoomsSql.cs`, the tour-inquiry filters and column checks of `BranchSql`, and `DeviceLocationSql`'s three filter helpers. `DeviceLocationSql.HasColumnAsync` stays for saving a machine's location (batch 20).
- Unused (rule 1, not deleted): `BranchSql.Complaints`, which nothing calls.
- The harness ignores the row counts of the overview and the badges: the old text's table-variable inserts report counts that the procedure's NOCOUNT hides, and the C# reads rows only.
- `DbRepository.cs` now has no "installed or not" text left; the remaining inline SQL there is the deferred meeting-room entitlement method and the unused methods.

Batch 20 (rule 8 lifted, `DbRepository.cs` part 2, door devices):
- `DeviceLocationSql.Filter` / `DeviceIdIn` / `MemberIn` became one optional `@Locs` parameter (NULL = every location; a comma list, "-1" = none). A machine without a location is seen by everyone, as before; scans, grants and members follow their machine. The C# helper `LocsValue` builds the list the same way the old text did.
- The denied-code fallback (`HikDeniedFallbackSql`: 9, 23, 39, 76, 112) is written into the four procedures that used it.
- `SetHikDeviceLocationDbAsync` keeps its `DeviceLocationSql.HasColumnAsync` check: when it returns false the controller tells the user to run the column script (a feature gate with a message, like `CustomerOptionReadyAsync`). The procedure keeps NOCOUNT off, since the C# reads the row count.
- `GetBookingChallansByBookingDetailDbAsync` reads invoices through `WN_vw_InvoiceBookings` (CMB_02); no `InvoiceCoverageSql.SourceAsync` call is left in `DbRepository.cs`.
- The old texts order some lists by a value that ties (open suspensions by `SuspendedAt`, the top-10 users and doors by count, hourly counts with no ORDER BY), so their order among ties is not fixed today either. The harness compares those as unordered sets, and the top-10 case uses a range with no tie at row 10. The procedures keep the same ORDER BY.
- The dashboard and nav-badge statements followed in batch 21.

Batch 19 (rule 8 lifted, `DbRepository.cs` part 1):
- The owner decided on 21 December 2026: none of the feature scripts is on live yet, and live gets every one of them (DP_01, MRQ_*, CMB_*, TRF_02, TR_01, OFFER_02, INVC_01, QAPR_01, SEC_LOC_02, AGR_04, BR_01, INQ_01, the `WN_Invoices.LocationId` script) before this API version. So each "installed or not" choice keeps only its installed text, and that text becomes a procedure. Live deploy order: the feature scripts, then SQLMOVE_01..N, then the API.
- All 82 objects and columns the C# probes for, and the 6 probed procedure parameters, exist on SAC400 (checked 21 December 2026), so the harness compares the installed text, which is what the C# runs there today.
- Gone from the C#: `WhtIdColumnAsync` (the WHT id column is `WHTaxId` on both tables), `BookingPaidApplyAsync` and its two APPLY texts (the share-aware one is in `WN_Bookings_GetCancelCheck` / `_GetPaidAmounts`), `ConvertSyncSql` / `ConvertSyncSqlFor` (`WN_Bookings_SyncFromQuotation`, `@MultiRoom`), the `HeldEmailOutboxId` and `KeepInvoicesSeparate` checks. Probes that gate a whole feature and give the user a message (`CustomerOptionReadyAsync`, the `IsSetUpAsync` family) stay as they are.
- The two dynamic SET lists (`InsertQuotationAsync`, `InsertBookingAsync`) became one procedure each: a NULL parameter leaves its column as it is (`CASE WHEN @p IS NULL THEN col ELSE @p END`). The audit triggers log whole rows, so the audit rows are the same; the cases compare them.
- Decimal parameters the C# computes are `DECIMAL(28, 10)`, so a value such as a percentage discount reaches the arithmetic unrounded and is rounded only where it is stored, as before (a cut of 1000.005 and a deposit of 90000.125 are among the cases).
- `GetCustomerInvoicesDbAsync` now makes one call: result 1 the total, result 2 the page (as `WN_QuotationResponses_GetList`).
- Not moved: `GenerateBookingMeetingRoomEntitlementsIfPrivateAsync` (names columns SAC400 does not have; the owner deferred the fix), `GetSpaceConfigPriceAsync` (already `EXEC dbo.WN_Challans_GetFullByBooking`), the three unused methods.

Batch 18 (final sweep):
- The scanner (string literals that start with a SQL keyword) was run again over `WorkNest.API`, `WorkNest.Application`, `WorkNest.Infrastructure`, `WorkNest.Domain` and `WorkNest.Common`, together with a search for every `new SqlCommand(...)` / `CommandText` whose text is not a procedure name (the scanner misses SQL kept in a variable). No Dapper, `SqlDataAdapter` or EF raw SQL is used.
- The files no batch had covered hold nothing movable: the statements above are rule 8. The scanner's hits in `CeoDashboardService`, `BookingService`, `DomainValidators`, `ReverseProxyConfig` and `AdminInvoiceContentController` are English messages that start with "with", "Select" or "Create", not SQL.
- What stays inline on purpose (not counted as statements to move): `SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;` on the connection (a SET inside a procedure ends with it), and calls of the system procedures `sp_getapplock` / `sp_releaseapplock`. `RentScheduleBookingRepository` sends several `EXEC dbo.WN_GetBookingInvoiceDetails` in one command (already a procedure).
- Phase 4 therefore stops at 273 of the 412 statements. The other 139 are the rule 8 list in this section (the 6 unused methods are already counted in the 273). They move once the owner confirms which feature scripts (DP_01, MRQ_*, CMB_*, TRF_02, TR_01, OFFER_02, INVC_01, QAPR_01, SEC_LOC_02, the WN_Invoices.LocationId script) are on live: each "installed or not" branch is then deleted and the remaining text becomes one procedure, harness first, as in batches 1–17.

Batch 17 checked against the rules:
- Rule 1: `CombinedInvoiceRepository.GetSharesAsync` and `IsCombinedAsync` have no caller outside two one-off check programs under `Database/CombinedInvoice`: listed above, not moved. Every method moved has a caller (`TransferService`, `InvoiceController.RentSchedule`, `BookingScheduleService`, `RentScheduleInvoicing`, `CombinedInvoicing`, `CombinedInvoicePreviewer`); `MeetingRoomIdsAsync` serves `IsMeetingRoomAsync` and `GetAvailableTargetSpacesAsync`.
- Rule 2: SAC400 has no procedure that returns the same rows. `WN_BookingRoomSchedule_GetRoomRows` (batch 13) reads one room, with `Id` and without `BookingDetailId`; `WN_InvoiceBookings_GetByInvoice` (CMB_45) has other columns and builds the room names.
- Rule 3: `ListTransferRequestsAsync` built one query from `pendingOnly`, the requester and the locations: one procedure, `WN_SpaceTransferRequests_GetList`, with optional parameters and `OPTION (RECOMPILE)`, a case per variant (6). `GetTransferRequestAsync` (one row by id) stays its own procedure, without RECOMPILE. The `RequestSelect` constant is gone from the C#.
- Rule 4: no two methods run the same statement. `SwitchSql` is also inside `GetSettingsAsync`, but there it is part of a query built from the catalog (rule 8).
- Rule 5: `InsertTransferRequestAsync` is "insert unless one is pending", not "update, else insert": moved as it is, with its `UPDLOCK, HOLDLOCK` check (a case where a request waits and one where none does).
- `SendBackTransferRequestAsync` reads the row count, so `WN_SpaceTransferRequests_SendBack` leaves `SET NOCOUNT` off and its case compares rows affected. `WN_SpaceTransferRequests` and `WN_TransferCreditMovements` are new tables (no script in the repository adds columns to them), so their statements moved; SAC400 has no rows in them or in the room schedule: the cases seed them.

Batch 16 checked against the rules:
- Rule 1: every method moved has a caller (`GwnService`, `GwnController`, `UnifiController`, `QuotationService`, `TransferService`, `DbRepository`, `CustomerOpeningBalanceService`, `ListFilterService`, `CustomerController`, `DiscountCapsController`).
- Rule 2: `DiscountCapsRepository`, `OffersRepository` and `ServiceSwitchRepository` each set the audit identity with the same statement (the scanner missed all three: they start with `SET`). `WN_SessionContext_Set` (SQLMOVE_01) with `@UserIdOrGuid = NULL` does the same; one harness case compares the session values, their types and the two SET options. `SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;` stay on the connection in the same command (a SET inside a procedure ends with it). `WN_Locations_GetActive` was not reused for the discount-cap locations (other columns, other filter, ordered by name).
- Rule 3: `GetActionsAsync`, `CountAllCustomersAsync` and `GetCustomersWithActiveBookingsAsync` already had optional filters in one query: their procedures add `OPTION (RECOMPILE)`, with a case per variant. No procedures were saved (each was one statement).
- Rule 4: no two methods run the same statement, apart from the audit identity (rule 2).
- Rule 5: `SetAliasAsync` did "update, else insert": `WN_GWN_ClientAliases_Set` adds `WITH (UPDLOCK, HOLDLOCK)`, as `WN_EmailSenders_Save` did in batch 10, with an "alias exists" and an "alias new" case. As there, no transaction was added around it, so the lock lasts for the UPDATE only: two first saves of one MAC at the same moment can still meet the primary key, as before.
- `IsHeldAsExtraRoomAsync` reads the function `dbo.WN_BookingRooms`: a procedure that names a missing function is still created (checked on SAC400 in a rolled-back transaction), and the C# calls it only after its set-up check. The room schedule's `OfferDiscount` is part of MRQ_03's table, so the offer removal of room rows moved (the C# keeps its `HasOfferColumnAsync` guard).
- SAC400 has no Grandstream aliases or actions, room schedule rows, opening entries or extra rooms: the cases seed them inside each side's transaction.

Batch 15 checked against the rules:
- Rule 1: all 14 methods moved have callers (`InvoiceContentService`, `InvoiceContentResolver`, `InvoiceContentFields`, `AdminInvoiceContentController`, `QuotationApprovalService`, `QuotationService`).
- Rule 2: SAC400 has no procedure that returns the same rows (the location procedures return every column, not only `Address`; nothing else reads the content or history tables).
- Rule 3: the four version reads share one column list but are fixed single-row or single-location lookups, not a query the C# builds; `GetPublishedAsync`, `GetVersionAsync` and `GetVersionByNoAsync` run for every invoice PDF. They stay four procedures, without RECOMPILE.
- Rule 4: no two methods run the same statement.
- Rule 5: `SaveDraftAsync` already did "update the draft, else insert it": `WN_InvoiceContentVersions_SaveDraft` adds `WITH (UPDLOCK, HOLDLOCK)` to its UPDATE, with a case where the draft exists and one where it is new (plus the JSON check failing). Effect: two first saves of one location at the same moment now run one after the other (the second updates the first's draft, as two saves of an existing draft always did) instead of one failing on `UX_WN_InvoiceContentVersions_Draft` with "Someone else saved a draft". `EnsureSeedAsync` is insert-only (it never updates): moved as it is.
- `EnsureSeedAsync` and `DeleteDraftAsync` read `ExecuteNonQuery`'s count, so their procedures leave `SET NOCOUNT` off. The `SET XACT_ABORT ON` of the save and publish statements now lives inside the procedures (it only has to last for their own transaction). The C#'s 2812 (procedure missing) already maps to "not set up", so these procedures must be deployed before this API version.
- The harness got a `noTransaction` option: the publish with no draft opens and rolls back its own transaction, which inside the harness's transaction would raise 266 in a procedure (the API's call has no outer transaction). That case runs without it, only on locations with no draft, and the state check proves nothing changed.

Batch 14 checked against the rules:
- Rule 1: `RentScheduleBookingRepository.HasRowsAsync` has no caller (only its interface declares it): listed above, not moved. Every other method moved has a caller (`BookingScheduleService`, `QuotationService`, `RentScheduleInvoicing`, `CombinedInvoicing`, `DbRepository`).
- Rule 2: SAC400 has no procedure that returns the same rows (the procedures that touch these tables are the large transfer and customer-change procedures; `WN_Offers_GetList` and `WN_Quotations_Insert` only mention an inactive status).
- Rule 3: `ListChangesAsync` built one query from `pendingOnly`, the manager and the manager's locations: one procedure, `WN_BookingScheduleChanges_GetList`, with optional parameters and `OPTION (RECOMPILE)`, a harness case per variant (6). The locations go as `"1,2,3"` text (NULL = none), no longer built into the SQL. The two single-row reads of the same select (`GetPendingChangeAsync`, `GetChangeAsync`) stay their own procedures, without RECOMPILE.
- Rule 4: `DecideChangeAsync` is one method for both decisions (the status is already a parameter); nothing else repeats a statement.
- Rule 5: `InsertChangeAsync` already checks under `UPDLOCK, HOLDLOCK` and inserts only when no request is pending (it never updates): moved as it is, with a case where a request is pending (NULL, nothing written) and one where none is.
- `MarkRowsInvoicedAsync` built the row numbers into the SQL; they now go as `"1,2,3"` text (`STRING_SPLIT`), the count of rows marked is returned as before. `DecideChangeAsync` reads `ExecuteNonQuery`'s count, so `WN_BookingScheduleChanges_Decide` leaves `SET NOCOUNT` off and its case compares the count. `ChangeSelect` is no longer used and was removed.
- SAC400 has no change requests: the cases seed six (fixed ids, on real bookings and users, one at location 2) inside each side's transaction.

Batch 13 checked against the rules:
- Rule 1: every public method of both repositories has a caller (`BookingEndService`, `BookingRoomEndService` and the services that read the end dates and booking kinds).
- Rule 2: SAC400 has no procedure that returns the same rows (the procedures that touch these tables are the large transfer, customer-change and deposit procedures).
- Rule 3: `BookingRoomEndRepository.ReadEndsAsync` built one query with three WHERE variants (by id, by booking, due today): one procedure, `WN_BookingRoomEnds_Get`, with optional parameters and `OPTION (RECOMPILE)`, a harness case per variant. `ReplaceRoomRowAsync` added `InvoiceId = NULL` for the undo: one procedure, `WN_BookingRoomSchedule_ReplaceRow`, with `@ClearInvoice` choosing between the two exact UPDATEs, a case per variant.
- Rule 4: the end-booking and end-room statements that look alike (save / read the invoice result, supersede, cancel, mark done) write different tables, so they stay separate procedures (a procedure that takes the table name would break the rules).
- `LockBookingSql` (a public constant used only inside the repository) became `WN_Bookings_LockById`; the lock is still held to the end of the caller's transaction.
- SAC400 has no room ends, room schedule rows or scheduled booking ends, and no booking with two rooms: the cases seed sample rows inside each side's transaction (on real bookings, booking details and invoices). The duplicate-insert cases fail on the same unique index on both sides, and the check-constraint cases with the same error.

Batch 12 checked against the rules:
- Rule 1: all 19 public methods have callers (`DayPassService`, `BookingEmployeeService`).
- Rule 2: the audit identity of a sale and of a cancel reuses `WN_Audit_SetSessionContext` (`@SourceApp = N'DayPass'`); the old text set `AppUserEmail` to NULL when there was no e-mail, the procedure leaves it unset, and both read NULL on the fresh connection (the case compares the values and their types). `SET XACT_ABORT ON` stays on the connection in the same command, because it must last for the whole C# transaction. No other existing procedure returns the same columns (searched SAC400 for each statement).
- Rule 3: `ListAsync` built one query from up to six optional filters and ran it twice, as the page and as the totals: one procedure, `WN_DayPasses_GetList`, returns both result sets, with `OPTION (RECOMPILE)` on each query; 15 harness cases, one per filter variant. The allowed locations go as `"1,2,3"` text (`"-1"` = none), no longer built into the SQL. `GetAsync`'s single-pass read stays its own procedure, without RECOMPILE.
- Rule 4: the two customer reads differ (columns, and the sale's read takes locks inside its transaction): two procedures.
- SAC400 has no day passes, so the cases insert five sample passes and their history (fixed ids, on real bookings, invoices and receipts) inside each side's transaction (the harness's new `seed` option); a check run confirmed the list, status, access-due and history cases see those rows.
- The text parameters of the inserts are `NVARCHAR(4000)`, so a value too long for its column still fails at the column, as before; money is `DECIMAL(18,2)` and the tax percent `DECIMAL(9,4)`, the columns' own types.

Batch 11 checked against the rules:
- Rule 1: all 9 methods have callers. The scanner's hit at `InvoiceController.cs:1886` is a message text ("Select a WHT rate ..."), not SQL.
- Rule 2: `WN_Invoices_GetApprovalStatus` (returns the status, not the number) and `WN_Invoices_GetBalanceAndType` (by public id, returns a balance) were checked and not reused.
- Rule 4: `RentScheduleInvoicing` and `CombinedInvoicing` send the same "pending approval" UPDATE and the same "invoice number exists" count: one procedure each, `WN_Invoices_SetPendingApproval` and `WN_Invoices_NumberExists`.
- The writes still run in the caller's transaction. `CombinedInvoicing.ExecAsync` had one caller left and became `ExecProcAsync` (with `ScalarProcAsync` beside it); `ScalarAsync` stays for the rule 8 check.
- The one-time-discount count keeps its `IF OBJECT_ID` check inside `WN_OneTimeDiscounts_CountAppliedToInvoice`, so a database without the table still answers 0.

Batch 10 checked against the rules:
- Rule 1: all 20 methods have callers.
- Rule 2: three existing procedures reused, each proved by a harness case: `WN_SessionContext_Set` (SQLMOVE_01) for `CustomInvoiceRepository`'s audit identity, `WN_Users_GetIdByEmail` for `OffersRepository.ResolveUserIdAsync`, and `WN_Audit_SetSessionContext` for the audit identity of `BookingCustomerChangeRepository` and `CustomerOpeningBalanceRepository`. Those two set `AppUserEmail` to NULL when no e-mail is given where the procedure leaves it unset; on the fresh connection they use, both read NULL (the case compares the values and their types). `WN_BookingStatuses_GetList` was not reused (it returns the codes too).
- Rule 3: `EmailSenderRepository` read all senders and, after a save, one sender with the same SELECT: one procedure, `WN_EmailSenders_Get` (`@TypeKey` NULL = all), with `OPTION (RECOMPILE)`. The two front-desk lists with an optional location filter also got `OPTION (RECOMPILE)`.
- Rule 4: `SecurityDepositAdjustmentRepository` and `BookingEmployeeRepository.SetPersonEmailAsync` set the same audit identity from a user id: one procedure, `WN_SessionContext_SetForUser`, which `WN_Persons_SetEmailIfFree` calls. (No procedure saved: it is shared instead of copied.) The sales-manager and CEO dashboards read booking-status ids with different SQL (an INT cast and NOLOCK in one, the TINYINT ordered by id in the other), so they stay two procedures.
- Rule 5: `WN_EmailSenders_Save` (the C# already did "update, else insert") now takes `UPDLOCK, HOLDLOCK`; "row exists" and "row is new" cases.
- `BillingSettingsRepository.SetAsync` sent `SET XACT_ABORT ON; BEGIN TRAN; ...` as text: it is now `WN_BillingSettings_Set`, where `XACT_ABORT` ends with the procedure instead of staying on the connection. (The scanner misses statements that start with `SET`; this one was found by reading the file.)
- Lists that were built into the SQL text are now parameters: id lists as comma-separated text, the custom-invoice customer pairs as JSON, status codes as a JSON array cut to 50 characters each, as their old parameters were. `CustomInvoiceRepository.QueryTextAsync` had no caller left and was removed.
- Not movable: `CustomInvoiceRepository` keeps `SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;` on its connection (SET options made inside a procedure end with it).

Batch 9 checked against the rules:
- Rule 1: all 10 methods have callers.
- Rule 2: `WN_SpaceConfig_Delete` uses `GETDATE()` where the C# uses `GETUTCDATE()`, and `WN_LeaseTemplates_Publish` uses `SYSDATETIME()` and `@Name NVARCHAR(100)` where the C# uses `SYSUTCDATETIME()` and an unlimited name: neither reused.
- Rule 5: `WN_NAV_BadgeReads_Save` (the C# already did "update, else insert") now takes `UPDLOCK, HOLDLOCK`; it has a "row exists" and a "row is new" case.
- `InsertBookingAsync`'s pending challan record (read the total, check for a record, read the invoice, insert) is one procedure, `WN_Payments_EnsureBookingChallanRecord`, still called after the booking commits and still inside the C# try/catch that logs a failure. The harness compares it against the C# statements with the C# checks between them written in T-SQL.
- `WN_NAV_BadgeReads_EnsureTable` runs `CREATE TABLE`. Before the execute-only login (section 0), the table must exist on live, or that procedure needs `EXECUTE AS OWNER`.
- Audit triggers on `WN_Agreements`, `WN_Bookings`, `WN_Challans`, `WN_Payments`, `WN_SpaceConfig` and `WN_Spaces` are enabled; their rows are part of the snapshots.

Batch 8 checked against the rules:
- Rule 1: all 6 methods have callers.
- Rule 2: `WN_Roles_GetList` / `WN_Roles_GetAll` already add the network engineer role, but with `SYSDATETIME()` and without re-activating an inactive one; the C# step uses `SYSUTCDATETIME()` and re-activates, so it got `WN_Roles_EnsureNetworkEngineer`.
- Rule 4: `SyncUserAsync` sends the same "fill defaults" UPDATE twice (SET order swapped), and `DeleteUserAsync` / `SetUserStatusAsync` send the same "clear manager of reports" UPDATE: one procedure each (`WN_Users_FillDefaults`, `WN_Users_ClearManagerOfReports`), proved against both texts.
- `SetUserLocationsAsync` runs 6 statements (lock, delete, one insert per location, three manager clean-ups) in one transaction: they became one procedure, `WN_UserLocations_Set`, called inside the C# transaction. Its per-location inserts became one set-based insert (`WN_UserLocations` has no identity column, so the rows written are the same). The C# lock `SELECT` returned a value nobody read; the procedure takes the same lock into a variable.
- Audit triggers on `WN_Users`, `WN_Persons` and `WN_Roles` are enabled on SAC400; their `WN_AuditLog` rows are part of every snapshot. Paths SAC400 has no data for (empty user name or role, inactive or missing role 20) are set up inside each side's rolled-back transaction.

Batch 7 checked against the rules:
- Rule 1: all 10 methods have callers.
- Rule 2: `WN_HIK_Sync_FpVault_Save` writes the same rows but has no "table installed" check: on a database without `WN_HIK_FpVault` it would fail where the C# skips today. Not reused; `WN_HIK_FpVault_Save` keeps the check.
- Rule 5: five upserts (`WN_MobileAccessVerifications_Upsert`, `WN_HIK_Users_SaveCnic`, `WN_HIK_FpVault_Save`, `WN_UNIFI_SsidDevices_Upsert`, `WN_UNIFI_Settings_Set`) are `UPDATE ... WITH (UPDLOCK, HOLDLOCK)` then `IF @@ROWCOUNT = 0 INSERT`. Two of them replace a one-row `MERGE`. Each has a "row exists" and a "row is new" case. `WN_UNIFI_SsidDevices` is empty on SAC400, so its "row exists" case inserts the row first inside the same rolled-back transaction.
- Rows affected: only `DeleteUnifiHistoryOlderThanDbAsync` returns the count, so `WN_UNIFI_History_DeleteOlderThan` leaves `SET NOCOUNT` off and the harness compares the count. The others ignore it (`compareRowsAffected: false`).
- Audit triggers: `TR_WN_HIK_Users_Audit` and `TR_WN_HIK_FpVault_Audit` are **disabled on SAC400**. The cases for those tables enable them inside each side's rolled-back transaction and compare the `WN_AuditLog` rows written; afterwards both are still disabled. If they are enabled on live, the old `MERGE` and the new update-else-insert write the same audit row (one `U` or one `I`).

Batch 6 checked against the rules:
- Rule 1: all 10 candidate methods have callers; 7 wait on rule 8 (above).
- Rule 2: `GetChallansWithDetailsAsync` already runs `dbo.WN_Challans_GetFullByBooking` (one `EXEC` per booking, 100 per round trip), so it gets no new procedure. `WN_AccessCards_GetList` is not reused for the location list: no location filter, `@Search` 100 instead of 255, and no `'Customer'` name fallback.
- Rule 3: `WN_AccessCards_GetListInLocations` (optional booking, customer, space, status and search filters) has `OPTION (RECOMPILE)`; the harness has one case per filter kind, plus the empty location list.
- `WN_NAV_BadgeReads_GetByUser` keeps the `IF OBJECT_ID` check, so a database without the table still returns no result set.
- The private helper `SecLocInList` had no caller left and was removed.

Batch 5 checked against the rules:
- Rule 1: all 15 methods have callers.
- Rule 2: five look-alikes exist and none matches. `WN_HIK_DevCache_GetSnapshots` has no machine join and skips empty caches. `WN_HIK_PendingOps_GetGrantDeviceIds` keeps only op `'grant'`. `WN_HIK_Employee_NextNumber` returns the next number and ignores numbers under 1000. `WN_HIK_Sync_UserMeta_Get` has another filter. `WN_HIK_Sync_Devices_Get` has other columns and order.
- Rule 3: `GetHikDeviceSnapshotsAsync` builds each of its two queries with and without a location filter; each query is one procedure with `@Location` (NULL = all machines) and `OPTION (RECOMPILE)`, one harness case per variant. `WN_HIK_Users_GetStaff` (optional `@Emp`) also has `OPTION (RECOMPILE)`.
- Rule 4: no two methods share a statement. Rule 5: reads only.
- `WN_HIK_PendingOps` is empty on SAC400, so its two cases compare empty results only.

Batch 3 checked against the rules:
- Rule 2: `WN_LeaseTemplates_GetActiveByName` already exists but is not reused. Its `CreatedByName` is `u.Email` rather than `ISNULL(u.Name, u.Email)`, and its `@Name` is `NVARCHAR(100)`. The new procedure is `WN_LeaseTemplates_GetActive`.
- Rule 3: the two lists with optional or "any of" filters (`WN_Agreements_GetAwaitingSignature`, `WN_BookingAttendants_FindCandidates`) have `OPTION (RECOMPILE)`.
- Rule 4: the two signature-stats reads differ (newest per agreement vs. every row), so they stay separate.
- Rule 5: reads only.

Batch 2 checked against the rules:
- Rule 2: `WN_BillingPeriods_GetList` has no `IsActive` column and no `Id` tie-break, and `WN_Users_GetHistory` uses inner joins and a different `RoomPrice`. Neither matches, so both got new procedures.
- Rule 3: these are single-row checks, or lists without optional filters, so no `RECOMPILE`.
- Rule 4: no two methods run the same SQL.
- Rule 5: no "check, then update or insert" methods (reads only).
- Id lists that the C# sent as one parameter per id (`@U0…`, `@SecLoc0…`) now go as one comma-separated string.

Batch 1 was built before these rules were written; checked against them afterwards:
- Rule 1: all 10 methods have callers.
- Rule 2: no existing procedure returns the same columns.
- Rule 3: one procedure each for offering types (6 query variants), responses list (count and page) and activities (4 variants).
- Rule 4: one insert for Accept and Decline; one detail insert for `CreateQuotationNewVersionAsync` and `InsertQuotationDetailsAsync`.

### Order
1. **Reads in `DbRepository.cs`** (98 `SELECT`s): lowest risk, biggest file.
2. **Writes** (128 statements in 21 files). One method per pull request; equivalence harness on the rows written.
3. **The other repositories,** largest first: `DayPassRepository` 29, `BookingRoomEndRepository` 28, `BookingEndRepository` 23, `RentScheduleBookingRepository` 19, `InvoiceContentRepository` 13, `QuotationApprovalRepository` 12, `BookingEmployeeRepository` 11, `TransferRepository` 11, then the rest.
4. **Controllers and API services.**

### Done when
- No SQL text outside `Database/`: a check in the build fails on `SELECT`/`UPDATE`/`INSERT`/`DELETE` in `.cs` files.
- The API login can be switched to execute-only (phase 1.1).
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
- checks location or ownership for every id it accepts.

The PR checklist gets these lines, and `/code-review` is pointed at them.

---

## 12. Risks

| Risk | Mitigation |
|---|---|
| A "pure performance" change alters a total or a number. | The equivalence harness on real inputs, rows compared as hashes; no change goes live without zero differences. |
| Compatibility level 150 slows some queries. | Query Store baseline first; force the old plan per query; can be switched back in seconds. |
| RCSI changes a check-then-write path. | Search for those paths and add explicit `UPDLOCK` first; load replay. |
| Removing db_owner breaks a feature that still reads or writes a table directly. | Phase 1.1 runs only after phase 4 and its build check prove no SQL text is left in the code; then a full regression on SAC400 before live. |
| SAC400 data is too small to show real problems. | Phase 0.1 baseline on live; load replay at realistic concurrency; a copy of live data on a test server, if the owner allows it. |
| Other modules depend on the shared accounting procedures. | They aren't changed without the owner and accountant. |

---

## 13. Decisions needed from the owner

1. Permission to turn on Query Store on live and give a monitoring login `VIEW SERVER STATE` (phase 0.1).
2. Approval of the execute-only login (1.1) after phase 4, and a quiet window to switch the API over.
3. Read Committed Snapshot and compatibility level 150 (phase 2), after the SAC400 results.
4. Whether dashboards may be up to 60 seconds old (5.3).
5. Whether moved SQL may be wrapped in a transaction where the C# had none (phase 4, rule 3).
6. Which feature scripts are confirmed on live, so their "is it installed" probes can be deleted (phase 4, rule 8).
7. Whether the shared accounting procedures may be changed (Wave A and section 9).
8. The invoice-number duplicate fix (section 9).

---

## 14. Rough timeline (in the order of section 0)

| Step | One developer alone | With Claude writing the code |
|---|---|---|
| Harness (0.3) and Query Store on live (0.1) | 1 week | 2–3 days |
| Phase 4, SQL out of C# | 4–6 weeks | 2–3 weeks |
| Phase 1, execute-only login and access review | 1 week | 3–5 days |
| Phase 2, database settings | 1 week (mostly testing) | 2–3 days |
| Phase 3, procedure waves A–D | 6–10 weeks | 3–4 weeks |
| Phase 5, API performance (alongside 3) | 2–3 weeks | 1 week |

Total: about **3–4 months** for one developer alone, or about **6–8 weeks** with Claude writing the code and a person reviewing, testing and deploying. Owner approvals, the live baseline week and the 48-hour watch after each live change set the pace either way.
