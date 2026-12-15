CMB_69_integrity_check: step 4.7, the combined-invoice checks 16 - 19 in Database\Diagnostics_Invoice_Integrity.txt

SAC400 ONLY (it refuses any other database). It changes nothing: everything runs in one transaction that is always rolled back.

What it does
  1. Reads the "16-19 summary" query from the Diagnostics file as it stands, from "-- 16-19 summary" to the line ending "<> 0;".
  2. Runs it on SAC400 as it is: all four counts must be 0.
  3. Makes invoice 599 (booking 598, March 2027, PKR 875,000; voucher 457) a combined invoice for 598 and 592, with shares that
     match it:
       598: rent 560,000 + service 40,000 = 600,000
       592: rent 265,000 + service 10,000 = 275,000
     using rent account 609 and service account 1978. All four counts must still be 0.
  4. Breaks one thing at a time, inside a save point, and checks that only its own check counts it:
       16  a share total + 1; the header's room rent - 0.01 (+ 0.004 is not counted)
       17  a share's service on the rent account; a voucher credit - 100 (a different rent split, same totals, is fine)
       18  598's share starting 1 Feb 2027, overlapping invoice 598: both invoices are counted (592's share starting 1 Feb is fine)
       19  a deposit of 1,000 on the invoice
     A deleted (status 5) invoice with all of these is not counted. A cancelled (86) one is still checked by 16, 17 and 19.
  5. Rolls back and checks that the share table, invoice 599 and voucher 457 are as before.

Run
  dotnet run -- E:\WN_APIs\WorkNest.API\appsettings.Development.json E:\WN_APIs\Database\Diagnostics_Invoice_Integrity.txt

Expect ALL PASS 15/15. The test data (invoices 598 and 599, voucher 457, bookings 592 and 598) is SAC400's.
