CMB_47_builder_check  (combined invoice, build plan step 2.5)
A console program that runs CombinedInvoiceBuilder end to end against SAC400 and then removes everything it made.
It REFUSES to run on any database other than SAC400, and refuses when SAC400 is not in the state it expects.

Unlike CMB_35 and CMB_46, this test COMMITS for a few seconds, because the builder works on several connections
(locks, rules, schedule reads, the invoice) and cannot run inside one test transaction. What it changes, and puts back:
  - WN_BillingSettings CombineInvoices: 'true' during the test, then back to its value before ('false');
  - booking 592's March 2027 schedule row: pointed at invoice 599 (598's March invoice) so that 592 and 598 both bill
    April 2027 next, then back to NULL;
  - WN00003's KeepInvoicesSeparate: 1 for one check, then 0;
  - two pending one-time discounts on 598 for one check, then deleted;
  - the combined invoice it bills (INV-REC-C592-20270401): removed with its lines, shares, voucher, ledger lines,
    customer ledger line and schedule marks. Lines are deleted explicitly: on SAC400 FK_WN_InvoiceLines_Invoice is
    DISABLED, so deleting an invoice does not cascade to its lines.
The finally block always restores. At the end it checks that the switch, the option and 592/598's schedule rows
(checksum) are as before, and that no new row is left in any table the invoice touches. Audit rows (WN_AuditLog) are kept:
they are a true record of the test.

Run it from a copy OUTSIDE the repo folder, so that bin/obj are not made inside the repo:
    copy this folder somewhere, then:  dotnet run -- "E:/WN_APIs/WorkNest.API/appsettings.Development.json"
The project references E:/WN_APIs/WorkNest.API, WorkNest.Infrastructure and WorkNest.Application.

What it checks (53):
  1-6  not combined / skipped, with nothing written: switch off; months differ (the real SAC400 state); customer keeps
       invoices separate; another month asked for; exact period without a month; two one-time discounts waiting on one
       booking (step 4.6: one is applied to its share, see CMB_68); the customer's lock held; one booking's rent-schedule lock held.
  7    billed from 598 (not the header booking): one invoice INV-REC-C592-20270401 for 592 + 598, April 2027, 1,190,000:
       header figures and heads, PendingApproval, shares with their heads, lines tagged with their booking, schedule rows
       marked, voucher 2958 Dr 1,190,000 / 609 Cr 1,122,000 / 1978 Cr 68,000 (balanced, type 1, texts in the
       WN_Invoices_Insert format), one customer-ledger debit, no ST invoice (tax 0), no deposit, no one-time discount,
       the view gives one row per booking, the repository reads the shares, both bookings' April is now "invoiced" and
       their next month is May.
  8    running again for April (either booking, either mode) makes nothing.
  restore checks.
SAC400 2026-12-15: ALL PASS 53/53. The Phase 1.5 integrity checks afterwards are identical to the baseline.
