CMB_55 invoice lists check (combined invoice step 3.4). SAC400 ONLY: it makes and removes a test invoice.

Needs: SAC400 in its normal state (switch 'false', WN00003 KeepInvoicesSeparate 0, 592's row 2 InvoiceId NULL).

Run in three steps:
  1. BEFORE CMB_54:  dotnet run --project harness32.csproj -- E:/WN_APIs/WorkNest.API/appsettings.Development.json snapshot <file>
     Runs the five list procedures with 17 sets of arguments and saves a hash of the rows and the invoice ids (no names).
  2. Deploy CMB_54_invoice_lists.txt (sqlcmd -I).
  3. AFTER CMB_54:   dotnet run --project harness32.csproj -- E:/WN_APIs/WorkNest.API/appsettings.Development.json check <file>

What it checks:
  R  Every call gives the same rows and columns as before (BookingNumbers left out); a booking-number search keeps every row and
     only adds invoices of that booking. Timings before and after are printed.
  V  BookingNumbers is the invoice's own booking on every row (no combined invoice exists then), null without a booking.
  C  The April combined invoice of 592 + 598: "592", "598", "#598" and " 598 " find it in WN_Invoices_GetList,
     WN_GetInvoicesListFiltered and WN_GetInvoicesList with "592, 598"; "597", "0598" and "5980" do not. The Invoices page's C# path
     (ListFilterRepository) finds it. The approval queue lists it. Once approved, the fee-receipt list finds it by either booking,
     and the C# path (DbRepository + FeeReceiptService) gives a DTO with BookingNumbers "592, 598".
  Then: everything removed or restored; every list gives the snapshot's rows again.

Result on SAC400, 15 Dec 2026: ALL PASS 114/114.
