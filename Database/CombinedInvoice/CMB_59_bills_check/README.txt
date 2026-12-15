CMB_59 customer bills check (combined invoice step 3.6). SAC400 ONLY: it makes and removes a test invoice.

Needs: SAC400 in its normal state (switch 'false', WN00003 KeepInvoicesSeparate 0, 592's row 2 InvoiceId NULL), CMB_45. No script to
deploy: 3.6 is C# only.

Run:  dotnet run --project harness34.csproj -- E:/WN_APIs/WorkNest.API/appsettings.Development.json

What it checks, as the customer of 592 / 598 (BookingService.GetMyBillsAsync = api/invoice/my, GetMyBookingsAsync = booking/my;
their rows name the customer, so they are hashed, never printed):
  C  The April combined invoice of 592 + 598 is ONE bill: IsCombined, BookingIds 592,598, SpaceName "Office 345 (#592), Office 343
     (#598)", the whole invoice's total and balance (unpaid, then half paid); the due total grows by it once; every other bill is
     unchanged; no challan bill appears for 598.
  D  Door notice. A suspension of 598 on the combined invoice is FAKED in the repository (a real row could make a running suspension
     job block the door machines): the bill shows AccessSuspended though the invoice names 592, and 598's notice names both
     bookings and points at the combined invoice. Without it, nothing is suspended.
  E  After the clean-up the bills and bookings are exactly as before.

Result on SAC400, 15 Dec 2026: ALL PASS 33/33.
