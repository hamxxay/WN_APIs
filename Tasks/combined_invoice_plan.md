# Combined invoice for a customer with two or more bookings: plan

**Status:** draft for approval, 15 December 2026. Nothing has been built. This replaces the earlier draft (combined bill over separate invoices).

Sections 1 to 4 describe the behaviour and need the owner's approval. Sections 5 to 9 are for the developer.

## 1. What we are building

When a customer with a running booking books another space, the second space becomes **its own booking with its own booking number**. It has its own quotation, agreement, deposit, rent schedule, start date and end date. Nothing about the bookings is merged.

Only the monthly invoice is shared: the customer gets **one invoice with one invoice number** covering all their running bookings. When a booking ends, the invoice carries on with only the bookings still running.

### How it works

- The combined invoice is a **normal invoice**. Approval, email, 1Bill, payments, fee receipts and the sales tax invoice work on it exactly as they do today.
- A new table records **which booking each part of the invoice belongs to**: booking number, period, rent, discount, service charge, tax and total.
- Wherever the system asks which invoices cover a booking (billing, door access, ending a booking), it reads that table as well as the invoice's own booking field.

### Rejected designs

- **A combined bill over separate invoices per booking.** Approval, 1Bill, payments and receipts would all have had to work on groups and split money between invoices.
- **Adding the new space as a room of the running booking.** Rejected by the owner: each booking keeps its own number.

## 2. Rules

### When invoices are combined

| Rule | Detail |
|---|---|
| Automatic | Starts on its own when a second booking is booked for the same customer (see "How it starts" below). No action is needed from staff. A third or later booking joins the same way. |
| Same customer, same location | Bookings at different locations are invoiced separately. |
| Same month | Every booking's rent schedule month on the invoice is the same calendar month. A booking that ends on the 20th still combines. |
| Rent schedule required | Each booking needs a rent schedule. Older bookings without one are invoiced separately until they are given one. |
| Same withholding tax setting and billing cycle | Otherwise they stay separate. |
| Same receivable account | The bookings' receivable accounts (found as `WN_Invoices_Insert` finds them) must be the same, so one receivable debit is always right. Otherwise they stay separate. This happens: on SAC400, two bookings of one customer at location 2 use 2779 and 2829. |
| Monthly rent only | First invoices (deposit, part month, advance rent), day passes, surcharges, custom invoices and transfer invoices stay separate. |
| Only one booking due | The customer gets an ordinary invoice, exactly as today. |

Two controls: a system-wide on/off switch, used only during rollout, and a "keep invoices separate" option per customer, off by default. Once rolled out, every customer is combined automatically unless staff tick that option.

### How it starts

1. Staff book the second space for the customer as usual: quotation, agreement, conversion to a booking. Nothing new is asked.
2. When the booking is made, the system checks it against the customer's other running bookings with the rules above.
3. **If they can be combined:** the booking page and the confirmation shown to staff say "Monthly invoices for this booking will be combined with booking #412 from May 2027." The booking's first invoice goes out on its own, as today.
4. **If they cannot:** the booking page says why, for example "Not combined with #412: booking #412 has no rent schedule" or "different location". Staff can fix the cause (for example by adding the rent schedule) and combining then starts by itself at the next billing.
5. From the first month both bookings are due together, billing makes one invoice for both without anyone starting it.

Nothing is stored when the booking is made. Billing checks the rules again every month, so a booking that ends, is transferred or changes customer is handled at the next invoice.

### Example

Booking #412 is Space A at 50,000 a month. Booking #430 is Space B at 30,000 a month, starts 15 March and ends 20 June. Tax and deposit are left out.

| Month | #412 Space A | #430 Space B | What the customer receives |
|---|---|---|---|
| March | 50,000 | 15,000 (part month) | Two invoices. #430's is its first invoice, with the deposit. |
| April, May | 50,000 | 30,000 | One invoice: **80,000**, showing both booking numbers |
| June | 50,000 | 20,000 (20 days) | One invoice: **70,000** |
| July onwards | 50,000 | none | One ordinary invoice for #412: **50,000** |

**Late bookings:** invoices are made from the 15th of the month before. If #412's April invoice was already made when #430 is booked, #430's April rent goes out on its own invoice and combining starts in May. An invoice is never recalled to add a booking. If #430's first invoice covers advance months, combining starts after them.

### When one booking ends

| Situation | What happens |
|---|---|
| Ends before the next invoice is made | The next invoice has only the running booking, plus any days used by the ending one. |
| Invoice made but not yet approved | It is deleted and rebuilt the same day: #412 unchanged, #430 cut to its end date. The customer never saw the old one. |
| Invoice sent, nothing paid | It is cancelled and replaced with a **new invoice number**: #412 unchanged, #430 cut to its end date. It goes through approval again and gets a **new due date**, worked out the same way as for any new invoice, so the 7 days before doors are blocked start again. This is today's rule for a single booking. |
| Invoice paid or part paid | It stays as it is and is flagged for staff to settle, as today. |
| End is cancelled | The month is billed again for both bookings, as one invoice. |
| #430 still owes money after ending | The amount stays due on the old invoice. It is not moved to new ones. |

### Payments and door access

- A payment is recorded on the one invoice, exactly as today. Nothing is split.
- If the invoice is unpaid 7 days past its due date, **both** bookings' doors are blocked. Paying it unblocks both.
- A part payment keeps both open, because a part-paid invoice does not block doors today.

## 3. What changes on screen

**Customer**
- The bills list shows one invoice, naming both spaces and both booking numbers.
- The PDF has a section per booking (booking number, space, period, rent, service charge, tax) and one total to pay.

**Staff**
- The invoice list shows one row naming both booking numbers.
- Searching or filtering by either booking number finds the invoice.
- Each booking's page lists the invoice, showing that booking's own share of the amount.
- Approval, receipts and 1Bill are unchanged.
- **1Bill only where it is switched on** (owner, 15 December 2026). A combined invoice gets a 1Bill number only if its location has 1Bill on (`WN_Locations.OneBillEnabled`, script OB_08). At other locations invoices are still combined, but have no 1Bill number or 1Bill line, and are paid by that location's other payment methods. Nothing new is built for this: the combined invoice is a normal invoice carrying its location, so OB_08's existing check in `WN_OneBill_GetPending` and `WN_OneBill_ClaimInvoice` already applies. If the switch is turned off later, an invoice that already has a number keeps it and can still be paid with it, as today; `WN_OneBill_RecordPayment` does not check the switch.
- The customer page has the "keep invoices separate" option.

**Accounts**
- One invoice and one voucher.
- **One receivable**: the customer is debited once with the invoice total, and the customer ledger has one entry.
- **Different heads**: each booking's rent, services income and sales tax are credited to that booking's own accounts. Two spaces of different types post to their own heads.

Example voucher for the April invoice (support charges and tax are made-up figures):

| Account | Debit | Credit |
|---|---|---|
| Accounts receivable (customer) | 81,920 | |
| Rent: Space A's head (#412) | | 42,000 |
| Services income: Space A's head (#412) | | 8,000 |
| Rent: Space B's head (#430) | | 26,000 |
| Services income: Space B's head (#430) | | 4,000 |
| Sales tax: #412 (16% of 8,000) | | 1,280 |
| Sales tax: #430 (16% of 4,000) | | 640 |
| **Total** | **81,920** | **81,920** |

Each booking gets its own line for each head, even when two bookings use the same account, and the line's description names the booking and its space ("Rent - Booking #412 Space A - ..."), so the ledger shows which booking every amount is for. (Changed on 16 December 2026: the first version added bookings that share an account into one line.)

- One sales tax invoice, as today.
- Fee receipts credit the one receivable, as today.

## 4. Decisions and checks needed before building

**Decided by the owner (15 December 2026):**
- Each booking keeps its own booking number and works as a separate booking. Only the invoice is shared.
- One receivable, different heads. Each booking's income is credited to its own accounts; the customer is debited once. The voucher layout in section 3 is approved. On 16 December 2026 it was changed to one line per booking per head (the user asked for it after seeing a merged line on SAC400).
- Combining starts automatically when a second booking is booked for the same customer.
- A replacement invoice gets a new due date. This also restarts the 7 days before doors are blocked.

**Still open:**

| # | Question | Who | Why it matters |
|---|---|---|---|
| 1 | When an invoice is deleted or cancelled, who reverses its ledger entry? | Accountant | The procedures in this repository only change the invoice status; no reversal was found. This already affects single invoices, and replacements happen in this feature too. |
| 2 | How many customers have two or more running bookings at one location, and how many of those bookings have no rent schedule? Do any two bookings at one location use different receivable accounts? | Developer, from live data (`Database/CombinedInvoice/CMB_00_check.txt`) | Shows how many customers the feature reaches at launch, and checks that "one receivable" never hides a second one. **SAC400 done (below); live still to run, with the owner's permission.** |
| 3 | A combined invoice has one paid amount. Screens that show what was paid **per booking** (booking summary, the customer's cancel check, the customer's bookings list) need that booking's part. Proposal: paid × (booking's share ÷ invoice total), for display only, never posted; each booking counts as fully paid when the invoice is. | Owner | Without a rule these screens would show the whole payment on the first booking and nothing on the others. |

**`CMB_00_check.txt` on SAC400, 15 December 2026** (test data, so the numbers show what can happen, not how many live customers there are):

| Result | Count |
|---|---|
| Running monthly bookings | 33 |
| Customer + location groups with 2 or more | 4 (31 bookings) |
| Groups that would combine today | 0 |
| Groups with a booking that has no rent schedule | 4 (most SAC400 bookings have none) |
| Groups with different billing cycles | 1 |
| Groups with different withholding tax settings | 2 |
| Groups with different receivable accounts | 1 (customer WN00003, location 2: 2779 and 2829) |

Found while checking:
- `WN_Invoices_Insert` on SAC400 finds accounts in this order: **space type, then space, then the account the caller passes, then the location mapping**. The booking's own accounts are only used through the caller (the rent-schedule path passes them). Section 6 is corrected to match.
- At location 1 the space types now say receivable 2958, while invoices made before mid-October stored 2860. The account function check (build step 2.3) will show these as differences. They come from an account change, not from the function.
- Live may hold many bookings without a rent schedule. If so, few customers combine at launch until those bookings get a schedule.

A cancelled invoice's 1Bill number stays on EzPay, because our system can only create bills. A payment on it is refused and kept for review. This is today's behaviour; the plan does not change it.

## 5. Data design

All changes are additions. Existing invoices are not modified.

**`WN_InvoiceBookings`** (the booking shares of a combined invoice)

| Column | Purpose |
|---|---|
| `Id`, `InvoiceId`, `BookingId`, `SortOrder` | The link. Unique on (`InvoiceId`, `BookingId`). |
| `PeriodStart`, `PeriodEnd` | The months of this booking on the invoice |
| `Rent`, `Discount`, `ServiceCharge`, `Tax`, `Total` | This booking's share. The shares add up to the invoice header. |
| `TransferCredit` | Any space-transfer credit used by this booking |
| `RoomRentExclTax` | This booking's rent without the service charge, as credited to its rent head |
| `RentAccountId`, `ServicesIncomeId`, `SalesTaxId` | The heads this booking's share was posted to, kept for audit and for the integrity check |
| `CreatedOn` | |

Rows exist only for combined invoices. Ordinary invoices are not touched.

**`WN_vw_InvoiceBookings`** (view): the share rows, plus one row per ordinary invoice built from `WN_Invoices.BookingId` and its billing period. Every "which invoices cover this booking" query reads this view. Before the feature is switched on there are no share rows, so the view returns exactly what those queries read today.

**Other additions**
- `WN_InvoiceLines.BookingId` (nullable), so the PDF can put each line in the right booking's section.
- `KeepInvoicesSeparate` on `WN_Customers`.
- `CombineInvoices` in `WN_BillingSettings` (the system switch, off by default).

**Combined invoice header**
- `BookingId` = the customer's booking that started first. Location, customer and the receivable account come from it. Income accounts come from each booking (section 6, ledger posting).
- `BillingPeriodStart` / `BillingPeriodEnd` = the earliest start and latest end of the shares.
- Number format `INV-REC-C{first booking Id}-{yyyyMMdd}`, with the existing `-R2` suffix rule for a replacement.

**Rules for all code**
1. A per-booking amount (billing summary, booking page, booking reports) comes from the booking's share, never from the invoice header total. Otherwise #430's page would show 80,000.
2. Location totals and dashboards keep reading invoice headers, so nothing is counted twice.

## 6. Changes by area

### The combining rules, in one place
- One shared rule check, `CombinedInvoiceRules`, answers for a booking: which of the customer's other running bookings it combines with, from which month, and if not, why not. It is pure code with its inputs read once, so it can be unit tested.
- **At booking time** it is called after `WN_Quotations_ConvertToBooking` (and the other booking-creation paths) succeeds. It only shows the message from section 2; it stores nothing, and it can never stop a booking from being made.
- **At billing time** the same check decides which bookings go on one invoice, so the message staff saw and what billing does cannot disagree.

### Making the combined invoice
- The billing job (`BillingAutomationService` with `RentScheduleJobInvoicer`) asks, before billing a due booking, whether the customer has other eligible bookings with an unbilled rent schedule month in the same calendar month.
  - If yes, one combined invoice is built from all of them.
  - If no, the booking is billed exactly as today.
- Locking: one lock per customer, then each booking's existing rent schedule lock taken in booking-number order, so two runs cannot bill the same month twice or deadlock.
- One transaction:
  1. The invoice header with the summed figures (`WN_Invoices_Insert`, status `PendingApproval`).
  2. The lines for each booking (the existing `RentScheduleInvoiceShape.JobLines`), with `BookingId` set.
  3. The share rows.
  4. Each booking's schedule months marked with the invoice. The rent schedule already tracks billing this way, so each booking's next month to bill keeps working.
  5. Transfer credit taken per booking.
  6. `WN_UpdateInvoiceBreakdown`, `WN_EnsureCustomerSTInvoice` and the withholding tax step, as today.
- The manual paths (`generate-recurring-invoice` and `generate-next-invoice` in `InvoiceController`) use the same builder. A booking that is eligible for combining is never billed alone by hand.

### Ledger posting: one receivable, different heads
Today `WN_Invoices_Insert` posts the voucher itself (its step D): one receivable debit, then one credit each for rent, services income, sales tax and deposit, all using the accounts of the invoice's one booking.

For a combined invoice:
- `WN_Invoices_Insert` is called with `@PostToLedger = 0`, so it makes the invoice without a voucher. **Its posting for ordinary invoices is not changed.**
- A new procedure, `WN_Invoice_PostCombinedVoucher`, posts the voucher in the same transaction, using the same `Vouchers_Insert`, `Ledgers_Insert` and `CustomerLedger_Insert` calls and the same descriptions:
  - **Debit:** the receivable, once, for the invoice total. For a withholding tax invoice this is the total less the withholding tax, plus the withholding tax debit line, as today.
  - **Credit:** per booking, its rent excluding service charge to its rent head, its service charge to its services income head, and its tax to its sales tax head. Lines for the same account are added together.
  - **Customer ledger:** one debit for the invoice total, as today.
  - The voucher must balance, or the whole invoice is rolled back (today's withholding tax invoices already have this check).
  - `VoucherId` is written on the invoice, as today, so receipts, the integrity checks and the customer change script find it.
- Each booking's heads are found with **the same rules `WN_Invoices_Insert` uses** (SAC400 text, its step h): the space type first, then the space, then the account the caller passes (the booking's, in the rent-schedule path), then the location's charge type mapping. Withholding tax invoices use the same order. These rules move into one shared function used by the new procedure. A check run on live data compares the function's answer with the accounts stored on existing invoices before anything is posted with it.
- Per-booking shares come from each booking's own rent schedule figures, and the invoice header totals are their sums. Rounding is per booking, so the credits always add up to the debit.

### Queries that ask "which invoices cover this booking"
These read `WN_vw_InvoiceBookings` in place of `WN_Invoices.BookingId`. **This is the main work and the main risk: missing one place could bill a month twice or leave doors open.** Each gets a test.

| Area | Where |
|---|---|
| Next month to bill, duplicate checks | `WN_Billing_GetDueBookings`, `WN_GetBookingLastInvoicePeriodEnd`, `WN_Invoice_CheckExistingBillingPeriod`, `WN_Invoices_FindExistingPeriodInvoice`, `RentScheduleInvoicing.FindInvoiceForPeriodAsync`, `RentScheduleBookingRepository` |
| Door access | `WN_HIK_AccessSuspension_Run`, `WN_ReRestrictLapsedPartialPayments`, and the access card updates in `WN_RecordInvoicePayment`, `WN_FeeReceipts_Insert`, `WN_FeeReceipts_Void` and `WN_OneBill_RecordPayment` (update every booking on the invoice) |
| Ending a booking or a room | `BookingEndRepository.GetInvoicesAsync`, `BookingRoomEndRepository` |
| Transfers and customer change | `WN_Booking_TransferPreview`, `WN_Booking_TransferSpace`, the room transfer script (MRQ_73), the customer change script (MRQ_14) |
| Booking pages and summaries | `WN_GetBookingBillingSummary`, `WN_Booking_GetBillingSummary`, `WN_Bookings_GetList`, `WN_Bookings_GetListFiltered`, `WN_Customers_GetOverview`, the booking filter in `DbRepository` invoice lists, the customer bills behind `api/invoice/my` |
| Other | `OneTimeDiscountRepository`, `WN_CustomInvoice_GetReplaceable`, `WN_Ceo_Records_Bookings` |

Before building, search every procedure and repository that reads `WN_Invoices.BookingId` and confirm this list is complete. About 80 references were found in `Sp.sql`; most are location totals that need no change.

### Ending a booking
- `BookingEndService` and `BookingRoomEndService` keep their current plan: delete a pending invoice, cancel an approved unpaid one, flag a paid one.
- **New:** when the invoice removed is a combined one, the re-bill step rebuilds the **combined** invoice for that month, with the ending booking cut to its end date. It must not re-bill only the ending booking, or the other booking's month would be invoiced again on its own.
- If the rebuild fails, the error is shown and the month stays unbilled for the next run. It must never leave the other booking's month silently unbilled.
- Cancelling an end: the rebuilt invoice is removed as today, and the month is billed again as one invoice.

### PDF and email
- `StatementInvoicePdfGenerator` gets a section per booking, from the share rows and the lines' `BookingId`. The multi-room layout, which already lists several rooms, is the closest existing design.
- The email names every space and booking number. The email and retry code is otherwise unchanged.

### Other features

| Feature | Rule |
|---|---|
| Customer change on a booking | Refused while the booking is on an unpaid combined invoice. Paid ones stay as history. |
| Space or room transfer | Already refused while a booking has unpaid approved invoices; this now includes combined ones. The message names the invoice. |
| Custom invoice replacing an invoice | Refused for a combined invoice in the first version. |
| Security deposit adjustment | A booking's deposit can be used on a combined invoice up to that booking's own share. |
| One-time discount | Applies to its own booking's share only. Check how the billing job applies it today before building. |

## 7. Build stages

Each stage can be deployed on its own with the switch off.

| Stage | Work | Size | Done when |
|---|---|---|---|
| 0 | Answer to section 4 question 1, the live data count, the full list of queries | Small | Answer in writing and the query list reviewed |
| 1 | Share table, the view, and every query in section 6 moved onto the view | Large | With no share rows, every changed query gives exactly today's results on a copy of live data |
| 2 | The rule check, the builder in the billing job and manual paths, the combined voucher, the switch, the customer option | Large | Combined invoices made correctly on test with balanced vouchers, the account function matches existing invoices, and running billing again changes nothing |
| 3 | PDF, email, invoice lists, booking pages (including the "will be combined" / "not combined because" message), customer bills | Medium | The customer sees one invoice with both bookings, each booking page shows its own share, and staff see the combining message when a booking is made |
| 4 | Ending a booking or a room, and the other features in section 6 | Medium | Every row of the "one booking ends" table passes |
| 5 | Pilot, then all customers | Small | One full billing month with no corrections |

Stage 1 can go to live before the rest. It changes no results and lowers the risk of the later stages.

**The switch must stay off on live until stages 1 to 4 are complete.**

The staff site and customer app need changes in stage 3. Those projects were not reviewed for this plan.

## 8. Tests

Automated tests for the pure rules (eligibility, share figures, end-of-booking outcomes), plus these checks on the test database:

0. Booking a second space for a customer needs no extra step. The booking page names the booking it will combine with and the first combined month, and billing then combines from exactly that month. When it cannot combine, the page gives the reason. A third booking joins the same invoice.
1. Two bookings due in the same month give one invoice whose shares add up to the header.
2. Running billing twice, or the job and the manual button together, creates no second invoice.
3. After a combined invoice, each booking's next month to bill is the following month.
4. Different locations, withholding tax settings or billing cycles, no rent schedule, or "keep separate" give separate invoices.
4a. The voucher has one receivable debit equal to the invoice total, and each booking's income on its own heads. Two spaces of different types credit different heads; two of the same type share lines. Debits equal credits. The checks in `Diagnostics_Invoice_Integrity.txt` pass.
4b. A fee receipt on a combined invoice credits the one receivable and clears it.
5. One booking ends mid-month, for each situation in section 2.
6. Three bookings, with one ending.
7. Unpaid past the grace period blocks both bookings. A payment by receipt or by 1Bill unblocks both.
8. Each booking page, billing summary and booking report shows only its own share.
9. Searching by either booking number finds the invoice.
10. Dashboard and location totals are the same with the switch on and off.
11. A customer with one booking sees no difference at all.
12. At a location with 1Bill on, the combined invoice gets one 1Bill number. At a location with it off, the invoice is still combined and sent, with no number and no 1Bill line.
13. Turning 1Bill off after a combined invoice has its number leaves that number payable.

## 9. Rollout and undo

1. Compare each procedure with the live version first. The multi-room run order notes that the test database is newer than the repository.
2. Save the current text of every procedure before changing it, as was done for the multi-room scripts.
3. Stage 1 first: the view and the changed queries, checked against today's results.
4. Deploy the API before turning anything on. The API must work normally when the new table is missing.
5. Start with a few agreed customers by marking all others "keep invoices separate", then remove the mark.
6. **To undo:** turn the switch off. No new combined invoices are made and billing returns to one invoice per booking. Combined invoices already sent stay payable as normal invoices.

## Main risks

| Risk | Protection |
|---|---|
| A query still reads only the invoice's own booking, so a month is billed twice or doors stay open | Full search in stage 0, the stage 1 comparison, tests 2, 3 and 7, and a daily check for a booking month on two live invoices |
| Ending a booking re-bills only that booking | The combined rebuild rule in section 6 and test 5 |
| A booking page shows the whole invoice total | Rule 1 in section 5 and test 8 |
| Income posted to the wrong head | One shared account function, checked against existing invoices before use, and test 4a |
| The new voucher differs from today's layout | Same insert procedures and descriptions as `WN_Invoices_Insert`, the balance check, and the accountant's sign-off on section 3 |
