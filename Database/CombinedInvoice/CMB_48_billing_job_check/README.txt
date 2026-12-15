CMB_48_billing_job_check  (combined invoice, build plan step 2.6)
A console program that runs the Billing Automation job's per-booking work (RecurringBillingRun) on a chosen due list on
SAC400, and removes every invoice it makes after each run. It REFUSES to run on any database other than SAC400, and
refuses when SAC400 is not in the state it expects.

The due list: 592 and 598 (WN00003, rent schedules; 592's March row is pointed at invoice 599 for the test so both bill
April 2027 next, as in CMB_47) and 554 (WN00003, no rent schedule: dbo.WN_Invoice_CreateRecurring bills its January 2027;
its row comes from dbo.WN_Billing_GetDueBookings).
  A. switch off                -> three separate invoices, exactly as before 2.6;
  B. switch on, 592 598 554    -> TWO invoices: the combined one (592 + 598) and 554's own; 598 is left alone because it is
                                  already on the combined invoice (without that list it would bill its May early);
  C. switch on, 598 592 554    -> the same, started from 598 (the invoice is still headed by 592);
  D. switch on, no builder     -> two separate invoices, as before.
Like CMB_47 it COMMITS for a few seconds and then removes it all; the clean-up steps run one by one, so one failing never
stops the others. At the end it checks the switch, the customer option, 592/598's schedule rows, bookings 554/592/598 and
their deposit records (checksums), and that no new row is left in any table an invoice touches. Audit rows are kept.

Run it from a copy OUTSIDE the repo folder:  dotnet run -- "E:/WN_APIs/WorkNest.API/appsettings.Development.json"
SAC400 2026-12-15: ALL PASS 35/35. The Phase 1.5 integrity checks afterwards are identical to the baseline.
