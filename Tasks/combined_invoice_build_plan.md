# Combined invoice: build plan

**Branch:** `feature/combined-invoice`, made from `main` on 15 December 2026.
**Design:** `Tasks/combined_invoice_plan.md`. Read it first; this file says how to build it, step by step.
**Status:** not started. Nothing has been built.

## Rules for the whole build

1. **All work happens on `feature/combined-invoice`.** It is merged into `main` only when the owner says so, and only after the extensive test on SAC400 (phase 5) has passed. No feature commit goes to `main` directly.
2. Merge `main` into the branch regularly (at least at the start of each phase), so the branch never falls far behind.
3. Database scripts are run on **SAC400 (test) only** until the owner approves the merge. Live gets them in the order of step 6.2.
4. Every script follows the repository's pattern:
   - it lives in `Database/CombinedInvoice/` as a `.txt` file named `CMB_nn_description.txt`;
   - it runs as one batch and is safe to run again;
   - it shows a "before" grid and an "after" grid, and has an undo note at the top.
5. **Before changing any existing procedure:**
   - save its current text from SAC400 (`OBJECT_DEFINITION`) into `Database/CombinedInvoice/_undo_<date>/`;
   - write the change from that text, not from `Sp.sql`, because SAC400 is newer than the repository.
6. The API must keep working when a script has not been run yet. New code checks the database catalog first (as `MultiRoomInvoiceRepository.IsSetUpAsync` does) and falls back to today's behaviour.
7. The feature switch `CombineInvoices` stays **off** until phase 6.
8. Each step ends with its **Done when** check. Do not start the next step until it passes.

---

## Phase 0: Preparation

### 0.1 Ledger reversal question
The open question in the design plan (section 4, question 1): who reverses the ledger entry of a deleted or cancelled invoice?
- **Done when:** the accountant's answer is written into the design plan. If the answer is "the system should", add a step to phase 4 before building it.

### 0.2 Live data check
Write `CMB_00_check.txt`. It is **read-only**: SELECTs only, no changes. It answers:
- customers with two or more running bookings (status 1, 2, 5, 33, not a day pass) at the same location;
- of those, how many bookings have no rent schedule, a different billing cycle or a different withholding tax setting;
- whether any two such bookings resolve to different receivable accounts.

Run it on SAC400 and, with the owner's permission, on live.
- **Done when:** the counts are written into the design plan, section 4.
- **Status:** written and run on SAC400 on 15 December 2026; results are in the design plan, section 4. Live is still to run.

### 0.3 Inventory of everything that reads an invoice's booking
Search both the repository (`Sp.sql`, `Database/**`, every `.cs` file) and SAC400:

```sql
SELECT OBJECT_NAME(object_id) FROM sys.sql_modules
WHERE definition LIKE '%WN_Invoices%' AND definition LIKE '%BookingId%'
```

Write the result to `Database/CombinedInvoice/CMB_INVENTORY.txt`, with every hit put in one of four groups:

| Group | Meaning | Action |
|---|---|---|
| A. Coverage | "Which invoices cover this booking or month" | Moves to the view (phase 1) |
| B. Per-booking amount | Shows an amount for one booking | Uses the booking's share (phase 3) |
| C. Location or customer total | Adds up invoices by location, customer or date | No change |
| D. Single invoice | Reads the booking of one invoice (PDF, email, account lookup) | Reviewed one by one in phases 2 to 4 |

Section 6 of the design plan lists the hits already found. The inventory must contain at least those.
- **Done when:** every hit has a group and a reason, and a second person has read the list.
- **Status:** written on 15 December 2026 from SAC400 (84 objects: A 21, B 7, C 17, D 29, not about coverage 10) and the C# code. Waiting for a second reader. Live is still to compare.
- Found while sorting:
  - `WN_OneTimeDiscounts_Create` and `_Preview` number a booking's invoices (target invoice #N) by counting them, so they move to the view too.
  - Per-booking "paid" figures (`WN_vw_BookingSummary`, the customer cancel check, `booking/my`) need a rule for one booking's part of a combined invoice's payment: an owner decision (design plan section 4).
  - `WN_FeeReceipts_PostVoucher` credits the receivable of the header booking. It stays right only because bookings on one invoice must share one receivable account.

---

## Phase 1: Foundation, with no change in behaviour

This phase can be built and tested on its own. With no combined invoices in the database, every result must stay exactly as it is today.

### 1.1 `CMB_01_tables.txt`

| Change | Detail |
|---|---|
| New table `dbo.WN_InvoiceBookings` | Columns as in design plan section 5. `Id` identity primary key. Unique index on (`InvoiceId`, `BookingId`). Index on `BookingId` including `InvoiceId`, `PeriodStart`, `PeriodEnd`. |
| `dbo.WN_InvoiceLines` | Add `BookingId INT NULL`. |
| `dbo.WN_Customers` | Add `KeepInvoicesSeparate BIT NOT NULL DEFAULT 0`. |
| `dbo.WN_BillingSettings` | Add the row `CombineInvoices` = `0`, only if it is missing. |

- **Done when:** the after grid shows every item present, and running the script again changes nothing.

### 1.2 `CMB_02_view.txt`: `dbo.WN_vw_InvoiceBookings`
The view is two parts joined with `UNION ALL`:
- **Share rows:** `WN_InvoiceBookings` joined to `WN_Invoices`. One row per booking on a combined invoice, with the share's period and total.
- **Ordinary invoices:** `WN_Invoices` rows with a `BookingId` and no share rows, with the invoice's own billing period and `GrandTotal`.

Columns:
- `InvoiceId`, `BookingId`, `PeriodStart`, `PeriodEnd`, `ShareTotal`, `IsCombined`;
- the invoice columns the coverage queries filter on: `StatusId`, `ApprovalStatus`, `ApprovedAt`, `InvoiceTypeId`, `IsCustom`, `GrandTotal`, `PaidTotal`, `WHTAmount`, `DueOn`, `InvoiceNumber`, `PublicId`.

No `SELECT *`. SAC400 already has `IX_WN_Invoices_BookingId`; check that live has it too (`sys.indexes`).

Note: `UQ_WN_Invoice_Booking_BillingPeriod` (unique on booking and billing period, skipping deleted and cancelled invoices) only sees the header booking. It cannot stop the second booking's month from being on two live invoices. The builder's checks under lock (2.5) and the integrity check (4.7) cover that.
- **Done when:** on SAC400, `SELECT COUNT(*)` from the view equals the count of invoices with a `BookingId`, and a row-by-row `EXCEPT` comparison in both directions returns nothing.

### 1.3 Move the database coverage queries (group A) to the view
- Write one script per procedure, `CMB_10_<name>.txt` to `CMB_34_<name>.txt`, each based on the SAC400 text saved under rule 5.
- The only change in each is reading `WN_vw_InvoiceBookings` where the procedure asks which invoices cover a booking.
- Door-access procedures must update the access cards of **every booking on the invoice**, not only the header booking.

Expected list (complete it from 0.3):
- `WN_Billing_GetDueBookings`, `WN_GetBookingLastInvoicePeriodEnd`, `WN_Invoice_CheckExistingBillingPeriod`, `WN_Invoices_FindExistingPeriodInvoice`
- `WN_HIK_AccessSuspension_Run`, `WN_ReRestrictLapsedPartialPayments`
- the access card updates in `WN_RecordInvoicePayment`, `WN_FeeReceipts_Insert`, `WN_FeeReceipts_Void` and `WN_OneBill_RecordPayment`
- `WN_Booking_TransferPreview`, `WN_Booking_TransferSpace`, `WN_Booking_RoomTransfer` (MRQ_73), `WN_BookingCustomerChange_Run` (MRQ_14)
- `WN_CustomInvoice_GetReplaceable`

**Done when:** each changed procedure, run on SAC400 for at least 20 real bookings (single-room, multi-room, ended, transferred), gives the same result before and after. Save the comparison script as `CMB_39_compare.txt`.

### 1.4 Move the API coverage queries (group A) to the view
- Add `WorkNest.Infrastructure/Repositories/InvoiceCoverageSql.cs`. It answers whether the view exists, checking the catalog once a minute as `MultiRoomInvoiceRepository` does, and gives the source to read: the view if it exists, otherwise `dbo.WN_Invoices` as today.
- Change these to use it:
  - `BookingEndRepository.GetInvoicesAsync`
  - `BookingRoomEndRepository` (the invoice read)
  - `RentScheduleBookingRepository`, both period lookups
  - `RentScheduleJobInvoicer.FindInvoiceForPeriodAsync` in `RentScheduleInvoicing.cs`
  - `DbRepository`: the booking filter in the customer invoice list, and the per-booking reads of `b.Id`
  - `OneTimeDiscountRepository` (existing invoice count and latest period)

**Done when:** `dotnet build` and `dotnet test` pass, and with the view present or absent the API answers the same on SAC400 for the bookings used in 1.3.

> **Status 2026-12-15: done on SAC400.**
> - Changed: the list above, plus `DbRepository.GetBookingChallansByBookingDetailDbAsync` and `GetPendingBookingsWithPaidFirstInvoiceDbAsync`.
> - `GetInvoicedPeriodsAsync` takes a combined invoice's figures from the booking's share row, with the deposit as 0.
> - The customer invoice list stays on the table, so each invoice is listed once. Its booking filter also matches share rows.
> - Build passes. The 72 tracked tests pass.
>   - Six failures come from local test files that git ignores. `TransferSettlementCalculatorTests` is out of date since 9234e2e on main.
> - `CMB_36_csharp_compare`: the view form and the table form give the same rows, with 0 differences in every check.
> - `CMB_37_csharp_rollback`: 9/9 PASS with shares, and nothing is kept.
>   - A combined invoice is found for the second booking's own months. The old table form misses it.
> - Not changed, as recorded in the inventory:
>   - `InsertBookingAsync` (lines 1641–1751) writes the new booking's own first invoice.
>   - `BookingPaidApplySql` waits for the owner's answer on paid per booking (open question 3).

### 1.5 Phase review
- Run `Database/Diagnostics_Invoice_Integrity.txt` on SAC400 and keep the output.
- Leave the billing job running on SAC400 for at least one day.

**Done when:** the integrity output matches the one from before phase 1, the job makes the same invoices it would have made before, and the owner has seen the result.

> **Status 2026-12-15: started.**
> - **The integrity script does not run on SAC400 as stored.** It reads `b.WHTRate`, but WN_Bookings has `WHTaxId`. The run used a copy where each such test reads "booking has a WHT tax id".
>   - Fixing the script is outside this branch.
> - **Baseline (SAC400, 2026-12-15).** Phase 1 changed no invoice data: every test rolled back, and no invoice has been made since 2026-12-14 16:42. These counts therefore come from before phase 1.
>
>   | Check | Count | Check | Count |
>   |---|---|---|---|
>   | 1 voucher unbalanced | 0 | 9 booking billed twice for a period | 6 |
>   | 2 no voucher | 287 | 10 WHT amounts | 1 |
>   | 3 two or more vouchers | 9 | 11 WHT booking, non-WHT invoice | 2 |
>   | 4 parts ≠ total | 0 | 12 paid > total | 0 |
>   | 5 PST ≠ 16% | 40 | 13 due before issue | 2 |
>   | 6 invoice ≠ voucher | 1 (INV-2026-00348) | 14 sales tax invoice ≠ PST | 4 |
>   | 7 deposit on 2+ invoices | 3 | 15 lines ≠ invoice | 160 |
>   | 8 duplicate number | 0 | | |
>
>   The six check-9 pairs (bookings 365, 568 ×2, 548, 588, 589) were all made between September and 6 December.
> - **Billing job.** `WN_Billing_GetDueBookings` (switched to the view) returns the same 11 candidates.
>   - Bookings 546–558 have their next period from 1 January. 570 and 587 are day passes, which are never billed again.
>   - The real check is the January run, about 5 days before the cycle ends.
>   - Run the integrity script again after it. Check 9 must still be 6, and each booking must get exactly one January invoice.

---

## Phase 2: Rules, builder and ledger posting

### 2.1 The combining rules
**New:** `WorkNest.Application/Services/CombinedInvoices/CombinedInvoiceRules.cs`, pure and static, with no database access.

**Input:** a list of `CombineCandidate` records, one per running booking of the customer. Each has:
- booking, customer code, location, status and kind (day pass or not);
- whether it has a rent schedule, and whether its first invoice has been made;
- its next unbilled period (start and end), its billing cycle in months;
- its withholding tax flag and rate, and its receivable account (resolved as in 2.3; bookings with different accounts never combine);
- the customer's "keep separate" flag and the system switch.

**Output:**
- the bookings to put on one invoice and the period month; or
- for each booking left out, the **reason**, written so it can be shown to staff, for example "Booking #412 has no rent schedule".

All rules from design plan section 2 are implemented here and nowhere else.

**Tests:** `WorkNest.Tests/CombinedInvoiceRulesTests.cs`, one test per rule and per reason, plus:
- three bookings;
- one booking only;
- a booking whose first invoice covers advance months;
- the switch off;
- "keep separate" on.

**Done when:** the tests pass and cover every row of the rules table.

> **Status 2026-12-15: done.**
> - `CombinedInvoiceRules.Decide(anchorBookingId, candidates, settings, today)` returns:
>   - the booking ids in ascending order;
>   - the period month;
>   - each booking left out, with a sentence for staff.
> - Choices made while building:
>   - **The header booking** (WN_Invoices.BookingId) is the lowest booking id. The invoice gets the same header whichever booking the job reaches first.
>   - **The switch and "keep separate"** come in one `CombineSettings`, not on each candidate. They are one value per customer.
>   - **Withholding tax** compares `SendWHTInvoice` and `WHTaxId` exactly, as CMB_00 does. `WN_Invoices_Insert` reads `b.WHTaxId` even when no WHT invoice is sent. SAC400 has 20 bookings with a tax id but no WHT invoice.
>   - **Same month** means each booking's next unbilled rent row starts in the same calendar month, and the bookings have the same cycle. On SAC400 every schedule row after the first starts on the 1st.
>   - **Order of checks** for the booking that is due: running, day pass, rent schedule, first invoice, something left to bill, receivable found. When the due booking itself cannot combine, every other booking gets its reason.
> - **Tests:** `CombinedInvoiceRulesTests` has 33 tests, and all pass. The full suite has 118 passing; the only failures are the 6 known ones in the ignored local file.
>   - The tests cover one per rule and per reason, three bookings, one booking, advance months, the switch off and "keep separate".
>   - They also check SAC400's 31 bookings from CMB_00 on 2026-12-15. No booking combines, which agrees with CMB_00, and the reasons match its findings.
> - **Found on SAC400:**
>   - **CMB_00 does not check months.** Bookings 592 and 598 of WN00003 match on everything else, but their next rent is March 2027 and April 2027. The rules keep them apart; a test shows they combine once the months meet. CMB_00's group verdict is still right for SAC400, because every group also fails another rule.
>   - **For 2.3:** booking 598 started on 14 December 2026, yet its invoice INV-REC-598-20270301 stored receivable 2860, while CMB_00 resolves 2958. Find out which way `WN_Invoices_Insert` went for it before writing CMB_40.

### 2.2 Repository
**New:** `ICombinedInvoiceRepository` in `WorkNest.Application/Interfaces/`, and `CombinedInvoiceRepository` in `WorkNest.Infrastructure/Repositories/`.

| Method | Purpose |
|---|---|
| `IsSetUpAsync` | Whether the 1.1 and 1.2 scripts have run, checked from the catalog |
| `IsSwitchOnAsync` | The `CombineInvoices` setting |
| `GetCandidatesAsync(customerCode, locationId)` | The 2.1 inputs, read in one query |
| `GetSharesAsync(invoiceId)` | For the PDF and booking pages |
| `IsCombinedAsync(invoiceId)` | Whether the invoice has share rows |

Register it in `Program.cs`.
- **Done when:** a SAC400 test reads the candidates of a real customer correctly.

> **Status 2026-12-15: done on SAC400.**
> - The interface and DTO are in `ICombinedInvoiceRepository.cs`; the class is `CombinedInvoiceRepository.cs`. It is registered in `Program.cs`.
> - Changes from the table above:
>   - **`GetCandidatesAsync(bookingId, today)` takes a booking**, not (customer code, location). It returns that booking whatever its state, plus every running booking of its customer at every location, so staff see "different location" as a reason. A booking without a customer code comes back alone.
>   - **`GetSettingsAsync(customerCode)` was added.** It returns the switch and "keep separate" together, as `CombineSettings`.
> - The SQL is built from one catalog read: the view, the share table, the two columns and `WN_BookingRoomSchedule`. A missing object is left out, so the API works before the scripts run.
>   - A multi-room booking uses its room rows when it has no booking rows.
>   - The receivable account uses CMB_00's expression until 2.3 (CMB_40) replaces it.
> - **Check:** `CMB_35_repository_check` is a console program run against SAC400. 22 passed, 0 failed.
>   - All 33 running bookings were each used as the anchor. The sets and every field match an independent copy of CMB_00's query.
>   - With the switch on, the rules on real inputs combine nothing, and the reasons match 2.1.
>   - Shares, IsCombined and "keep separate" were checked inside a transaction that was rolled back, and nothing was kept.
> - **Not covered on SAC400:** SAC400 has no multi-room bookings (none with `DiscountMode` set, and no room rows), so the room-row path is untested here. It goes into Phase 5, test 11.

### 2.3 `CMB_40_resolve_accounts.txt`: one function for a booking's ledger heads
- Write `dbo.WN_Invoice_ResolveAccounts(@BookingId INT, @OnDate DATE)`. It returns the receivable, rent, services income, sales tax and security received accounts.
- Copy the rules exactly from the SAC400 text of `WN_Invoices_Insert` (its step h), in the same order:
  1. the space type's;
  2. the space's;
  3. the account the caller passes (the rent-schedule path passes the booking's own);
  4. the location's charge type mapping, effective on the invoice date;
  5. for withholding tax, the rate's account, then the mapping, as that procedure does.
- The builder also uses this function for the "same receivable account" rule (2.1).
- `WN_Invoices_Insert` itself is **not** changed.
- Write `CMB_41_check_resolver.txt`. For every invoice of the last 12 months, it compares the function's answer for the invoice's booking with the accounts stored on the invoice.

**Done when:** the check returns no differences, or every difference is explained and the owner accepts it. Expected on SAC400: location 1 invoices made before mid-October 2026 stored receivable 2860, while the space types now say 2958. That is an account change, not a fault in the function.

> **Status 2026-12-15: built and checked on SAC400. Waiting for the owner to accept the differences below.**
>
> **CMB_40.** `dbo.WN_Invoice_ResolveAccounts(@BookingId, @OnDate)` is an inline table function. It is deployed on SAC400 and changes nothing else.
> - It copies `WN_Invoices_Insert` section 12, steps (a)–(e), (g) and (h), from the SAC400 text, including the fallback to the user's latest booking when a booking has no space.
> - **"The account the caller passes" is the rent-schedule path's value**, the path combined invoices are built on. `RentScheduleJobInvoicer` passes `WN_GetBookingInvoiceDetails`'s `COALESCE(b.X, bd.X, default)`, with defaults: AR 2855, rent 2852, services 2853, tax 2854, security 76. So the location mapping is reached only when that value is 0.
>   - `WN_Invoice_CreateRecurring` passes no accounts. For a booking whose space type and space have no account, it would fall to the mapping instead. CMB_41 found no such invoice.
> - **The mapping date:** `WN_Invoices_Insert` gives a midnight `@IssuedOn` the current time of day. On a DATE, the same test is `EffectiveFrom <= @OnDate AND EffectiveTo > @OnDate`.
> - **No withholding-tax account is returned.** On SAC400, step D posts no WHT line: a WHT invoice debits its grossed-up total to the receivable. Its WHT branch gives the same five heads. (See the correction under 2.4.)
> - `CombinedInvoiceRepository` now takes the receivable for the rules from the function when it exists. CMB_35 has a 23rd check for this; all 23 pass.
>
> **Found while building it.** On the rent-schedule path, `WN_Invoices_Insert` posts the voucher to the space type's accounts. `WN_UpdateInvoiceBreakdown` then **overwrites the invoice's stored account columns** with the booking's own accounts.
> - Example: booking 598's invoices store 2860 and posted to 2958, 609, 1978 and 2791.
> - **So the stored columns are not always what was posted; the voucher is.** CMB_41 therefore compares the function with the voucher.
> - Fee receipts resolve the receivable as space type, then space, then the stored column. They credit the same 2958 the invoice debited, so receipts are not affected.
>
> **CMB_41 result (SAC400, 12 months).** 125 booking invoices; 101 vouchers written by `WN_Invoices_Insert` (current and older description text) compared head by head.
> - **0 differences from 9 October 2026 onwards**, on every path: 5 rent schedule, 30 recurring, the rest first invoices.
> - **11 differences, all issued 6–8 October 2026:**
>   - **Invoices 374, 375 and 376 (6–7 Oct)** posted every head to 2860, which were the space's accounts then. This is the account change the plan expected.
>   - **Invoices 377, 381, 382, 386, 389, 392, 398 and 399 (7–8 Oct)** posted **every line of their voucher to account 0**. This fault comes from the code of that week. It is not caused by this work, but those vouchers are wrong in the ledger, and **the accountant should correct them**. Integrity check 1 does not catch it, because the vouchers balance.
> - **Not compared head by head:**
>   - 4 custom-invoice vouchers (the custom path picks its own accounts; combined invoices never use it). Their debit is 2829 or 3102, where the function gives 2779 or 2958.
>   - 20 vouchers in another early text format. Their debit account matches the function on all 20.
> - **Stored columns versus posted:** 20 invoices store receivable 2860 but posted 2958 (17 first invoices, 9 Oct to 24 Nov, and 3 rent-schedule invoices). This is the overwrite described above. The 8 vouchers that posted to account 0 also store 2860.

### 2.4 `CMB_42_post_combined_voucher.txt`: `dbo.WN_Invoice_PostCombinedVoucher`
**Input:** `@InvoiceId` and `@CreatedById`. It runs inside the caller's transaction.

It posts exactly like step D of `WN_Invoices_Insert`, using the same `Vouchers_Insert`, `Ledgers_Insert` and `CustomerLedger_Insert` calls, the same voucher type rule and the same description formats:
- **Debit:**
  - the receivable (the header booking's), once, for the invoice total;
  - for a withholding tax invoice, the total less the withholding tax, plus the withholding tax debit line, as today.
    **Correction (2.3, SAC400 text):** step D posts no withholding-tax line. A WHT invoice (`@IsWhtInvoice`) debits its grossed-up total to the receivable, uses voucher type 2, and checks that debits equal credits. Copy that instead.
- **Credit:** for each share, its rent excluding service charge to its rent head, its service charge to its services income head, and its tax to its sales tax head. The heads were stored on the share row by the builder. Amounts for the same account are added into one line.
- **Customer ledger:** one debit for the invoice total.
- **Checks:**
  - debits must equal credits, or it raises an error and the whole invoice rolls back;
  - a combined invoice never carries a deposit, so a deposit raises an error.

It writes `VoucherId` on the invoice.

**Done when:** on SAC400, a hand-made combined invoice gets a voucher that matches the example in design plan section 3, and the integrity checks pass on it.

> **Status 2026-12-15: done on SAC400.** `CMB_42_post_combined_voucher` is deployed with QUOTED_IDENTIFIER on.
> - **What it does:**
>   - Copies step D: the same insert procedures, description texts, `Status = 1` and VoucherId on the invoice. The voucher type is 2 for a WHT header booking, otherwise 1. The customer, creator, location, company and branch are resolved as `WN_Invoices_Insert` does, from the header booking.
>   - Debits the header booking's receivable (from CMB_40) once.
>   - Credits each share's rent, services income and sales tax heads, as stored on the share. Each account gets one line; lines run in step D's head order, and by share order within a head.
>   - Copies step 11's rounding for each share: a difference of up to 1.00 goes to that share's rent.
> - **When it refuses:**
>   - It refuses before writing anything. As with `WN_Invoices_Insert` (`XACT_ABORT ON`), the error leaves the caller's transaction uncommittable, so the builder can only roll back the whole invoice.
>   - The refusal cases are listed in the script header. They include different receivables between the share bookings, checked again here.
> - **Test `CMB_46_test_voucher_rollback`: ALL PASS 20/20**, every case rolled back, nothing left. That includes the invoice number: INV-2026-00600 was free again after each run.
>   - The design example from section 3 gives a voucher identical to the design table:
>     - debit 2958: 81,920;
>     - credits 609: 42,000, 2858: 26,000, 1978: 8,000, 2810: 4,000 and 2402: 1,920.
>   - The customer ledger has one debit of 81,920 to 2958.
>   - Integrity checks 1–6 pass on the invoice. All 6 line texts are in the `WN_Invoices_Insert` format, so CMB_41 reads them.
>   - Same heads produce one line per account. A share 0.40 off goes to its rent. A WHT header gives voucher type 2.
>   - All 9 refusals give the right message, write nothing, and leave the transaction to be rolled back.
> - **For 2.5 (the builder):**
>   - **Pass `@SecurityDepositMonths = 0` to `WN_Invoices_Insert`.** Otherwise it adds the booking's deposit to an invoice when the booking has never been charged one, and the voucher procedure then refuses the invoice.
>   - **For a WHT customer, the shares must hold the grossed-up amounts.** `WN_Invoices_Insert` grosses up only the header (step 13.0b). The builder must gross up each share the same way and make the header the sum. The test sets the header back by hand.
>   - Call the voucher procedure in the same transaction, after the shares are written. On an error, roll everything back.

### 2.5 The builder
**New:** `WorkNest.API/Services/CombinedInvoicing.cs`, next to `RentScheduleInvoicing.cs`, with `CombinedInvoiceBuilder.TryBillAsync(bookingId, today, mode)`. Mode is either "next month" or "exact period" (for ending a booking, phase 4).

Steps, in this order:
1. Return "not combined" at once if the switch is off or the scripts have not run.
2. Read the candidates (2.2) and apply the rules (2.1). If fewer than two bookings combine, return "not combined"; the caller then bills as today.
3. Take the locks:
   - an application lock on `wn-combined-<customerCode>-<locationId>`;
   - each booking's existing `RentScheduleLock`, **in booking-number order**, so two runs cannot deadlock.
   If any lock is not granted, return "skipped" and try next run.
4. Read each booking's `GetNextInvoiceSourceAsync` again under the locks, and apply the rules again. Stop if anything changed.
5. In one transaction:
   1. `WN_Invoices_Insert`:
      - `@BookingId` = the booking that started first, `@PostToLedger = 0`;
      - header figures = the sums of the shares;
      - number `INV-REC-C<first booking Id>-<yyyyMMdd>`, with the existing `-R<n>` rule if it is taken.
   2. Set `ApprovalStatus = 'PendingApproval'`, as the single-booking path does.
   3. For each booking, take its transfer credit, as the single-booking path does.
   4. For each booking, insert its lines with `RentScheduleInvoiceShape.JobLines`, setting the new `WN_InvoiceLines.BookingId`. This needs the line insert to accept `@BookingId`: an optional parameter added in a `CMB_43_insert_invoice_line.txt` script, with the same pattern MRQ_42 used for `@BookingDetailId`.
   5. Insert the share rows, with each booking's heads from `WN_Invoice_ResolveAccounts`.
   6. `WN_UpdateInvoiceBreakdown` with the sums, and `WN_EnsureCustomerSTInvoice` with the sums.
   7. Follow the single-booking schedule path's withholding tax steps exactly. Check what that path does before building this part.
   8. Mark each booking's schedule rows (and room rows for a multi-room booking) with the invoice. If any row was already taken, roll everything back.
   9. `WN_Invoice_PostCombinedVoucher`.
6. Log one line naming the invoice, every booking and the total.
7. Return the invoice and **the list of bookings billed**.

**Offers:** `OfferSnapshotStore` writes one offer record per invoice. Store each booking's offer discount on its share row. Before building, list what reads the invoice offer record (the CEO discount reports) and add those to the 0.3 inventory, group B.

**Done when:** on SAC400 with the switch on for one test customer:
- two bookings produce one invoice with correct shares, lines, schedule marks and voucher;
- running the builder again makes nothing.

> **Status 2026-12-15: done on SAC400.** Built as `CombinedInvoiceBuilder` (`ICombinedInvoiceBuilder`, registered in `Program.cs`), with its money side in `WorkNest.Application/Services/CombinedInvoices/CombinedInvoiceShares.cs`.
> - **`CMB_43_insert_invoice_line`:** deployed with QUOTED_IDENTIFIER on. `WN_InsertInvoiceLine` takes `@BookingId INT = NULL`, the MRQ_42 pattern. The original is in `_undo_20261215`. A rolled-back check gave: old-style call → BookingId NULL, new call → 598.
> - **What the builder does:**
>   - It follows steps 1–7 above. `TryBillAsync(bookingId, today, mode, periodMonth)`: when `periodMonth` is given, it bills only that month. Exact-period mode needs the month.
>   - It answers with one of four outcomes:
>     - NotCombined: the caller bills as today;
>     - Billed: the result lists the bookings billed;
>     - Skipped: a lock is held, or the bookings changed under the locks;
>     - Failed: everything was rolled back; the message says why.
>   - The invoice gets the header booking's heads from `WN_Invoice_ResolveAccounts`. It passes them to both `WN_Invoices_Insert` and `WN_UpdateInvoiceBreakdown`, so the stored columns equal the voucher. The single path stores the booking's own heads, which is the "overwrite" found in 2.3.
>   - It checks the header against the shares before posting (total, room rent, service charge, tax, no deposit).
> - **What the single path does, found before building (step 5.7 and the shares):**
>   - **Withholding tax:** the single path has no step of its own. `WN_Invoices_Insert` (13.0b), `WN_InsertInvoiceLine` and `WN_UpdateInvoiceBreakdown` each gross up from the net figures. The builder passes net figures the same way. It grosses up each share as 13.0b does and puts any rounding difference on the first share's rent (unit tests: 10% and 7.5%).
>   - **One-time discounts:** `WN_Invoices_Insert` (13.0) claims a pending one-time discount of `@BookingId` only, the header booking. On a combined invoice that would unbalance the shares. **Until 4.6**, a booking with a one-time discount waiting for the month is billed on its own. The builder also refuses an invoice where one was applied anyway.
> - **Also billed on their own:** a month with a deposit (the voucher procedure refuses one), a month that already has an invoice (the single path links it), and a different sales tax rate from the anchor's.
> - **Offers:** each booking's offer part is on its share. The invoice's offer record is written only when every booking with an offer part has the same offer, with the parts added up. The readers are listed in `CMB_INVENTORY.txt` group B, for 3.5.
> - **Unit tests:** 19 new (`CombinedInvoiceBuilderTests`), 52 combined-invoice tests in all. The full suite gives 137 pass and the same 6 known stale TransferSettlementCalculator failures.
> - **`CMB_47_builder_check` on SAC400: ALL PASS 53/53.**
>   - SAC400 has no pair that combines (CMB_00). So the test lines up 592 and 598 for a few seconds, by pointing 592's March row at 598's March invoice, and switches CombineInvoices on.
>   - It bills April for real: one invoice INV-REC-C592-20270401 for 592 + 598, total 1,190,000.
>     - Header, shares and heads are correct; the lines are tagged with their booking.
>     - Rows 592:3 and 598:5 are marked.
>     - The voucher is 2958 Dr 1,190,000 / 609 Cr 1,122,000 / 1978 Cr 68,000, balanced, with texts in the `WN_Invoices_Insert` format. The customer ledger has one debit.
>     - The view gives one row per booking. Both bookings' April counts as invoiced, and their next month is May.
>   - Running again for April, from either booking and in either mode, makes nothing.
>   - The not-combined and skipped cases write nothing.
>   - Afterwards it removes the invoice and every trace, and restores the row, the switch and the option. All touched tables are as before, and the 1.5 integrity checks are identical to the baseline.
> - **Found on SAC400: `FK_WN_InvoiceLines_Invoice` is disabled and untrusted**, so deleting an invoice does not delete its lines. The first test run left 2 orphan lines; they were removed, and SAC400 now has 0 orphan lines. Anything that deletes a combined invoice (phase 4) must delete its lines itself. **Check this foreign key on live** before phase 4.
> - Not covered on SAC400, for lack of data: tax above 0, withholding tax, transfer credit and multi-room bookings in a real builder run. Tax and withholding tax on the voucher are covered by CMB_46, and the share math by unit tests. Phase 5 must include them.

### 2.6 Hook into the billing job
In `BillingAutomationService.ProcessRecurringBillingAsync`:
- **Before** `RentScheduleJobInvoicer.TryBillNextRowAsync`, call `CombinedInvoiceBuilder.TryBillAsync`.
- Keep a list of bookings already billed in this run, and skip any due booking found in it.

The list is required. The due-bookings list is read once at the start of the run. Without it, a booking billed on a combined invoice would be billed again later in the same run, and its schedule would then bill the **next** month early.

**Done when:** a test run on SAC400 with two eligible bookings and one ordinary booking makes exactly two invoices.

> **Status 2026-12-15: done on SAC400.**
> - **The job's per-booking work moved, unchanged, into `RecurringBillingRun`** (`WorkNest.API/Services/RecurringBillingRun.cs`). The job reads the due list as before and hands it over, so the run can be tested on a chosen list. A line-by-line diff shows only the intended changes:
>   - `continue` became a `return` with a reason;
>   - the try/catch moved to the run's loop;
>   - the rent-schedule call uses its detailed form, with the same behaviour.
>   Each booking's outcome is returned: NotBilled, Billed, BilledCombined, OnCombinedInvoice or Failed.
> - **What is new, inside the per-booking job lock and before the rent-schedule path:** `ICombinedInvoiceBuilder.TryBillAsync(booking, today, NextMonth)`. Like the rent-schedule path, it bills the next month.
>   - **Billed:** every booking on the invoice goes on the run's list. A later due booking on that list is left alone (OnCombinedInvoice).
>   - **Skipped** (a lock is held elsewhere): the booking is left for the next run.
>   - **NotCombined:** the booking is billed as before.
>   - **Failed:** logged as a warning, then the booking is billed on its own as before. Everything was already rolled back, and billing never stops because a combined invoice failed.
>   - With no builder registered, the run behaves as before 2.6.
> - **`CMB_48_billing_job_check` on SAC400: ALL PASS 35/35.** The due list is 592 + 598 (lined up as in CMB_47) and 554 (no rent schedule; `WN_Invoice_CreateRecurring` bills its January 2027):
>   - switch off: 3 separate invoices, as today;
>   - switch on: **exactly 2 invoices**, the combined INV-REC-C592-20270401 (1,190,000, 2 shares, balanced voucher) and 554's own. 598 is left alone, and no May row is billed;
>   - started from 598: the same result;
>   - no builder: separate invoices, as before.
>
>   Each run's invoices are removed after it. Afterwards the switch, the option, the schedule rows, the bookings and their deposit records match their checksums from before, no new row is left, and the 1.5 integrity checks are identical to the baseline. CMB_47 still passes 53/53.
> - **Test tooling:** in the first CMB_48 run, the harness's own clean-up check failed partway. The invoices were already removed and the switch was never turned on, but 592's March row was left pointing at invoice 599 until I put it back by hand (checksum verified). Both harnesses now run each clean-up step on its own, restore before they check, and report a failed step.
> - **Known, from before 2.6, for phase 5:** the due list is read once per run, and only the per-booking lock guards against a second instance (IIS overlapped recycle). Two instances processing the same booking one after the other can bill its next rent-schedule month early. This was already true of the single-booking rent-schedule path. With combined invoices it can also happen across two bookings of one customer. Check that the job never runs on two instances at once, or add a due-month guard.

### 2.7 Hook into the manual paths
These must call the builder first:
- `RecurringInvoicer.CreateAsync` (behind `generate-recurring-invoice`, also used by End booking);
- `InvoiceController.GenerateNextInvoiceCoreAsync` (behind `generate-next-invoice`).

When the booking combines, the answer names the combined invoice. Today `generate-next-invoice` sends at once. For a combined invoice it puts the invoice in the approval queue, and the answer says so.
- **Done when:** pressing either button for one booking of an eligible pair makes the combined invoice. Pressing it again bills the pair's **next** month as one combined invoice, exactly as a second press bills a single booking's next month today (owner's choice, 2026-12-15). The answer always names the combined invoice and its bookings.

> **Status 2026-12-15: done on SAC400.**
> - **`RecurringInvoicer.CreateAsync`** (behind `generate-recurring-invoice`) calls `ICombinedInvoiceBuilder.TryBillAsync(booking, today, NextMonth)` first, for a booking with a rent schedule:
>   - **Billed:** the answer is Created, with the combined invoice's number, total and month. The new `RecurringInvoiceResult.CombinedBookingIds` lists its bookings. The message reads "Combined invoice INV-REC-C592-20270401 for bookings #592 and #598 (1 Apr 2027 - 30 Apr 2027) was created and placed in the PendingApproval queue. It is sent once it is approved." Dates are culture-invariant;
>   - **Skipped** (a lock is held): Busy, which the button answers with 409;
>   - **Failed:** logged, then the booking is billed on its own as before;
>   - **NotCombined:** as before.
> - **End booking is not combined.** It calls `CreateAsync` with `ExactPeriod` (its re-bill of an exact period), and the builder is skipped for ExactPeriod, so a booking's last invoice stays its own. The same holds for `BookingRoomEndService`.
> - **`generate-next-invoice`** calls the builder first, inside its per-booking lock and before the rent-schedule path. It skips meeting rooms, as that path does: Billed gives 200, Skipped gives 409, and Failed or NotCombined continue as before.
> - **A combined invoice is never approved or e-mailed by either button**, even with `AutoApproveAndSend`. Its PDF and e-mail per booking come in phase 3. Both buttons give the same answer: the usual fields (`invoiceId`, `invoiceNumber`, `grandTotal`/`totalAmount`, `billingPeriodStart`/`End`, `approvalStatus` = PendingApproval, `emailSent` = false) plus `isCombined` = true, `combinedBookingIds` and the message.
> - The controller's own invoicer, used when `IRecurringInvoicer` is not registered, also gets the builder. With no builder registered, both buttons behave as before 2.7.
> - **Unit tests:** 5 new (`BookingList`, `CreatedMessage`, including under the fr-FR culture). The suite gives 142 passed; the 6 that fail are the known stale `TransferSettlementCalculatorTests`.
> - **`CMB_49_manual_buttons_check` on SAC400: ALL PASS 49/49.**
>   - switch off: 592 alone;
>   - the invoicer for 592, then 598: April combined, then **May combined** (INV-REC-C592-20270501, rows 592:4 and 598:6);
>   - `generate-next-invoice` for 598, then 592: the same through the controller, PendingApproval, not e-mailed;
>   - `generate-recurring-invoice` with AutoApproveAndSend through the fallback invoicer: combined, still PendingApproval;
>   - ExactPeriod: 592 alone;
>   - 598's rent-schedule lock held: Busy / 409, nothing made;
>   - no builder: 592 alone.
>
>   Every invoice is removed after its scenario, and everything matches its checksum from before. Afterwards CMB_47 (53/53) and CMB_48 (35/35) still pass, and the 1.5 integrity checks are identical to the baseline.
> - **Not tested here:** the non-combined `generate-next-invoice` path. It is unchanged code, and it needs the e-mail and OneBill services, which the harness does not build. Scenario A covers the same rent-schedule billing through the invoicer.

### 2.8 Switch and customer option
- `CombineInvoices` is read through the existing billing settings.
- `KeepInvoicesSeparate` is added to the customer read and update DTOs and to the customer update procedure, with a `CMB_44_customer_option.txt` script for the procedure.
- **Done when:** both can be read and changed through the API on SAC400, and the builder respects both.

> **Status 2026-12-15: done on SAC400.**
> - **The switch.** No API read or changed `WN_BillingSettings` before; only the job read it directly. There is now `api/admin/billing-settings`, for super admins only, like Approval Settings.
>   - **GET** returns `combineInvoices`, `combineInvoicesFound`, `combineInvoicesReady` (every script the builder needs has run) and every setting, read only.
>   - **PUT `combine-invoices`** `{ "enabled": true|false }` changes only this setting.
>     - Turning it **on is refused (409) until the scripts have run**. This uses the new `ICombinedInvoiceBuilder.IsReadyAsync`: CMB_01, CMB_02, CMB_40, CMB_42 and CMB_43.
>     - Turning it off is always allowed. A missing row answers 503 (run CMB_01).
>     - The answer says the change applies from the next bill, and that invoices already made are not changed.
>   - The table has no audit trigger, so the change writes its own `WN_AuditLog` row, with the old and new value and who made it, in the same transaction and in the triggers' shape. It is also logged.
>   - `IBillingSettingsRepository` / `BillingSettingsRepository` are new. The builder keeps reading the switch live on every bill (2.2), so no restart is needed.
> - **The customer option.**
>   - **`CMB_44_customer_option.txt`** is deployed on SAC400. `WN_Customers_Update` takes an optional last parameter `@KeepInvoicesSeparate BIT = NULL`, where NULL means unchanged, like its other parameters. Its result row returns the column. Nothing else changed; the undo copy is `_undo_20261215/WN_Customers_Update.txt`. A rolled-back check confirmed:
>     - an old-style call keeps 0;
>     - passing 1 sets 1;
>     - NULL keeps 1;
>     - passing 0 sets 0.
>   - **Read:** `GET api/customer/{id}` (`WN_Customers_GetByGuid`, unchanged) now carries `KeepInvoicesSeparate`. It comes from a follow-up read, the same way NTN is read, and is false before CMB_01.
>   - **Update:** `PUT api/customer/{id}` takes `CustomerRequest.KeepInvoicesSeparate` (`bool?`, null means unchanged).
>     - It is sent to the database **only when it changes** the stored value. A form saving the value it read therefore keeps working on a database without CMB_44.
>     - A real change without CMB_44 is refused before anything is saved, with "… needs script CMB_44_customer_option. Nothing was changed."
>     - Only staff who may change customer details (super admin, sales executive) can change it. The booking form trying to change it is refused, like any filled-in field.
> - **Unit tests:** 30 new (`CombinedInvoiceSettingsTests`), and the existing customer-update mocks were given the new argument. 172 pass; the 6 that fail are the known stale `TransferSettlementCalculatorTests`.
> - **`CMB_50_settings_check` on SAC400: ALL PASS 44/44, run twice.**
>   - **The switch:** read, turned on (audited false → true), read, turned on again ("already on"); the other settings are untouched.
>   - **The option:** read, turned on (returned, read back, audited by the customer trigger), the booking form refused, turned off.
>   - **The builder:** with the option on, "The customer's invoices are kept separate." and nothing made; with it off, INV-REC-C592-20270401 combined (removed); with the switch turned off through the API, "Combined invoices are switched off." and nothing made.
>   - **Clean-up:** everything restored, and customer 3 and its user 17 are otherwise unchanged (compared as hashes, so no personal details are printed). CMB_47 (53/53), CMB_48 (35/35) and CMB_49 (49/49) still pass, and the 1.5 integrity checks are identical to the baseline.
> - **Seen on SAC400, not from this change:** a customer save there answers "… their bookings still show the old details. Database update needed: run the script CUS_03_customer_details_sync". `WN_Customers_SyncDetails` is missing on SAC400.
> - **For the owner:** sales executives can change the option, because they can change customer details. Say if it should be super admin only. Live needs CMB_44, after CMB_01, with the owner's permission, like the other scripts.

---

## Phase 3: What staff and customers see

### 3.1 The message when a booking is made
- In `QuotationService.ConvertQuotationToBookingAsync`, used by both the quotation screen and the agreement signing path, run the rules (2.1) for the new booking after a successful conversion.
- Add the answer to the result: either `combinedWith` (booking numbers) and `combinedFrom` (month), or `notCombinedReason`.
- A failure here is logged and never fails the booking.
- The booking details endpoint returns the same fields, worked out when read, so the booking page always shows the current answer.

**Done when:** converting a second quotation for a test customer returns "will be combined with #… from …", or the right reason.

> **Status 2026-12-15: done on SAC400, with two changes from the text above.**
> - **Where the answer goes.** `api/quotation/{id}/convert` no longer converts: a booking is made only when the signed agreement comes back, and that path returns the agreement, not the conversion's result. It also dates the booking on the agreement after converting. So the answer is added to the two staff paths that make the booking, `POST api/agreements/{id}/upload-signed` and `POST api/agreements/{id}/mark-signed`. It is worked out **after** the booking was dated, and it sits next to `data` and `message`: `combinedWith` and `combinedFrom`, or `notCombinedReason`, plus `combinedInvoiceMessage`. `QuotationService` is unchanged. Customer e-signing does not get it, because the reasons are for staff. A failure is logged and the booking stands.
> - **A forecast, not this month's rule.** At booking time the new booking has no first invoice, so the bill rules (2.1) would always say no. `CombinedInvoiceRules.Forecast` (pure) looks ahead:
>   - each booking's next month is its next unbilled month, or, before its first invoice, the month after its first-invoice period (`GetFirstPeriodAsync`);
>   - the 2.1 rules apply: customer, location, running, day pass, rent table, cycle, withholding tax, receivable;
>   - two bookings combine from the later of their next months, if both still run then;
>   - a booking with a rent table bills one row per bill, so their months move in step. (A first version also required quarterly periods to line up; on SAC400 that wrongly kept 592 and 598 apart, so it was removed.)
>
>   What only the bill can know (a deposit month, a pending one-time discount, a different tax rate) can still make one month separate. `CombinedInvoiceForecaster` reads the inputs and changes nothing. More than three reasons are cut to three plus "N more …".
> - **Booking page:** `GET api/booking/{id}` (staff only) carries the same four fields, worked out when read. They are left out of the JSON for customers and before the scripts have run.
> - **Unit tests:** 20 new (`CombinedInvoiceForecastTests`); 192 pass, and the 6 that fail are the known stale ones.
> - **`CMB_51_forecast_check` on SAC400: ALL PASS 16/16.**
>   - 592 → "will be combined with #598 from April 2027", and 598 → with #592 from April 2027.
>   - Today's bill rules give 598 alone. Once 592's March is billed, they give 592 + 598 for April, as forecast.
>   - 595 (no first invoice) is judged from March 2027, the month after its first-invoice period.
>   - The switch off and the customer option give their reasons, and the booking details carry the same answer.
>   - Nothing else changed.
> - **Not tested here:** a real conversion. It makes a booking, its schedule, deposit and invoices, which cannot be cleanly removed from SAC400. The agreement answer is a two-line wrapper around the same forecaster and `PutInto` (unit-tested). Phase 5 converts a real quotation.

### 3.2 PDF
- **New:** `dbo.WN_InvoiceBookings_GetByInvoice` (`CMB_45`). It returns the shares with booking number, space name, period and amounts.
- **Both** PDF builders must read it:
  - `InvoiceController.BuildStatementInvoicePdfDtoAsync`
  - `InvoiceDeliveryRetryService.BuildPdfDtoAsync`

  They build the same data today; keep them the same.
- `StatementInvoicePdfDto` gets a `Sections` list, and `StatementInvoicePdfGenerator` prints a section per booking and one total. Use the multi-room room lines as the layout model.
- An invoice without shares prints exactly as today.
- The 1Bill line follows the location's switch through the existing `InvoiceContentResolver` (OB_08), as for any invoice. Check it on a combined invoice at a location with 1Bill on and one with it off.

**Done when:** the PDF of a combined invoice shows both bookings and the right total, and an ordinary invoice's PDF is unchanged byte-for-byte in layout (compare one by eye).

> **Status 2026-12-15: done on SAC400.**
> - **`CMB_45`** `dbo.WN_InvoiceBookings_GetByInvoice` (deployed on SAC400) returns two lists:
>   - the shares, with booking, period, amounts and space name (the rooms of a multi-room booking, else its space);
>   - each line's booking, in the PDF's line order.
>
>   `WN_GetStatementInvoicePdfData` is unchanged: the builders pair the lines by position. It uses `FOR XML PATH`, because SAC400 is at compatibility level 130.
> - **One reader for both builders:** `InvoiceBookingsReader` (Infrastructure). It is called by `InvoiceController.BuildStatementInvoicePdfDtoAsync` and `InvoiceDeliveryRetryService.BuildPdfDtoAsync`.
>   - Before `CMB_45` runs, for an invoice with fewer than two bookings, or when the line counts do not fit, it sets nothing.
>   - If the read fails, it is logged and the PDF prints without sections.
> - **The PDF:** `StatementInvoicePdfDto.Sections` and `StatementInvoiceLineItemDto.BookingId` are new. `StatementInvoicePdfGenerator.TableRows` (pure) gives each booking a heading row ("Booking #592 - Office 345 (01 Apr 2027 to 30 Apr 2027)"), then its lines, then "Subtotal for booking #592". The totals block below is unchanged, with one total. Any other invoice gets exactly the old rows.
> - **Found and fixed on the way:** `InvoiceDeliveryRetryService.BuildPdfDtoAsync` threw on **every** invoice. It read the columns `PriceExclVat` and `VatAmount`, which the PDF procedure does not return, so every retried e-mail went without its PDF. It now reads the lines as the download path does. This bug was there before this work, from commit 16fb6fa6.
> - **Unit tests:** 10 new (`CombinedInvoicePdfTests`); 202 pass, and the 6 that fail are the known stale ones.
> - **`CMB_52_pdf_check` on SAC400: ALL PASS 52/52.**
>   - Invoices 599 and 86 print the same text, line for line, as the code before 3.2 (commit c66a379). Looked at by eye too.
>   - The April combined invoice shows #592 (Office 345) and #598 (Office 343), with subtotals 315,000 and 875,000 and one total of 1,190,000. The retry path gives the same.
>   - 1Bill:
>     - at location 1 (off), there is no 1Bill line;
>     - at location 2 (on), the line prints;
>     - with location 2 switched off, it goes.
>   - Nothing else changed.

### 3.3 Email
- In `SendInvoiceEmailCoreAsync` and in `InvoiceDeliveryRetryService`, the space name becomes the list of spaces with booking numbers, for example "Space A (#412), Space B (#430)".
- Use one helper for both, in the same place as `MultiRoomInvoiceRepository.RoomsLabelForInvoiceAsync`.
- **Done when:** the approval email of a combined invoice names both spaces.

> **Status 2026-12-15: done on SAC400.**
> - **One helper:** `InvoiceBookingsReader.SpacesLabelForInvoiceAsync`, next to the PDF reader of 3.2. It is used by `SendInvoiceEmailCoreAsync` (approve, send, auto-send) and the retry loop.
>   - A combined invoice gives "Office 345 (#592), Office 343 (#598)", in the invoice's order.
>   - A multi-room invoice still gives its rooms, through `RoomsLabelForInvoiceAsync`.
>   - Any other invoice keeps the space name from `WN_GetInvoiceEmailData`.
>   - If the combined read fails, the multi-room answer is used, and the e-mail still goes.
> - "The approval email" is the invoice e-mail sent on approval. `SendApprovalEmailAsync` is not used anywhere.
> - **Unit tests:** 4 new (`CombinedInvoiceEmailTests`); 206 pass, and the 6 that fail are the known stale ones.
> - **`CMB_53_email_check` on SAC400: ALL PASS 33/33.** No e-mail was sent: the e-mail service was a recording fake.
>   - Invoice 599 keeps its space name.
>   - On the send path and through the real retry loop, the combined invoice names both spaces with their booking numbers and has its PDF attached. Before 3.2's fix, the retry PDF always failed.
>   - The retry row ends Sent.
>   - Nothing else changed.

### 3.4 Invoice lists and approval queue
- Add a `BookingNumbers` column (for example "412, 430") to:
  - `WN_Invoices_GetList`, `WN_GetInvoicesListFiltered`, `WN_GetInvoicesList`
  - `WN_Invoices_GetApprovalQueue`, `WN_FeeReceipts_GetUnpaidInvoices`
- Searching by booking number goes through the view.
- **Done when:** both booking numbers find the invoice in each list.

> **Status 2026-12-15: done on SAC400.**
> - **`CMB_54_invoice_lists`** (deployed on SAC400) changes the five procedures. Each change is the lines marked CMB_54. The old texts are in `_undo_20261215`.
>   - **`BookingNumbers`** lists every booking the invoice bills, from `WN_vw_InvoiceBookings`: "592, 598" on a combined invoice, the booking's own number otherwise, and null without a booking.
>   - **Search:** a search that is only a booking number ("592", "#592", no leading 0) also finds every invoice of that booking, through the view. Every other search is unchanged. The approval queue has no search and only gets the column.
> - **C#:** four lists pass their rows through as dictionaries, so the column reaches the API unchanged. The fee-receipt list maps rows to a DTO, which gets `BookingNumbers`.
> - **Watch out on live:** on SAC400, `WN_GetInvoicesList` returns one result set, while its C# callers read a count first. Live very likely has a newer text, so rebuild that procedure from the live text, as the script header says. The same applies to any of the five that differ.
> - **Unit tests:** 2 new (`CombinedInvoiceListTests`); 208 pass, and the 6 that fail are the known stale ones.
> - **`CMB_55_lists_check` on SAC400: ALL PASS 114/114.**
>   - Before and after `CMB_54`, 17 calls give the same rows and columns; the timings are about the same. A booking-number search only adds invoices of that booking: "592" now also finds invoice 589.
>   - `BookingNumbers` equals the invoice's booking on every row.
>   - The combined invoice is found by "592", "598" and "#598" in every list, and through the C# paths of the Invoices page and the fee receipts. "597", "0598" and "5980" do not find it.
>   - After the clean-up, every list gives the snapshot again.

### 3.5 Booking pages and summaries (group B)
- `WN_GetBookingBillingSummary`, `WN_Booking_GetBillingSummary`, `WN_Bookings_GetList`, `WN_Bookings_GetListFiltered`, `WN_Customers_GetOverview` and `WN_Ceo_Records_Bookings` show the booking's **share**, never the header total.
- Add the offer readers found in 2.5.
- **Done when:** booking #430's page shows 30,000 for April, not 80,000.

> **Status 2026-12-15: done on SAC400.**
> - **Paid split (owner's decision, 15 Dec 2026):** a combined invoice's paid amount counts for each booking as paid × the booking's share ÷ the invoice total. It is for display only and is never posted. It is worked out in one place, the view below.
> - **`CMB_56_booking_invoice_shares_view`** (new view `WN_vw_BookingInvoiceShares`): every invoice per booking, with the columns named as on `WN_Invoices`.
>   - A combined invoice gives one row per booking with that booking's share: total, rent, discount, offer part and tax, no deposit, and paid and WHT times `ShareRatio`.
>   - Every other invoice is one row, exactly as it is.
> - **`CMB_57_booking_share_readers`** makes five readers read the view instead of `WN_Invoices` (the lines marked CMB_57):
>   - `WN_vw_BookingSummary`: paid, outstanding, last period and first unpaid due date. Through it, `WN_Bookings_GetList` / `_GetListFiltered`, `WN_Customers_GetOverview` and `WN_CreateAdvanceInvoice` get the shares too.
>   - `WN_GetBookingBillingSummary`: rent invoiced and paid.
>   - `WN_Ceo_Discounts` [1]: one row per booking.
>   - `WN_Booking_TransferPreview` / `TransferSpace`: "did this booking get the offer" now reads its own share.
>   - Not changed, with the reasons in the script header: `WN_Ceo_Records_Bookings` and the bookings lists' own read (first invoice only), and `WN_Booking_GetBillingSummary` (it reads tables that do not exist; nothing calls it).
>   - The old texts are in `_undo_20261215`.
> - **C#:**
>   - `DbRepository` paid amounts (cancel check, transfer) read the shares once the view exists. A payment on a combined invoice counts by share.
>   - `CeoDiscountsService` counts invoices by distinct id.
>   - The PDF prints each booking's offer in its section, and not in the totals.
>   - `GET api/invoice/{id}` lists the `bookings`, each with its share and offer. When there is no offer record, it and the approval queue add up the shares' offers.
> - **Unit tests:** 5 new (`CombinedInvoiceShareTests`); 213 pass, and the 6 that fail are the known stale ones.
> - **`CMB_58_shares_check` on SAC400: ALL PASS 135/135.**
>   - Before and after the deploy, 15 calls give the same results: every booking summary, billing summary, bookings list, customer overview, six CEO periods, the transfer previews and the C# paid amounts.
>   - With the combined invoice:
>     - **Done when, on SAC400's data:** 592's page shows 315,000 for April and 598's shows 875,000. The old code gave 1,190,000 and nothing.
>     - Half, odd and full payments split by share and add up.
>     - The CEO discounts count the invoice once.
>     - The transfer offer is per booking.
>     - The invoice detail, the approval queue and the PDF are right.
>   - The first run had one difference, on the customer overview, right after the deploy. It is row order: that procedure's timeline ends `ORDER BY SortOn` with no tie-breaker. It did not repeat in six rounds (three on fresh plans), and the rerun passed in full. Integrity is identical to the baseline.
> - **Note:** CMB_56/57 were first deployed by another session without a before-snapshot. They were undone from the undo copies (the texts were checked to be identical), the snapshot was taken, and they were deployed again.

### 3.6 Customer bills
- `BookingService.GetMyBillsAsync` (`api/invoice/my`) returns a combined invoice once, with both spaces.
- The door-suspension notice names every booking on it.
- **Done when:** a test customer sees one bill with both spaces and the right balance.

> **Status 2026-12-15: done on SAC400 (C# only, no script).**
> - **One bill:** a combined invoice was already one row in `api/invoice/my`, but it named only the header booking's space.
>   - Now it carries `IsCombined`, `BookingIds` (592, 598) and `SpaceName` "Office 345 (#592), Office 343 (#598)".
>   - Total, paid and balance are the whole invoice's: the customer pays it once.
>   - Its bookings never get a separate challan bill.
>   - The bookings are read by `DbRepository.GetCombinedInvoiceBookingsDbAsync`, through the same reader as the PDF.
> - **Door notice:**
>   - The bill shows `AccessSuspended` when any booking on it is suspended for it, not only the header booking.
>   - In `booking/my`, a booking suspended for a combined invoice is told "invoice … , which covers Office 345 (#592), Office 343 (#598), is unpaid".
>   - The suspension itself was already per booking (CMB_19).
> - **Unit tests:** 2 new (`CombinedInvoiceBillsTests`); 215 pass, and the 6 that fail are the known stale ones.
> - **`CMB_59_bills_check` on SAC400: ALL PASS 33/33.**
>   - **Done when:** the test customer sees one bill with both spaces and the right balance (1,190,000, then 595,000 when half paid). The due total grows by it once, and every other bill is unchanged.
>   - The door notice was tested with a faked suspension, so nothing was written that a suspension job could act on.
>   - After the clean-up, the bills and bookings are exactly as before. Integrity is identical to the baseline.


### 3.7 Hand-over note for the front ends
Write `Tasks/combined_invoice_frontend_changes.md`, listing every new or changed API field from this phase. The staff site and the customer app are separate projects and were not reviewed for this plan.
- **Done when:** the note is complete and the owner has passed it on.

> **Status 2026-12-15: note written** (`Tasks/combined_invoice_frontend_changes.md`): the switch, the customer option, the booking-time message, the two buttons, `bookingNumbers` and booking-number search, the invoice detail `bookings` and offers, per-booking amounts, the customer bills and door notice, and a checklist per screen. Waiting for the owner to pass it on.

---

## Phase 4: Ending a booking and other features

### 4.1 End booking
In `BookingEndService.EndAsync`, when the invoice removed by the end plan is combined (`IsCombinedAsync`):
- **Do not** call `_invoicer.CreateAsync` for the ending booking alone.
- Call `CombinedInvoiceBuilder.TryBillAsync` in "exact period" mode. It rebills the month for **every** booking that was on the removed invoice, with the ending booking's rows cut to its end date. The cut rows are already written by `ApplyStopAsync`.
- The new invoice gets a new number and **a new due date**, and goes to approval.
- If the rebuild fails, add the error to the end's result and log it. The month stays unbilled, so the next billing run bills it. A test must prove it is not lost.
- **Cancelling the end:** the existing undo removes the rebilled invoice. The month is then billed again by the builder as one invoice.

**Done when:** every row of the table "When one booking ends" in the design plan passes on SAC400.

> **Status 2026-12-15: done on SAC400 (C# only, no script).**
> - **What already worked:** the end finds a combined invoice under every booking on it (through `WN_vw_InvoiceBookings`), and deleting or cancelling it frees the month for every booking, because every billing path treats a row on a deleted invoice (status 40) as unbilled.
> - **The change:** the re-bill goes through `RecurringInvoicer` as before, not straight to the builder, because the builder is in the API project and `BookingEndService` is in Application.
>   - With an exact period, the invoicer now checks the period first, then calls `TryBillAsync` in `ExactPeriod` mode. That rebuilds the month as one invoice for every booking that combines in it, with the ending booking's cut row.
>   - Not combined: the booking is billed alone, as before. The builder fails: nothing is billed, the error goes into the end's result, and the next billing run bills the month.
>   - So `BookingRoomEndService` (4.2) uses the same path without a change of its own.
> - **End dated today:** the builder judged "running" by today, so a booking ending today was left off. In `ExactPeriod` mode it now judges by the day before the month starts, when that is earlier. The invoice is still dated today.
> - **`CMB_60_end_check` on SAC400: ALL PASS 94/94.** The real `BookingEndService` runs, with door removal faked. Seven cases:
>   - not approved: rebuilt as one invoice;
>   - approved and unpaid: replaced with a new number;
>   - part paid: flagged, nothing rebuilt;
>   - ended before billing: the next invoice has both bookings;
>   - rebuild blocked: the error is recorded, and the month is billed later as one invoice;
>   - ended today;
>   - switch off: exactly as before.
>   - Cancelling the end removes the rebuilt invoice; the month is then billed again as one invoice.
>   - After each case everything is put back. The schedule and bookings checksums equal the ones taken before the run.
> - **Regression:** `CMB_47` 53/53, `CMB_48` 35/35 and `CMB_49` 49/49 pass. `CMB_49` E now expects a combined re-bill. Integrity is identical to the baseline. Unit tests: 215 pass, and the 6 that fail are the known stale ones.
> - **Seen, not changed:** cancelling an end re-inserts the booking's later schedule rows with new Ids. A removed invoice keeps its voucher, as a single invoice does today.

### 4.2 End one room of a multi-room booking
Same change in `BookingRoomEndService` when the invoice it removes is combined.
- **Done when:** ending one room of a multi-room booking that is on a combined invoice rebuilds the combined invoice correctly.

> **Status 2026-12-15: code done (shared with 4.1); the SAC400 run waits for test data.**
> - `BookingRoomEndService` reads invoices through `WN_vw_InvoiceBookings` (ending and cancelling), so it finds a combined invoice under any booking on it.
> - It re-bills each removed month through `RecurringInvoicer` with an exact period, in period order. Since 4.1 that rebuilds the month as one combined invoice, with the ended room cut. No change was needed in the room-end code.
> - **Not run on SAC400:** SAC400 has no running multi-room booking. The only ones are cancelled, with no room schedule, as already noted in 2.2 and 2.5. The run is Phase 5 test 33 (with test 11), once a multi-room test booking is made there.

### 4.3 Customer change and transfers
- **Customer change** (`WN_BookingCustomerChange_Run`, MRQ_14 text): refused while the booking is on an unpaid combined invoice, with a message naming the invoice.
- **Transfers:** their unpaid-invoice checks already read the view (1.3). Only the messages change, to name the invoice.
- **Done when:** both refusals appear on SAC400 with clear messages.

> **Status 2026-12-15: done on SAC400 (script CMB_61, C#).**
> - **Customer change:** already done in phase 1 (CMB_28). It is refused in both modes, and the message names the invoice.
> - **Transfers:** `CMB_61_transfer_messages.txt` adds `dbo.WN_CombinedInvoiceBlockNote` and appends its sentence to the refusal of seven transfer procedures: " Invoice INV-REC-C592-20270401 is one invoice for bookings #592, #598: it must be paid in full before any of them can be transferred."
>   - The note is empty when no unpaid combined invoice blocks, so every other refusal reads exactly as before.
>   - The room-transfer preview returns it as a new last column. `RoomTransferRepository` reads it when present, and `RoomTransferRules` adds it to its "Transfer blocked" line.
>   - Built from the SAC400 texts after CMB_57. Undo copies: `_undo_20261215/<procedure>_before_CMB_61.txt`. On SAC400 the only differences from them are the CMB_61 lines.
> - **`CMB_62_transfer_messages_check` on SAC400: ALL PASS 51/51.** Each procedure runs inside a transaction that is always rolled back.
>   - Without a combined invoice, every refusal is unchanged.
>   - With one, the preview, space transfer, customer request, accept and finalise all name it, and the customer change refuses in both modes.
>   - Paid in full, the note is gone.
> - **Unit tests:** 3 new (`CombinedInvoiceTransferTests`); 218 pass, and the 6 that fail are the known stale ones. Integrity is identical to the baseline.
> - **Not run on SAC400:** the two room-transfer procedures, which need a multi-room booking (Phase 5). Their text was checked.

### 4.4 Custom invoice replacement
`WN_CustomInvoice_GetReplaceable` leaves out combined invoices, and `WN_CustomInvoice_Insert` refuses one with a message.
- **Done when:** a combined invoice cannot be chosen for replacement.

> **Status 2026-12-15: done on SAC400 (script CMB_63).**
> - `WN_CustomInvoice_GetReplaceable` was already done in phase 1 (CMB_30).
> - `CMB_63_custom_invoice_replace.txt` adds one block to `WN_CustomInvoice_Insert`, right after "not found": replacing a combined invoice is refused with "Invoice X is one invoice for bookings #598, #592, so a custom invoice cannot replace it.", before anything is written. It comes before the "does not belong to this booking" check, so the other booking gets the same reason. Undo copy: `_undo_20261215/WN_CustomInvoice_Insert.txt`.
> - **`CMB_64_custom_invoice_check.txt` on SAC400: ALL PASS 6/6, all rolled back.**
>   - Not combined: replaced as before.
>   - Combined: refused for either booking, and not offered in the list.
>   - Nothing was kept. Integrity is identical to the baseline.

### 4.5 Security deposit adjustment
The deposit adjustment procedures (MRQ_53 to MRQ_56 text) cap a booking's deposit used on a combined invoice at that booking's share balance.
- **Done when:** the cap applies on SAC400.

> **Status 2026-12-15: done on SAC400 (script CMB_65).**
> - **The cap.** New function `dbo.WN_SDA_CombinedShare(invoice, booking, request to leave out)`. What a booking's deposit may pay of a combined invoice is the smaller of:
>   - its share net of WHT, less its own open or approved requests on the invoice;
>   - the invoice balance, less the other bookings' pending requests.
>
>   It counts what each booking's deposit paid, not the display split of PaidTotal. With the display split, repeated requests from one booking could pay the whole invoice from that one deposit.
> - **`WN_SDA_Context`.** Every booking on a combined invoice now sees it, not only the header booking, with NetAmount set to its cap. Three new last columns: IsCombined, InvoiceNetAmount, CombinedBookings. A WHT combined invoice is listed only when the booking can pay all of it.
> - **`WN_SDA_Request_Create`.**
>   - Any booking on the invoice may ask.
>   - Today's request asks for the booking's share; a room-end adjust may ask for at most the share.
>   - Clear refusals, naming the invoice and its bookings: nothing left for this booking, a WHT invoice, and an amount above the share.
> - **`WN_SDA_Request_Decide`.**
>   - Re-checks the cap.
>   - A share payment makes the invoice Partial, with a part receipt and a top-up for that booking alone.
>   - The last payment renews every booking's access cards, as CMB_32 does.
> - **Index `UX_WN_SDA_OpenPerInvoice`.** Rebuilt on (InvoiceId, BookingId), keeping its name and filter. The test found that the old index allowed only one open request per invoice. An ordinary invoice still gets one.
> - **Unchanged:** ordinary invoices, refunds and rejections.
> - **Undo copies:** `_undo_20261215/WN_SDA_Context.txt`, `WN_SDA_Request_Create.txt` and `WN_SDA_Request_Decide.txt`.
> - **`CMB_66_deposit_share_check` on SAC400: ALL PASS 64/64, every case rolled back.**
>   - Two bookings pay their shares in turn.
>   - A cash payment between request and approval is caught.
>   - Room-end adjusts below and above the share.
>   - Deposit too small, a WHT invoice, a booking not on the invoice, nothing left.
>   - The WHT split adds up exactly.
>   - Refund and reject work as before.
>   - Nothing was kept. Integrity is identical to the baseline.

### 4.6 One-time discount
- Find how a one-time discount reaches an invoice in the billing job today.
- Make it reduce only its own booking's share, and keep the voucher balanced.
- **Done when:** a one-time discount on #430 changes only #430's share and credits.

> **Status 2026-12-15: done on SAC400 (script CMB_67, API change in `CombinedInvoicing.cs`).**
> - **How a one-time discount reaches an invoice today.**
>   - `WN_Invoices_Insert` step 13.0 claims at most one pending discount of the invoice's booking. It works out the amount from that invoice's room rent and takes it off the room rent: DiscountTotal goes up, GrandTotal goes down.
>   - Step A2 marks the discount Applied and writes a negative "One-Time Discount (...)" rent line and an audit row.
>   - `WN_UpdateInvoiceBreakdown` keeps the discount when its caller passes the totals from before the discount.
>   - On a combined invoice step 13.0 would only see the header booking, with the whole invoice as the base.
> - **CMB_67 adds three objects and changes nothing else:**
>   - `WN_CombinedInvoice_PendingOneTimeDiscounts`: step 13.0's matching rule. Invoice #N is counted through the view, as `WN_OneTimeDiscounts_Create` numbers invoices.
>   - `_ClaimOneTimeDiscount`: works out the amount from the booking's share figures, exactly as step 13.0 does, and marks the discount Applied with no invoice yet.
>   - `_FinishOneTimeDiscount`: links the discount to the invoice, writes the step A2 line tagged with the booking, and writes the audit row.
> - **Builder.**
>   - Step 5.0 claims each booking's one waiting discount before `WN_Invoices_Insert`, so that procedure finds nothing left for the header booking. The amount comes off that booking's share only (`CombinedInvoiceShares.ApplyOneTimeDiscount`) and the sums follow.
>   - Step 5.5b finishes each discount after the share rows are written.
>   - A booking with two or more matching discounts is still billed on its own, because `WN_Invoices_Insert` would claim the second one against the whole invoice.
>   - Without CMB_67 on the database, the builder works as before.
> - **"My bills"** (`DbRepository`, the customer's invoices) now adds up the discounts on an invoice instead of taking the top one.
> - **Not changed (pre-existing):** a deleted invoice does not put its discount back to Pending. This is the same for every invoice.
> - **Tests.**
>   - 5 unit tests (`CombinedInvoiceOneTimeDiscountTests`).
>   - **`CMB_68_one_time_discount_check` on SAC400: ALL PASS 31/31.** 598 gets 10% on its invoice #3 (82,500) and 592 gets PKR 5,000 for April. Each share carries only its own discount, each booking gets its own line, and the voucher credits rent per share and balances. Both discounts are Applied to the invoice with an audit row each. A discount aimed at another invoice number stays Pending.
>   - The test invoice was removed and integrity is identical to the baseline.
>   - CMB_47 case 5 now checks that two discounts keep a booking out: 53/53. CMB_48 35/35, CMB_49 49/49, CMB_60 94/94.
>   - The first CMB_68 run's clean-up hit `FK_WN_OneTimeDiscounts_AppliedInvoice`, because the discounts must go before the invoice. Its test invoice was removed by hand, with a guard, and the harness now deletes the discounts first.
>   - That run also showed that `CHECKSUM_AGG` misses the same change on two rows. The harness now checks each schedule row on its own.

### 4.7 Integrity checks
Add these to `Database/Diagnostics_Invoice_Integrity.txt`, read-only:
- shares add up to the header;
- voucher credits per head equal the shares;
- no booking month is on two live invoices;
- no combined invoice carries a deposit.

**Done when:** all checks pass on SAC400.

> **Status (4.7): done on SAC400.**
> - **Checks 16–19** were added at the end of `Database/Diagnostics_Invoice_Integrity.txt`. They are read-only: a summary of counts, then the detail rows for each check.
>   - 16: the shares' total, room rent, service and tax add up to the header.
>   - 17: the voucher's credit per account equals what the shares give that account (rent, service and tax heads, FULL JOIN both ways).
>   - 18: a booking's months on a combined invoice are not on another live rent invoice (types 1, 2, 3, 6; not custom; not 5, 40 or 86). The check reads each booking's own months through `WN_vw_InvoiceBookings`.
>   - 19: no combined invoice carries a deposit.
>   - Deleted invoices (status 5) are left out. The amounts tolerate under a paisa.
> - **On SAC400 all four are 0**, and the detail sets are empty: no combined invoice exists there now.
> - **`CMB_69_integrity_check` on SAC400: ALL PASS 15/15.** It reads the summary block from the file as it stands and runs it in one transaction that is always rolled back. Invoice 599 is made combined (598 and 592) with matching shares: nothing found. Then each case breaks one thing, and only its own check counts it:
>   - a share total off by 1;
>   - a share's service on the wrong account;
>   - a voucher credit changed;
>   - 598's months overlapping invoice 598 (counts both invoices);
>   - a deposit on the invoice.
>
>   Under a paisa, a different rent split with the same totals, and a deleted invoice find nothing. A cancelled one is still checked by 16, 17 and 19. After the rollback the integrity check is identical to the baseline.
> - **Found, not changed (pre-existing):** a wider overlap query finds 4 pairs of live rent invoices with overlapping months on SAC400:
>   - booking 365: invoices 233 and 234;
>   - booking 568: invoice 459 with 473, 475 and 476.
>
>   They are not combined invoices, so check 18 (scoped to combined invoices) does not report them, and the older check 9 misses them too. They should be looked at separately.

---

## Phase 5: Extensive test on SAC400 (the test environment)

SAC400 is the test environment. **Nothing reaches `main` until every test below has passed on SAC400 and the owner has reviewed the results.** Testing is not only at the end: every phase is tested on SAC400 before the next one starts (each "Done when"). This phase tests everything together.

> **Status 2026-12-16: 5.1–5.7 done on SAC400. 5.8 and the owner's review are still open.** Full record: `Tasks/combined_invoice_test_results.md`.
> - **`CMB_70_phase5_check`: ALL PASS 88/88.** It runs the real API in the test process against SAC400.
>   - Nothing leaves the machine: e-mail, doors and EzPay are fakes, and door runs are rolled back.
>   - Two passes: switch off, then switch on with customers A–E and 17 bookings made through the real quotation-to-booking path.
>   - SAC400 is copied first and restored after each pass, then verified identical.
>   - Tests 5, 28, 36 and 37 are covered by the earlier harnesses. Tests 12 and 14 are covered by unit tests: the day pass cannot be saved on SAC400 (finding F1), and no booking has a transfer credit.
> - **Defect found and fixed (test 34):** the combining rules ignored an issued notice. The fix:
>   - `CombineCandidate.NoticeExitDate`, read in `CombinedInvoiceRepository` as the billing job reads it;
>   - `CombinedInvoiceRules` leaves a booking out of a month that starts after the exit date, in both `Decide` and `Forecast`.
>
>   Retested with 3 new unit tests, CMB_70, and the regression harnesses.
> - **Corrections to the test list below**, following the agreed rules:
>   - 19: pressing again bills the next month, as for any booking with a rent schedule.
>   - 21: after a failed combined invoice, the booking is billed on its own (2.x: billing never stops).
>   - 30: "cancelled" is status 40, as `WN_Invoices_CancelById` writes.
>   - 15: a WHT invoice's voucher has no WHT debit line, for an ordinary WHT invoice as well.
>   - 24: a monthly invoice cannot be left part-paid through the API, because a part payment pays the whole Room Rent head.

### 5.1 How tests are run and recorded
- Test customers and bookings are made on SAC400 through the normal screens and API (quotation, agreement, conversion), not by inserting rows by hand, so the test follows the real path.
- For every test, record in `Tasks/combined_invoice_test_results.md`:
  - the test number, the bookings and invoices used;
  - what was expected and what happened;
  - pass, or the defect, its fix and the retest.
- After every test that makes or changes an invoice, run `Database/Diagnostics_Invoice_Integrity.txt` (with the 4.7 checks). It must stay clean.
- Each test checks all of these, not only the invoice:
  1. the invoice header, lines and shares;
  2. each booking's rent schedule marks;
  3. the voucher and ledger lines (debits equal credits, right heads);
  4. the customer ledger;
  5. the PDF and the email;
  6. the booking pages and the customer's bills;
  7. door access;
  8. the 1Bill number.
- When a defect is fixed, the tests touching that area run again, not only the one that failed.

### 5.2 Automated tests
- `dotnet test`: every test passes, old and new.
- Unit tests for the rules (2.1), the builder's figures and the end-of-booking plan (4.1), including rounding with odd amounts (for example 33,333.33 split over months).

### 5.3 Combining

| # | Test | Expected |
|---|---|---|
| 1 | Two bookings, same customer and location, same month | One invoice, one number, two shares, totals add up |
| 2 | Three bookings | One invoice, three shares |
| 3 | Second booking starts mid-month (part month) | Its first invoice stays separate; combined from the next full month |
| 4 | Bookings at two locations | Two separate invoices |
| 5 | One booking without a rent schedule | Separate, and the booking page says why |
| 6 | Different withholding tax settings | Separate, with the reason |
| 7 | Different billing cycles | Separate, with the reason |
| 8 | Different receivable accounts (like WN00003 at location 2) | Separate, with the reason |
| 9 | Customer marked "keep invoices separate" | Separate |
| 10 | Switch off | Billing exactly as today, nothing combined |
| 11 | Multi-room booking plus a single-room booking | One invoice; the multi-room share has its room lines |
| 12 | Day pass plus a monthly booking | Day pass never combined |
| 13 | Bookings with offers and a one-time discount | Each discount only on its own booking's share |
| 14 | Booking with transfer credit | Credit taken only from its own share |
| 15 | Withholding tax customer with two WHT bookings | One WHT invoice; voucher with the WHT debit line balances |

### 5.4 Billing job and manual buttons

| # | Test | Expected |
|---|---|---|
| 16 | Billing job on the generation day with two eligible bookings and one ordinary one | Exactly two invoices; no booking billed twice; no month billed early |
| 17 | Billing job run twice in a row | The second run makes nothing |
| 18 | Billing job and a manual "generate" pressed at the same moment | One invoice only (locks) |
| 19 | "Generate recurring invoice" on one booking of a pair | The combined invoice; pressing again says it already exists |
| 20 | "Generate next invoice" on one booking of a pair | The combined invoice, waiting for approval |
| 21 | A failure inside the builder (forced on SAC400, for example a missing account) | Nothing saved: no invoice, no shares, no marks, no voucher |

### 5.5 Approval, payments and door access

| # | Test | Expected |
|---|---|---|
| 22 | Approve, reject, revert a combined invoice | Same as an ordinary invoice; the email names both spaces |
| 23 | Full payment by fee receipt | Paid; both bookings' doors stay open |
| 24 | Part payment | Balance right; both bookings treated as today's part payment rule |
| 25 | Payment through 1Bill/EzPay | Paid against the one invoice |
| 25a | Combined invoice at a location with 1Bill on | One 1Bill number; the PDF and email show the 1Bill line |
| 25b | Combined invoice at a location with 1Bill off | Still combined and sent; no 1Bill number, no 1Bill line |
| 25c | 1Bill switched off after a combined invoice got its number | The number stays payable |
| 26 | Unpaid past due + 7 days | Both bookings blocked; paying opens both |
| 27 | Void a receipt | Invoice unpaid again; doors follow |
| 28 | Security deposit adjustment on a combined invoice | Capped at that booking's share |

### 5.6 Ending, transfers and other changes

Every row of the "When one booking ends" table in the design plan, plus:

| # | Test | Expected |
|---|---|---|
| 29 | End one booking: combined invoice not yet approved | Rebuilt the same day with the remaining booking and the ended booking's part month |
| 30 | End one booking: invoice sent, unpaid | Cancelled; new invoice number; new due date; back to approval |
| 31 | End one booking: invoice paid | Flagged for staff; nothing changed by itself |
| 32 | Cancel the end | Month billed again as one invoice |
| 33 | End one room of a multi-room booking on a combined invoice | Rebuilt correctly |
| 34 | Notice period issued on one booking | That booking stops combining after its exit date |
| 35 | Room transfer or space transfer with an unpaid combined invoice | Refused with a message naming the invoice |
| 36 | Customer change on a booking with an unpaid combined invoice | Refused with a message |
| 37 | Custom invoice replacing a combined invoice | Refused |
| 38 | After one booking ends, next month | Ordinary invoice for the remaining booking only |

### 5.7 No change for everyone else
- Before switching anything on, take a snapshot on SAC400: every booking's next billing month, invoice lists, booking summaries, door-access candidates and customer bills.
- After all scripts and the new API are on SAC400 **with the switch off**, compare again. Every result must be the same.
- Run the billing job with the switch off and check it makes the same invoices as before.

### 5.8 Running time
- Leave the billing job running with the switch on for test customers through **one full generation day (the 15th), one approval cycle and one door-access run**.
- Check the job's log for every combined invoice and for errors.

**Done when:** every test above has passed and is recorded, the integrity checks are clean, the "no change" comparison (5.7) is identical, and the owner has reviewed `Tasks/combined_invoice_test_results.md`. Only then does phase 6 start.

---

## Phase 6: Merge and go live

These steps happen **only after the owner says to merge**.

### 6.1 Merge
1. Merge `main` into `feature/combined-invoice` and run `dotnet test` again.
2. Merge the branch into `main` with a merge commit, as the other features were.

### 6.2 Live run order
Write `Database/CombinedInvoice/RUN_ORDER_LIVE.txt`, in the same style as the multi-room one:
1. Before each script, compare it with the live object and save the live text.
2. Run `CMB_01` and `CMB_02`, then the phase 1 procedure scripts (1.3), then `CMB_40` to `CMB_45`.
3. Deploy the API.
4. Run `CMB_41_check_resolver.txt` and `CMB_39_compare.txt` on live.

### 6.3 Pilot and full rollout
1. Mark every customer "keep invoices separate", except two or three agreed pilot customers.
2. Turn `CombineInvoices` on.
3. Watch one full billing month: check every combined invoice's PDF, voucher, payment and door access, and run the integrity checks daily.
4. If the month needed no corrections, remove the "keep separate" mark from everyone (one script, owner's approval).

### 6.4 Undo
- Turn `CombineInvoices` off: no new combined invoices are made, and billing returns to one invoice per booking.
- Combined invoices already sent stay payable as normal invoices.
- The phase 1 changes stay: with the switch off they behave as today.

---

## Order of work at a glance

| # | Step | Depends on |
|---|---|---|
| 0.1–0.3 | Ledger answer, live counts, inventory | none |
| 1.1–1.5 | Tables, view, coverage queries, review | 0.3 |
| 2.1–2.2 | Rules, repository | 1.1 |
| 2.3–2.4 | Account function, combined voucher | 1.1, 0.1 |
| 2.5–2.8 | Builder, job and manual hooks, switch | 2.1–2.4, 1.3, 1.4 |
| 3.1–3.7 | Booking message, PDF, email, lists, pages, customer bills, front-end note | 2.5 |
| 4.1–4.7 | Ending, customer change, transfers, replacement, deposits, discounts, checks | 2.5 |
| 5 | Full test on SAC400 | all above |
| 6 | Merge (on the owner's word), live run, pilot, rollout | 5 |

Phases 3 and 4 can be built in parallel once 2.5 is done.

---

## Addition: super admin preview of a month (17 December 2026)

Branch `feature/combined-invoice-preview` (API and WorkNest_FE). No database script.

- **API:** `GET api/admin/combined-invoices/preview?month=yyyy-MM` (super admin; default next month; this month to 12 ahead). Read only.
  - `ICombinedInvoiceRepository.GetPreviewRowsAsync`: every running monthly booking of customers with two or more, read by the same SELECT as `GetCandidatesAsync` (now shared), plus the customer's name, location, space and "keep separate" option.
  - `CombinedInvoicePreview.Build` (pure): per customer and location, each booking's `CombinedInvoiceRules.Forecast`, so it says what the booking page says. A booking is on the month's combined invoice when its forecast month is that month or earlier and neither it nor its partner has ended or left by then. Status per booking and customer: combined, later (with the month), separate (with the reason).
  - **The switch is taken as on**, so the page shows what turning it on would do; the answer says whether it is on. It works before the CMB scripts have run (the option then reads false).
- **Page:** Administration → Combined Invoices Preview (`/admin/combined-invoice-preview`), with a month picker and filters.
- **Tests:** `CombinedInvoicePreviewTests` (15). `CMB_75_preview_check` on SAC400, 2026-12-17: ALL PASS 7/7. The 33 rows equal `GetCandidatesAsync`'s, and match a direct count. Read in 425 ms. January to March 2027: 4 groups, none combined; WN00003's #592, #598, #844 and #845 combine from May 2027.
- **Reasons, after the browser test:** a booking left off an invoice showed the booking page's full "Not combined: …" text, which repeats one reason per booking. The preview now gives one sentence: against a booking on the month's combined invoice, else one that could combine, else the first. A booking's own problem (no rent schedule, kept separate) is unchanged. 2 more tests (17).
- **Browser test, 17 December 2026** (`CMB_75_preview_check/preview_browser.mjs`, Chromium, on CMB_71's host with the Phase 5 data on SAC400): **ALL PASS 29/29**.
  - Menu entry, default month January 2027. January was already billed by the host's job, so 0 are combined and 6 later, from February.
  - February: 5 customers, 5 combined invoices, 12 bookings. A's two locations, B, C and E combined; D kept separate; A6, A7 and A8 each with one reason.
  - The filters, May for WN00003, a past month (the API's message, 400), the switch-off banner with the same answer, 401 without a token, no other API error.
  - Afterwards SAC400 was restored and verified identical. `CMB_75` 7/7 again; the full suite has 289 passing and the 6 known failures.
