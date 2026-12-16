# Combined invoice: Phase 5 test results (SAC400)

Branch `feature/combined-invoice`. Tested on SAC400 (the test environment) on 15 and 16 December 2026. This record is for the owner's review before Phase 6 (merge).

## Summary

- **All 38 tests in the build plan's Phase 5 list pass.** Most run end to end through the real API on SAC400. The rest are covered by the harnesses of earlier steps or by unit tests (the table says which).
- **One defect was found and fixed:** a booking under notice was still put on combined invoices after its exit date (test 34). Fixed and retested; the regression harnesses were run again after the fix.
- **Two findings outside this feature** need the owner's attention: the day-pass save fails on SAC400, and a monthly invoice cannot be left part-paid (see "Findings").
- **SAC400 was put back exactly after every run.** The test copied every application table first and restored it afterwards. Every app table was then compared exactly, and every other table by fingerprint: identical each time.
- **Still open:** 5.8, a full real generation day with the API running for test customers, and the owner's review.

## How the main test runs

`Database/CombinedInvoice/CMB_70_phase5_check` is a C# console program. It runs the real WorkNest API inside the test process, on SAC400:
- the API's own startup, routes, filters and controllers;
- signed in as staff user 17.

Nothing leaves the machine:
- e-mail, door machines, UniFi, GWN and WhatsApp are fakes that only record the call;
- every outgoing HTTP call is refused, except a fake EzPay that answers the 1Bill calls;
- background services are off; the test calls the billing job itself.

The door-access run executes inside a transaction that is always rolled back, so no suspension is ever kept.

Test customers and bookings go through the real path:
1. quotation;
2. signing's conversion to a booking;
3. first invoice sent;
4. viewed and approved.

The program has two passes:
1. **Switch off:** one customer with three bookings and the billing job.
2. **Switch on:** five customers (A–E) with 17 bookings, then every scenario below.

Between the passes and at the end, SAC400 is restored from the copy and verified.

Result of the final run: **ALL PASS 88/88**, SAC400 identical after the run.

## Test bookings (switch-on pass)

| Customer | Bookings | Purpose |
|---|---|---|
| A | A1, A2, A3: offices at location 1, from 1 Dec | the basic combined invoice |
| A | A4: office from 16 Dec | part month, joins later |
| A | A5, A5b: offices at location 2 | a second location |
| A | A6: billed every 3 months | different cycle |
| A | A7: WHT | different WHT setting |
| A | A8: co-working seat | different receivable account |
| B | B1, B2, both WHT 4% | one WHT invoice |
| C | C1: two rooms; C2: one room | multi-room |
| D | D1, D2 | "keep invoices separate" |
| E | E1 with a 10% offer; E2 with a one-time discount of 5,000 | discounts |

The booking and invoice numbers change on every run, because the data is restored after it. The final run's numbers appear in its log; for example, A's January was invoice 1338 for bookings 767, 768 and 769.

## Results by test

| # | Test | Result | Evidence |
|---|---|---|---|
| 1 | Two bookings, same month | Pass | A's January: one invoice for A1–A3. The shares add up to the header, the voucher balances, each booking's January is marked on that invoice, there is one customer-ledger debit, and every line is tagged with its booking. |
| 2 | Three bookings | Pass | Same invoice (three bookings). |
| 3 | A booking that starts mid-month | Pass | A4's first invoice runs to 31 Jan, so the job does not bill it in January. Its page says it combines from February, and it is on A's February invoice. |
| 4 | Different locations | Pass | A5 and A5b got their own combined invoice at location 2. |
| 5 | Booking without a rent schedule | Pass (earlier harness) | CMB_48 and CMB_51 (booking 554). |
| 6 | Different WHT setting | Pass | A7 billed alone; its page names the WHT setting. |
| 7 | Different billing cycle | Pass | A6 (every 3 months) not combined; its page names the cycle. |
| 8 | Different receivable account | Pass | A8 (co-working) billed alone; its page names the account. |
| 9 | Customer keeps invoices separate | Pass | D1 and D2 got two invoices; the page says so. Also CMB_47 and CMB_50. |
| 10 | Switch off | Pass | Pass 1: the job made 12 invoices, each for one booking, with no share rows. Also CMB_39, CMB_55 and CMB_58 (5.7). |
| 11 | Multi-room plus single room | Pass | C: one invoice; the multi-room share's lines name both rooms. |
| 12 | Day pass plus a monthly booking | Pass (unit tests and code) | The rules and forecast unit tests leave a day pass out, and the job and the button refuse a day pass. A day pass could not be made on SAC400 (finding F1). |
| 13 | Offer and one-time discount | Pass | E1's share has the offer (23,100); E2's share has only its 5,000 one-time discount, marked Applied to this invoice. |
| 14 | Transfer credit | Pass (unit tests) | `CombinedInvoiceBuilderTests`: the credit comes off its own share only. No SAC400 booking has a pending transfer credit to try it on. |
| 15 | WHT customer, two WHT bookings | Pass | B: one WHT invoice (type 6, 4%). The shares add up and the voucher balances. The voucher has the same shape as an ordinary WHT invoice: one receivable debit for the total, with revenue and tax credits. |
| 16 | Billing job on the generation day | Pass | Every due booking on SAC400 was billed. The test bookings were combined as expected, no booking the job billed is on two January invoices, no month was billed early, and checks 16–19 are clean. |
| 17 | Job run twice | Pass | The second run made nothing. |
| 18 | Job and button at the same moment | Pass | One February invoice for B1 and B2; the button got 409 "changed meanwhile". |
| 19 | "Generate recurring invoice" on one booking of a set | Pass | A's February: one invoice for A1–A4. Pressing again bills the next month (March) as one invoice, and February is not billed twice. This is the existing rule for any booking with a rent schedule (finding F3). |
| 20 | "Generate next invoice" on one booking | Pass | After B's January was rejected, the button on B2 billed B1 and B2 as one invoice, waiting for approval. |
| 21 | A failure inside the builder | Pass | Forced with a temporary constraint, dropped straight after. The combined invoice left nothing behind: no shares, no combined voucher, C2's month not marked. As the build plan says, C1 was then billed on its own. See F3. |
| 22 | Approve, revert, reject | Pass | The e-mail names every booking's space ("Office 303 (#…), Office 304 (#…), …"). Revert keeps the same invoice; rejecting an unapproved invoice frees both bookings' month. |
| 23 | Full payment | Pass | Paid; the door run blocks nobody. |
| 24 | Part payment | Pass, with a limit (F2) | A wrong part-payment figure is refused and changes nothing. Paying the Room Rent head pays the whole invoice, and the doors open for both bookings. |
| 25 | 1Bill / EzPay | Pass | The location-2 invoice got one 1Bill number, and EzPay was asked once. The location-1 invoice got no number. A payment notice on that number paid the one invoice, even after location 2 switched 1Bill off. |
| 26 | Unpaid past due + 7 days | Pass | All bookings on the invoice would be blocked; after payment, none. |
| 27 | Void a receipt | Pass | The invoice is unpaid again, and all three bookings would be blocked again. |
| 28 | Deposit adjustment on a combined invoice | Pass (earlier harness) | CMB_66, 64/64. |
| 29 | End one booking, invoice not approved | Pass | Rebuilt the same day as one invoice: A4's share was cut to its part month (131,249.93 of 245,000). |
| 30 | End one booking, invoice approved and unpaid | Pass | The old invoice was cancelled (status 40, as for a single booking), and a new number was made, back in approval. E1 is on it in full, E2 up to its end. |
| 31 | End one booking, invoice paid | Pass | Nothing changed; the invoice is flagged for staff. |
| 32 | Cancel the end | Pass | February billed again as one invoice, with A4 in full (245,000). |
| 33 | End one room of a multi-room booking | Pass | C's February was rebuilt as one invoice; the shares add up and the voucher balances. |
| 34 | Notice on one booking | **Defect found, fixed, pass** | See "Defect". After the fix: the noticed booking's page names the notice, the other bookings' pages no longer list it, and A's March invoice leaves it out. |
| 35 | Transfer with an unpaid combined invoice | Pass | Refused: "Invoice … is one invoice for bookings #…". Also CMB_62. |
| 36 | Customer change | Pass (earlier harness) | CMB_62, 51/51. |
| 37 | Custom invoice replacing a combined invoice | Pass (earlier harness) | CMB_64, 6/6. |
| 38 | Next month after one booking ends | Pass | E1's February is an ordinary invoice. |

**Checks 16–19 of the integrity diagnostics:** clean after the job and at the end of the run.

**5.7 "no change for everyone else":** pass.
- Pass 1 above.
- CMB_55 (lists, 114/114).
- CMB_58 (shares and pages, 134/135). The one difference is the row order of `WN_Customers_GetOverview`, whose timeline has no tie-breaker. The content is identical: all 6 rounds give the same order-free hash.
- The switch-off cases in CMB_47–49.

## Defect

**D1, test 34: a booking under notice was combined after its exit date.**

The billing job bills no period that starts after an issued notice's exit date (`WN_Billing_GetDueBookings` and `RecurringBillingRun`). The combining rules did not know about the notice. So:
- the booking page still said "combined with … from March";
- a combined invoice made for another booking of the customer would have pulled the noticed booking's next month in.

**Fix:**
- `CombineCandidate` has a new `NoticeExitDate`, read by the candidate query in `CombinedInvoiceRepository` the same way the job reads it (the latest issued notice).
- `CombinedInvoiceRules` leaves a booking out of a month that starts after that date, in both the decision and the forecast, with the reason "Booking #… is under notice and leaves on 14 Jan 2027, before its next rent month."
- A notice whose exit date falls inside the month still combines for that month, as the job still bills that month.

**Retest:**
- 3 new unit tests;
- test 34 on SAC400;
- the full CMB_70 run;
- the regression harnesses below.

## Findings (not part of this feature, not changed)

- **F1: the day-pass save fails on SAC400.**
  - The error: "The target table 'dbo.WN_Bookings' of the DML statement cannot have any enabled triggers if the statement contains an OUTPUT clause without INTO clause."
  - The cause: `DayPassRepository` inserts the booking with `OUTPUT inserted.Id, inserted.IdGUID`, and SAC400 has the audit trigger `TR_WN_Bookings_Audit` (since 8 Oct 2026).
  - The code is on `main` (commit 727b0d0). If live has the same trigger, day passes cannot be saved there either.
  - The fix is to output into a table variable.
- **F2: a monthly invoice cannot be left part-paid through the API.**
  - A part payment (FR_05) pays one head in full, and a monthly invoice has only the Room Rent head (rent, tax, service, discount).
  - This holds for every monthly invoice, combined or not. So the API cannot make the state "a combined invoice part-paid", and this run could not test the doors in that state. The door procedures for part payments (CMB_19, CMB_20) were changed in an earlier step.
- **F3: three plan lines described the behaviour differently from the agreed rules.** The tests follow the rules:
  - **Test 19:** the button always bills the next unbilled row (existing rule, RecurringInvoicer). It never answers "already exists" for an earlier month.
  - **Test 21:** after a failed combined invoice, the booking is billed on its own (build plan 2.x: "billing never stops because a combined invoice failed"). It is not left unbilled.
  - **Test 30:** "cancelled" is status 40, written by `WN_Invoices_CancelById` (as for a single booking), not 86.
- **F4: overlapping invoices already on SAC400** (from 4.7): booking 365 (invoices 233 and 234) and booking 568 (459 with 473, 475 and 476). They are not combined invoices.
- **F5: a deleted invoice does not put its one-time discount back to Pending** (existing behaviour, seen in 4.6).
- **F6:** `CHECK_ALL_INSTALLED` of the multi-room scripts will flag the SDA procedures after the combined-invoice scripts are run. This is expected; they were changed on purpose.

## Regression after the fix

| Check | Result |
|---|---|
| Unit tests (`dotnet test`) | 226 pass, 6 fail. The 6 are the known `TransferSettlementCalculatorTests` failures, present throughout this branch; that code is not touched by this feature. |
| CMB_70 Phase 5 run | 88/88 |
| CMB_35, 47, 48, 49, 50, 51, 59, 60, 62, 66, 68, 69; SQL checks 37, 38, 46, 64; integrity | All pass (16 Dec, after the fix): CMB_35 23/0, CMB_47 53/53, CMB_48 35/35, CMB_49 49/49, CMB_50 44/44, CMB_51 16/16, CMB_59 33/33, CMB_60 94/94, CMB_62 51/51, CMB_66 64/64, CMB_68 31/31, CMB_69 15/15; SQL checks CMB_37 9 PASS, CMB_38 10 PASS, CMB_46 21 PASS, CMB_64 ALL PASS (0 FAIL, 0 errors); integrity identical to the baseline |
| Before the fix (same day): CMB_52 PDF 52/52, CMB_53 e-mail 33/33, CMB_55 lists 114/114, CMB_58 shares 134/135 (order only, see 5.7) | not affected by the fix (no candidate reading) |

## Browser test (16 December 2026)

The staff site's development build ran against the same test API on SAC400 (`Database/CombinedInvoice/CMB_71_browser_check`). SAC400 was put back and verified identical afterwards; the integrity check was identical to the baseline.

**Automated checks in Chromium: all pass.** On the first run, 16 of 17 passed; the one failure was in the script (it looked for booking rows by number), and after fixing it, that step passed 5 of 5. The checks covered:
- Billing Settings: the switch, with a confirm step to turn it off and on again.
- Invoice Approvals: A's January combined invoice listed as "Bookings #801, #802, #803"; the review shows "One invoice for 3 bookings"; approval works.
- Generate Recurring Invoice on #802: "Combined invoice … for bookings #801, #802, #803 and #804", waiting for approval.
- Invoices: the details pop-up shows the bookings table.
- Fee Receipts: the picker and the selected invoice name every booking.
- Customers: "Keep invoices separate" is ticked for D and not for A.
- Bookings: the "Monthly invoice" notes for combined, every-3-months, withholding-tax and kept-separate bookings.
- No API call answered an error.

**The whole flow by hand, in the user's Chrome:**
1. A quotation for customer A (Office 335, billed monthly from 1 Jan 2027).
2. The agreement sent and signed for WorkNest, then the customer's signed copy uploaded. This created **booking #819**, and the site said *"This booking's monthly invoice will be combined with #801, #802, #803 and #804 from March 2027."*
3. The first invoice (January, on its own) approved.
4. February billed on its own, because A's February invoice already existed.
5. March generated as **one invoice for #801, #802, #803, #804 and #819** (PKR 1,015,000), shown as "One invoice for 5 bookings", and approved.
6. Fee Receipts listed it with all five bookings. The payment itself was not completed: the receipt needs a depositor CNIC, which is left to a person.

**Findings:**
- **F7: bookings made with "Create Booking" have no rent schedule, so they never combine.** Booking #818 was made with that button (`booking/create-admin`); its page correctly says "This booking has no rent schedule". Only the quotation → agreement path makes a schedule. On SAC400, only 4 of the 33 running bookings that existed before the tests have one. The plan expected this only for older bookings. The owner should decide whether to:
  - accept few combined invoices at launch;
  - have "Create Booking" make a rent schedule; or
  - add schedules to existing bookings (through sales-manager change requests).
- **F8:** sending the agreement replaced the customer's name in lists with the signatory name entered on the agreement form. This is existing agreement behaviour, not part of this feature.

**Changes made during the browser test (committed and pushed):**
- Billing Settings now shows readable setting names, values and descriptions, and the generation day, send deadline, reminder days and custom-invoice auto-approve can be edited there.
- The API checks every change: both days 1–28, the deadline after the generation day, reminders within that gap, auto-approve Yes or No. Each change is written to the audit log.
- The combined-invoices switch moved into its table row.

## Still to do

- **5.8:** leave the API running with the switch on for test customers through one real generation day (the 15th), one approval cycle and one door-access run, and check the job's log. This needs the API deployed on SAC400 and the elapsed time. The CMB_70 run did each step once, in compressed form.
- **Owner review** of this record. Phase 6 (merge, live run order) starts only after that.
