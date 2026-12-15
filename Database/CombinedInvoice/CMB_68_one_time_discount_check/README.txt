CMB_68 one-time discounts on a combined invoice check (combined invoice step 4.6). SAC400 ONLY: it makes and removes a test invoice.

Needs: CMB_67 on the database, and SAC400 in its normal state (switch 'false', WN00003 KeepInvoicesSeparate 0, 592's row 2 InvoiceId
NULL, no one-time discount on 592 or 598). The guard at the top stops the run otherwise.

Run:  dotnet run --project harness38.csproj -- E:/WN_APIs/WorkNest.API/appsettings.Development.json

It lines 592 and 598 up for April 2027 (as CMB_47: 592's March row points at invoice 599 for the test), switches combining on, and
adds three test discounts:
  598  'Invoice' #3, 10 %             598's 3rd invoice, counted through the view: 10 % of its share's room rent 825,000 = 82,500
  592  'Month' April 2027, PKR 5,000  5,000
  592  'Invoice' #99, PKR 1,000       not this invoice: stays Pending, and does not keep 592 out (only matching discounts count)
It bills April for real (committed) through CombinedInvoiceBuilder and checks: the total 1,102,500; the header (discount 87,500, room
rent 1,034,500, subtotal unchanged); each share carries only its own discount; a discount line per booking tagged with it (account
609, the step A2 text); the lines of each booking add up to its share; the voucher (AR 1,102,500 = rent 1,034,500 + service 68,000)
balances; the customer ledger; both discounts Applied to the invoice with their amounts and one audit row each, #99 still Pending;
the share view; the "my bills" sum.
Then it removes the test invoice (with its discounts first: FK_WN_OneTimeDiscounts_AppliedInvoice), the test discounts, the row, the
switch and the option, and checks every table, including each schedule row one by one (CHECKSUM_AGG alone can miss the same change on
two rows). Audit rows written meanwhile are kept, a true record of the test.

Result on SAC400, 15 Dec 2026: ALL PASS 31/31. Integrity identical to the baseline. CMB_47 (case 5 now: two discounts keep a booking
out) 53/53, CMB_48 35/35, CMB_49 49/49, CMB_60 94/94.
