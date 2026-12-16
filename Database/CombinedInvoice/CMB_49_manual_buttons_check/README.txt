CMB_49_manual_buttons_check  (combined invoice, build plan step 2.7)
A console program that presses the two manual buttons on SAC400: generate-recurring-invoice (RecurringInvoicer.CreateAsync,
also called directly) and generate-next-invoice (InvoiceController, called as ASP.NET would call it, with its services in
HttpContext.RequestServices). Every invoice it makes is removed after its scenario. It REFUSES to run on any database other
than SAC400, and refuses when SAC400 is not in the state it expects.

592 and 598 (WN00003, rent schedules; 592's March row is pointed at invoice 599 for the test so both bill April 2027 next):
  A. switch off, the invoicer for 592            -> 592 alone, exactly as before;
  B. switch on, the invoicer for 592, then 598   -> April combined (INV-REC-C592-20270401, 1,190,000), then the second press
                                                    bills MAY combined (INV-REC-C592-20270501), like any booking's next press;
  C. switch on, generate-next-invoice 598, 592   -> the same through the controller; the answer has isCombined,
                                                    combinedBookingIds and a message naming the invoice and its bookings;
                                                    it waits in PendingApproval and nothing is e-mailed;
  D. generate-recurring-invoice with AutoApproveAndSend, the invoicer not registered (the controller's own fallback)
                                                 -> combined, and NOT approved or sent (a combined invoice never is by a button);
  E. the invoicer with ExactPeriod (End booking's re-bill) -> 592 alone, never combined;
  F. 598's rent-schedule lock held by another session -> the invoicer answers Busy, generate-next-invoice 409, nothing made;
  G. generate-recurring-invoice with no builder registered -> 592 alone, as before.
The non-combined generate-next-invoice path is unchanged code (it needs the e-mail and OneBill services, not built here);
scenario A covers the same rent-schedule billing through the invoicer.
The clean-up steps run one by one, so one failing never stops the others. At the end it checks the switch, the customer
option, 592/598's schedule rows, bookings and deposit records (checksums), and that no new row is left in any table an
invoice touches. Audit rows are kept.

Run it from a copy OUTSIDE the repo folder:  dotnet run -- "E:/WN_APIs/WorkNest.API/appsettings.Development.json"
SAC400 2026-12-15: ALL PASS 49/49 (the first run: 48/49, the test's own expected "1190000" for "1190000.00"; fixed).
Afterwards CMB_47 53/53 and CMB_48 35/35 still pass, and the Phase 1.5 integrity checks are identical to the baseline.
