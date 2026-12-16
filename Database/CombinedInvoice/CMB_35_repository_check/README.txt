CMB_35_repository_check  (combined invoice, build plan step 2.2)
A console program that checks CombinedInvoiceRepository against a database. Its only change is a transaction that is
ROLLED BACK: it inserts share rows for invoice 578 and ticks "keep separate" for WN00003, and the repository reads them
with NOLOCK.

Run it from a copy OUTSIDE the repo folder, so that bin/obj are not made inside the repo:
    copy this folder somewhere, then:  dotnet run -- "E:/WN_APIs/WorkNest.API/appsettings.Development.json"
The project references E:/WN_APIs/WorkNest.Infrastructure and WorkNest.Application; change those paths if the repo is elsewhere.

What it checks:
  - IsSetUp, the switch and the customer settings;
  - every running booking as the anchor: the repository returns exactly that customer's running bookings, and every field
    matches an independent copy of CMB_00's query;
  - the rules on the real inputs; shares, IsCombined and keep-separate inside the rolled-back transaction.
SAC400 2026-12-15: 23 passed, 0 failed (33 running bookings; the 23rd, added in step 2.3, checks the receivable against CMB_40).
The data in it (bookings 546, 547, 569, 592, 597 and 598, invoices 578 and 579, customers WN00003 and WN00018) is SAC400's;
change it for another database.
