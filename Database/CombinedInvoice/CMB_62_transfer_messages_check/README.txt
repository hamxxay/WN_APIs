CMB_62 transfer and customer-change refusals check (combined invoice step 4.3). SAC400 ONLY: it makes and removes a test invoice.

Needs: CMB_61 on the database, and SAC400 in its normal state (switch 'false', WN00003 KeepInvoicesSeparate 0, 592's row 2 InvoiceId
NULL, no end record for 592 or 598).

Run:  dotnet run --project harness36.csproj -- E:/WN_APIs/WorkNest.API/appsettings.Development.json

Every procedure is called for real, inside a transaction that is ALWAYS rolled back (if a refusal did not fire, no transfer, request
or customer change is kept). Accepting and finalising need a transfer request: a test request is inserted inside that transaction.
  N  switch off, 592's own April invoice approved and unpaid: the note is empty; the transfer preview, space transfer, customer
     transfer request, accept and finalise refuse with exactly the messages they gave before CMB_61.
  C  switch on, the April combined invoice of 592 + 598 approved and unpaid: dbo.WN_CombinedInvoiceBlockNote gives
     " Invoice INV-REC-C592-20270401 is one invoice for bookings #592, #598: it must be paid in full before any of them can be
     transferred." for both bookings; all five transfer refusals end with it; the customer change refuses in both modes, naming the
     invoice (CMB_28).
  P  the combined invoice paid in full: the note is empty and the preview no longer names it.
The two room-transfer procedures need a multi-room booking (none on SAC400): the check confirms they add the note; the C# side
(RoomTransferRules) is covered by WorkNest.Tests/CombinedInvoiceTransferTests.cs.
After each case the invoice, schedule rows and bookings are put back; the final checks compare the checksums taken before the run.

Result on SAC400, 15 Dec 2026: ALL PASS 51/51.
