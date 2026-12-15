# Combined invoice for a customer with two or more bookings: plan

**Status:** draft for approval, 14 December 2026. Nothing has been built.

Sections 1 to 4 describe the behaviour and need the owner's approval. Sections 5 to 9 are for the developer.

## 1. What we are building

When a customer with a running booking books another space, the second booking stands alone: its own quotation, agreement, deposit, rent schedule and end date. Each month, the customer gets **one invoice with one number** covering all their running bookings. When a booking ends, the invoice carries on with only the bookings still running.

### How it works

- The customer sees one combined invoice: one number, one PDF, one email and one receipt, with a section for each space. It also has one 1Bill number if its location has 1Bill switched on.
- Behind it, each booking keeps its own invoice, called a **part**. Parts are never sent on their own.
- Monthly billing, door access, deposits and ledger posting already work per booking, so they keep using the parts.

We considered putting both bookings on one real invoice. We rejected it because an invoice belongs to exactly one booking. The second booking could be billed twice, its doors would never be blocked for non-payment, and ending one booking would cancel the other's rent.

This replaces the rule "One invoice per booking, always" in `recurring_invoice_generation_prompt.md`.

## 2. Rules

### When invoices are combined

| Rule | Detail |
|---|---|
| Automatic | Applies when a customer has two or more running bookings. No action is needed from staff. |
| Same customer, same location | 1Bill codes and company accounts are set per location. Bookings at different locations are invoiced separately. |
| Same calendar month | Each part must fall inside the same month. A booking that ends on the 20th still combines. |
| Monthly rent only | Day passes, surcharges, custom invoices and transfer invoices stay separate. |
| Same withholding tax setting | A booking with withholding tax is not combined with one without it, because withholding tax invoices can only be paid in full. |
| First invoice is separate | It carries the deposit, any part month and any advance rent. Combining starts with the first month after it. |
| Only one part this month | The customer gets an ordinary invoice, exactly as today. |
| 1Bill only where it is switched on | A combined invoice gets a 1Bill number only if its location has 1Bill on. At other locations invoices are still combined, but carry no 1Bill number or 1Bill line, and are paid by that location's other payment methods. |

Two controls: a system-wide on/off switch, and a "keep invoices separate" option per customer.

### Example

Space A is 50,000 a month. Space B is 30,000 a month, starts 15 March and ends 20 June. Tax and deposit are left out.

| Month | Space A | Space B | What the customer receives |
|---|---|---|---|
| March | 50,000 | 15,000 (part month) | Two invoices. B's is its first invoice. |
| April, May | 50,000 | 30,000 | One combined invoice: **80,000** |
| June | 50,000 | 20,000 (20 days) | One combined invoice: **70,000** |
| July onwards | 50,000 | none | One ordinary invoice: **50,000** |

**Late bookings:** invoices are made from the 15th of the month before. If A's April invoice has already been sent when B is booked, B's April rent goes out separately and combining starts in May. We do not recall an invoice the customer already has.

### When one booking ends

| Situation | What happens |
|---|---|
| Ends before the next invoice is made | The next invoice has only the running booking, plus any days used by the ending one. |
| Invoice made but not yet sent | B's part is cut to the end date, or removed. **The number stays the same.** |
| Invoice sent, nothing paid | The old invoice is cancelled and a new one is made with a **new number**: A's amount unchanged, B's cut to the end date. It goes through approval again. |
| Invoice paid or part paid | It stays as it is and is flagged for staff to settle, as today. |
| End is cancelled | B's month is billed again and rejoins the combined invoice if that has not been sent. |
| B still owes money after ending | The amount stays due on the old invoice. It is not moved to new ones. |

### Payments

- A full payment marks every part paid.
- A part payment is split in proportion to what each space still owes. If 40,000 is paid on 80,000, A gets 25,000 and B gets 15,000.
- A payment always goes to the invoice it was made against, because a 1Bill payment arrives for one bill number. The staff screen lists the customer's oldest unpaid invoice first.
- Withholding tax invoices can only be receipted in full, as today.
- Voiding a receipt reverses the whole payment across all parts.

### Door access

- If nothing is paid, **both** spaces are blocked after the usual 7 days of grace.
- After a part payment, both stay open, because a part-paid invoice does not block doors today.

## 3. What changes on screen

**Customer**
- The bills list shows one entry per combined invoice, listing the spaces.
- The PDF has a section per space (rent, service charge, tax, period) and one total to pay.

**Staff**
- The invoice list shows one row that opens to show the parts.
- Approval is done once for the whole invoice, after viewing it. Rejecting also applies to the whole invoice.
- One fee receipt is entered and one receipt is printed.
- The customer page has the "keep invoices separate" option.

**Accounts**
- Ledger entries are posted per part, so each space keeps its own income accounts.
- Each part keeps an internal number in today's format (for example `INV-REC-412-20270601`), and the combined number is shown beside it. An earlier idea was to name parts with -A and -B. Keeping today's numbers is safer because the ledger copies the number when it posts.

## 4. Decisions and checks needed before building

| # | Question | Who | Why it matters |
|---|---|---|---|
| 1 | Is it acceptable that the ledger has one entry per space while the customer's invoice has one number? | Accountant | The design depends on it. If not, this plan must be redone. |
| 2 | Should the sales tax invoice also be one document with one number? Today there is one per invoice. | Accountant | Decides the sales tax PDF and its numbering. |
| 3 | Can a bill be cancelled or its amount changed on EzPay after it is sent? | EzPay | Our system can only create bills. If a customer pays the old number after a replacement, our system refuses it and keeps it for review, so staff must follow it up. |
| 4 | When a sent invoice is cancelled, who reverses its ledger entry? | Accountant | The cancel procedure in this repository only changes the invoice status; no reversal was found. This already affects single invoices, and replacements would make it more common. |
| 5 | Should a replacement invoice get a new due date? The plan assumes yes. | Owner | It also restarts the 7 days before doors are blocked. |
| 6 | How many customers have two or more running bookings at one location, and how many of those are billed mid-month to mid-month? | Developer, from live data | Older bookings without a rent schedule may not follow calendar months. They stay separate until they are given a schedule. |

## 5. Data design

All changes are additions. Existing invoices are not modified.

**`WN_InvoiceGroups`** (the combined invoice)

| Column | Purpose |
|---|---|
| `Id`, `PublicId`, `GroupNumber` | Number format `INV-COM-{Id}`, unique |
| `CustomerCode`, `UserId`, `LocationId`, `BillingMonth` | What it covers |
| `IssuedOn`, `DueOn` | Dates shown to the customer |
| `State` | Pending, Approved, Replaced, Cancelled, Dissolved |
| `ReplacedByGroupId` | Link to the new invoice after a replacement |
| `SentTotal`, `SentOn` | What the customer was actually sent |
| `OneBill*` | The same fields as on `WN_Invoices` |

**`WN_InvoiceGroupParts`** (which invoices are in it)

| Column | Purpose |
|---|---|
| `GroupId`, `InvoiceId`, `BookingId`, `SortOrder` | The link |
| `AddedOn`, `RemovedOn` | History. A part can move to a replacement invoice. |

A unique index on `InvoiceId` where `RemovedOn` is null keeps a part in one live group at a time.

**Also needed**
- `WN_FeeReceiptGroups`, plus a nullable `FeeReceiptGroupId` on `WN_FeeReceipts`.
- A nullable `InvoiceGroupId` on `WN_OneBill_Payments`.
- `KeepInvoicesSeparate` on `WN_Customers`.
- `CombineInvoices` in `WN_BillingSettings` (the system switch, off by default).

**Two rules for all code**
1. Totals, paid amount and balance are always calculated from the live parts. `SentTotal` is only a record.
2. Reports and dashboards keep reading parts and never add groups. This avoids double counting.

## 6. Changes by area

### Billing
- `BillingAutomationService` and `RentScheduleJobInvoicer` keep making one `PendingApproval` invoice per booking.
- A new grouping step runs after the billing loop, under a lock per customer. It finds pending, ungrouped parts with the same customer, location, month and withholding tax setting. Two or more make a group; a single one joins an existing pending group if there is one.
- The step must be safe to run repeatedly, since billing runs hourly.
- The manual paths (`generate-recurring-invoice` and `generate-next-invoice` in `InvoiceController`) need the same step. `generate-next-invoice` emails at once today, so it must create a pending part when the booking is eligible for combining.

### Approval and sending
- `WN_Invoices_GetApprovalQueue` returns a group as one row.
- View, approve, reject, revert approval and change issue date act on all parts in one transaction.
- These actions are refused on a single grouped part, with a message pointing to the combined invoice.
- `SendInvoiceEmailCoreAsync` and `InvoiceDeliveryRetryService` send the group. They must never send a grouped part.
- `WN_Invoice_CreateRecurring` queues an email for its invoice, so that queue row is cancelled when the part is grouped.

### PDF
- `StatementInvoicePdfGenerator` gets a sectioned layout. `BuildStatementInvoicePdfDtoAsync` already builds one invoice's data and can be reused per part.
- The multi-room invoice, which already lists several rooms, is the closest existing layout.

### 1Bill
- 1Bill applies per location, using the existing switch `WN_Locations.OneBillEnabled`. A group gets a number only when the switch is on and the location's `OneBillBillerCode` and `OneBillPrefix` are filled. No new setting is needed.
- When the switch is off, the group is never claimed or sent to EzPay, and its PDF and email have no 1Bill line.
- If the switch is turned off later, a group that already has a number keeps it and can still be paid with it, as single invoices do today. `WN_OneBill_RecordPayment` must therefore not check the switch.
- Bill numbers contain the invoice Id in 8 digits. Groups use `90,000,000 + group Id`, which keeps the length and cannot clash while invoice Ids stay below 90 million. Confirm this on live.
- `WN_OneBill_ClaimInvoice` and `WN_OneBill_GetPending` skip grouped parts. Equivalent procedures handle groups, with the same location check.
- `WN_OneBill_RecordPayment` also looks for the number among groups, then splits the payment. One notification is recorded fully or not at all.
- The existing answer codes stay the same, so EzPay sees no change.

### Payments and receipts
- One shared split rule: proportional to each part's balance, rounded to 2 decimals, with the last part taking the rounding difference. A part never receives more than its balance, except that an overpayment is recorded as today and flagged.
- `WN_FeeReceipts_GetUnpaidInvoices` lists a group once.
- A new group receipt procedure calls the existing `WN_FeeReceipts_Insert` and `WN_FeeReceipts_PostVoucher` logic per part, in one transaction.
- The existing insert and payment procedures refuse a grouped part used directly.

### Ending a booking
- `BookingEndService` and `BookingRoomEndService` already delete or cancel the booking's unpaid invoice and bill it again up to the end date. That stays.
- A group step follows:
  - **Pending group:** the new part joins the same group. If only one part is left, the group is dissolved and that part becomes an ordinary invoice.
  - **Approved and unpaid group:** mark it Replaced and make a new group from A's existing part and B's new part, with a new due date on both.
  - **If B has no days left in that month:** A continues as an ordinary invoice and is sent under its own number.
- If the group step fails, the error is reported and retried. A's part must never be left unsent without anyone knowing.

### Other features that touch invoices

| Feature | Rule |
|---|---|
| Customer change on a booking | Pending: the part leaves the group. Sent and unpaid: refused until the invoice is paid or cancelled. |
| Space or room transfer | Already refused while the booking has unpaid approved invoices. The message should name the combined invoice. |
| Custom invoice replacing an invoice | Refused for a grouped part in the first version. |
| Security deposit adjustment | Still applies to one part. The combined balance drops by the same amount. |
| Customer bills (`api/invoice/my`) | Returns the group in place of its parts. |

## 7. Build stages

Each stage can be deployed on its own with the switch off.

| Stage | Work | Size | Done when |
|---|---|---|---|
| 0 | Answers to section 4, and the live data count | Small | Questions 1 to 4 are answered in writing |
| 1 | Tables, switch, customer option, grouping rules | Medium | Groups are made correctly on test, and nothing is sent |
| 2 | Approval, PDF, email, invoice lists, customer bills | Large | One approval sends one email with one PDF |
| 3 | Payment split, fee receipts, voids | Large | Parts, receipts and ledger agree to the paisa |
| 4 | 1Bill | Medium | Test payments in full, in part, repeated and late are all handled, and a location with 1Bill off gets no number |
| 5 | Ending a booking and the other features in section 6 | Medium | Every row of the "one booking ends" table passes |
| 6 | Pilot, then all customers | Small | One full billing month with no corrections |

**The switch must stay off on live until stages 1 to 5 are complete.** Turning it on earlier could send a combined invoice that cannot be paid or corrected.

The staff site and customer app also need changes in stages 2 and 3. Those projects were not reviewed for this plan.

## 8. Tests

Automated tests for the pure rules (grouping, payment split, end-of-booking outcomes), plus these checks on the test database:

1. Two bookings in the same month give one group whose total equals the sum of its parts.
2. Running billing twice creates no second group or part.
3. Different locations, different withholding tax settings, or "keep separate" give separate invoices.
4. Two bookings where one ends mid-month, for each situation in section 2.
5. Three bookings, with one ending.
6. A part payment that does not divide evenly. The parts add up to the exact amount received.
7. The same 1Bill notification twice records one payment.
8. A 1Bill payment on a replaced invoice is refused and kept for review.
9. Voiding a receipt restores every part.
10. Unpaid past the grace period blocks both spaces. A payment unblocks both.
11. Dashboard and CEO report totals are the same with the switch on and off.
12. A customer with one booking sees no difference at all.
13. At a location with 1Bill on, the group gets one 1Bill number. At a location with it off, the group is still made and sent, with no number and no 1Bill line.
14. Turning 1Bill off after a group has its number leaves that number payable.

## 9. Rollout and undo

1. Compare each procedure with the live version first. The multi-room run order notes that the test database is newer than the repository.
2. Save the current text of every procedure before changing it, as was done for the multi-room scripts.
3. Deploy the API first and then the SQL. The API must work normally when the new tables are missing.
4. Start with a few agreed customers by marking all others "keep invoices separate", then remove the mark.
5. **To undo:** turn the switch off. No new groups are made and billing returns to separate invoices. Combined invoices already sent must still be payable, so the payment code stays in place.

## Main risks

| Risk | Protection |
|---|---|
| A part is emailed or sent to 1Bill on its own | Checks in both the email and 1Bill code, plus a daily check for grouped parts with their own bill number |
| Payment split across only some parts | One transaction for the whole payment |
| Customer pays a replaced 1Bill number | Payment refused and kept for review, with an alert to staff |
| Ledger shows a cancelled and a new entry for the same month | Question 4 is settled before stage 5 |
| Reports double count | Reports never read groups. Test 11 checks it. |
