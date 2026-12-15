CMB_60 end booking check (combined invoice step 4.1). SAC400 ONLY: it makes and removes test invoices and end records.

Needs: SAC400 in its normal state (switch 'false', WN00003 KeepInvoicesSeparate 0, 592's row 2 InvoiceId NULL, no end record for 592
or 598), CMB_45. No script to deploy: 4.1 is C# only.

Run:  dotnet run --project harness35.csproj -- E:/WN_APIs/WorkNest.API/appsettings.Development.json

The real BookingEndService runs with the real repositories, invoicer and builder. Door removal is FAKED (DoorFake): no door machine is
touched. 592 and 598 bill April 2027 next (592's March row is pointed at invoice 599 for the test, as in CMB_47 to CMB_49).
  S1 April combined invoice waiting for approval, 598 ends 20 April: deleted and rebuilt as one invoice (-R2), 592 in full, 598 cut;
     its shares add up, its voucher balances, due end of this month. Cancelling the end deletes it and gives 598 its rows back; the
     month is then billed again as one invoice (-R3).
  S2 approved, unpaid, 592 (the invoice's first booking) ends 10 April: cancelled and replaced with a new number, waiting for approval.
  S3 part paid: left as it is and flagged for staff; 598's row stays on it in full; nothing rebuilt.
  S4 598 ends before April is billed: the April invoice has 592 in full and 598 up to its end.
  S5 592's rent schedule locked elsewhere while 598 ends: the old invoice is deleted, the error is in the end's result (and saved),
     both rows are on no live invoice, and the next bill bills April as one invoice.
  S6 business date 20 April 2027, 598 ends today: rebuilt with 598's days up to today; the end is carried out (Done, status 88); the
     faked door removal is asked for 598, keeping its people (the customer keeps 592).
  S7 switch off: the end re-bills 592 alone, exactly as before.
After each case everything is put back: invoices (with vouchers, ledgers, lines, shares), end records, the schedule rows of 592 and 598
(deleted and written back with their own Ids, because cancelling an end re-inserts rows with new Ids) and the bookings' end date,
status and change stamp. The final checks compare the checksums taken before the run.

Result on SAC400, 15 Dec 2026: ALL PASS 94/94.
